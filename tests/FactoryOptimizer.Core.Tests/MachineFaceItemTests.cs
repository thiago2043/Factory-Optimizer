using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class MachineFaceItemTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SameRecipeProducesBothItemsOnConfiguredFacesAndRoutesTheByproduct(bool sharedFace, bool throughBelt)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", tags: ["feed"], isRawResource: true));
        catalog.RegisterItem(new ItemDef("metal"));
        catalog.RegisterItem(new ItemDef("slag"));
        if (throughBelt)
            catalog.RegisterTransportPiece(TransportPieceDef.CreateStraightBelt("belt", "Esteira", FlowChannel.Solid, 1));
        var ports = new List<PortDef>
        {
            Port("in", 0, PortDirection.Input, new TagFilter(["@feed"], ["contaminant"])),
            Port("metal-out", 0, PortDirection.Output,
                new TagFilter(sharedFace ? ["metal", "slag"] : ["metal"], null), sharedFace, sharedFace ? 3 : double.PositiveInfinity)
        };
        if (!sharedFace) ports.Add(Port("slag-out", 1, PortDirection.Output, new TagFilter(["slag"], null)));
        var machine = new MachineDef("refinery", new GridCoord3D(1, 1, 2), ports: ports);
        catalog.RegisterMachine(machine);
        var recipe = new RecipeDef("refine", 1, "refinery", new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["metal"] = 1, ["slag"] = 2 },
            outputPorts: new Dictionary<string, string> { ["metal"] = "metal-out", ["slag"] = sharedFace ? "metal-out" : "slag-out" });
        catalog.RegisterRecipe(recipe);
        if (sharedFace)
        {
            var singleItemMachine = new MachineDef("refinery", machine.Size,
                ports: [ports[0], Port("metal-out", 0, PortDirection.Output)]);
            Assert.False(recipe.CanRunIn(singleItemMachine));
        }
        var sinkPorts = new List<PortDef>
        {
            Port("receive-metal", 0, PortDirection.Input, new TagFilter(sharedFace ? ["metal", "slag"] : ["metal"], null), sharedFace)
        };
        if (!sharedFace) sinkPorts.Add(Port("receive-slag", 1, PortDirection.Input, new TagFilter(["slag"], null)));
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(5, 1, 2)))
            .WithAnchor(new FixedAnchor("supply", "Supply", FixedAnchorKind.InputSource,
                new GridCoord3D(1, 0, 0), GridCoord3D.One, [Port("out", 0, PortDirection.Output)]))
            .WithAnchor(new FixedAnchor("sink", "Sink", FixedAnchorKind.SellZone,
                new GridCoord3D(throughBelt ? 4 : 3, 0, 0), new GridCoord3D(1, 1, 2), sinkPorts));
        var layout = new FactoryLayout(space, new Grid2DRuleset(), new PhysicsConfig(AllowMixedItemsOnLine: throughBelt));
        var placed = new MachineInstance("refinery-1", machine, new GridCoord3D(2, 0, 0), assignedRecipeId: recipe.Id);
        layout.AddPlaceable(placed);

        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["metal"] = 1 }));
        Assert.Equal(2, plan.SurplusRates["slag"]);
        var (nets, notes) = FlowPortMatcher.BuildRouteNets(catalog, plan,
            new Dictionary<string, IReadOnlyList<MachineInstance>> { [recipe.Id] = [placed] },
            layout: layout);
        Assert.Empty(notes);
        var pieces = catalog.TransportPieces.Values.ToArray();
        var routed = new PathFinder3DRouter().RouteAll(layout, nets,
            RoutingOptions.FromPhysics(layout.Physics) with { TransportPieces = pieces });
        Assert.True(routed.CongestionResolved);
        Assert.Equal(3, routed.Routes.Count);
        foreach (var route in routed.Routes) layout.SetRoute(route);
        Assert.Equal(sharedFace ? "metal-out" : "slag-out", routed.Routes.Single(route => route.ItemId == "slag").SourcePort.Definition.Id);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout, pieces, catalog).IsValid);
        if (throughBelt)
            Assert.All(routed.Routes.Where(route => route.ItemId != "ore"),
                route => Assert.Equal(new GridCoord3D(3, 0, 0), Assert.Single(route.Cells).Cell));

        var repository = new JsonProjectRepository();
        var restored = repository.Deserialize(repository.Serialize(new ProjectDocument("Faces", catalog, layout.Ruleset, layout.Space, layout)));
        var input = restored.Catalog.Machines["refinery"].Ports.Single(port => port.Id == "in");
        Assert.True(input.ItemFilter.Allows("ore", new TagSet(["feed"])));
        Assert.False(input.ItemFilter.Allows("contaminant", new TagSet(["feed"])));
        var firstBatch = TransportTimeline.Run(restored.Layout!, restored.Catalog, throughBelt ? 2.26 : 2.01);
        Assert.Equal(1, firstBatch.Deliveries.Single(delivery => delivery.ItemId == "metal").Units);
        Assert.Equal(sharedFace ? 0 : 2, firstBatch.Deliveries.Single(delivery => delivery.ItemId == "slag").Units);
        var completeBatch = TransportTimeline.Run(restored.Layout!, restored.Catalog, throughBelt ? 3.05 : 2.9);
        Assert.Equal(2, completeBatch.Deliveries.Single(delivery => delivery.ItemId == "slag").Units);
    }

    [Fact]
    public void OneFaceCanInputOneMaterialAndOutputAnotherWithoutAcceptingTheReverse()
    {
        var catalog = new FactoryCatalog();
        foreach (var item in new[] { new ItemDef("ore"), new ItemDef("metal") }) catalog.RegisterItem(item);
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 1)), new Grid2DRuleset());
        var oreOnly = new TagFilter(["ore"], null);
        var metalOnly = new TagFilter(["metal"], null);
        var bothAt = new GridCoord3D(2, 0, 0);
        var neighbor = new GridCoord3D(1, 0, 0);
        var machineInput = Port("in", 0, PortDirection.Input, oreOnly).ToWorldPort(bothAt, GridCoord3D.One, 0);
        var machineOutput = new PortDef("out", GridCoord3D.Zero, Direction3D.West, PortDirection.Output, itemFilter: metalOnly)
            .ToWorldPort(bothAt, GridCoord3D.One, 0);
        var external = new PortDef("io", GridCoord3D.Zero, Direction3D.East, PortDirection.Bidirectional, acceptsMultipleItems: true)
            .ToWorldPort(neighbor, GridCoord3D.One, 0);
        RouteNetRequest[] nets =
        [
            new("receive-ore", "ore", FlowChannel.Solid, 1, external, machineInput),
            new("send-metal", "metal", FlowChannel.Solid, 1, machineOutput, external),
            new("receive-metal", "metal", FlowChannel.Solid, 1, external, machineInput),
            new("send-ore", "ore", FlowChannel.Solid, 1, machineOutput, external)
        ];
        var routes = new PathFinder3DRouter().RouteAll(layout, nets);
        Assert.Equal(new[] { "receive-ore", "send-metal" }, routes.Routes.Select(route => route.NetId));
        Assert.Equal(2, routes.FailedNetIds.Count);

        layout.SetRoute(new TransportRoute("invalid", "metal", FlowChannel.Solid, 1, external, machineInput, [], 0, true));
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout, catalog: catalog).Errors,
            issue => issue.Code == "PORT_ITEM_REJECTED");
        Assert.Empty(TransportTimeline.Run(layout, catalog, 2).Deliveries);
    }

    [Theory]
    [InlineData(false, 4, "PORT_MIXED_ITEMS")]
    [InlineData(true, 1.5, "PORT_RATE_EXCEEDED")]
    public void RouterAndLayoutValidationCheckTheWholePort(bool acceptsMultiple, double capacity, string error)
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(3, 1, 1)), new Grid2DRuleset());
        var sink = Port("sink", 0, PortDirection.Input, multiple: true)
            .ToWorldPort(new GridCoord3D(1, 0, 0), GridCoord3D.One, 0);
        // Rotas de um projeto antigo podem carregar objetos PortDef distintos para a mesma porta.
        var nets = new[] { "a", "b" }.Select(item => new RouteNetRequest(item, item, FlowChannel.Solid, 1,
            Port("shared", 0, PortDirection.Output, multiple: acceptsMultiple, capacity: capacity)
                .ToWorldPort(GridCoord3D.Zero, GridCoord3D.One, 0), sink)).ToArray();
        var result = new PathFinder3DRouter().RouteAll(layout, nets);
        Assert.Equal(2, result.FailedNetIds.Count);
        foreach (var route in result.Routes) layout.SetRoute(route);
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout).Errors, issue => issue.Code == error);
    }

    private static PortDef Port(string id, int z, PortDirection direction, TagFilter? filter = null,
        bool multiple = false, double capacity = double.PositiveInfinity) =>
        new(id, new GridCoord3D(0, 0, z), direction == PortDirection.Input ? Direction3D.West : Direction3D.East,
            direction, maxRatePerSecond: capacity, itemFilter: filter, acceptsMultipleItems: multiple);
}
