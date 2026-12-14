using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;

namespace FactoryOptimizer.Core.Tests;

public class VariableStackTests
{
    [Theory]
    [InlineData(5, 0, 1, 15)]
    [InlineData(5, 2, 1, 9)]
    [InlineData(5, 5, 1, 0)]
    [InlineData(7, 2, 2, 6)]
    [InlineData(19, 1, 3, 18)]
    public void TheSameItemsAndRecipeUseTheUnitsActuallyLeftInTheVolume(int size, int taps, int consumes, int expected)
    {
        var layout = CreateLayout();
        var catalog = MakeCatalog();
        var tap = new MachineDef("limit", GridCoord3D.One, ports: [Input(), Output()], buffers: [new MachineBuffer("hold", 1)],
            inputPaths: [new MachinePortPath("in", BufferId: "hold", OutputPortId: "out", TakeUnitsPerVolume: 1)]);
        catalog.RegisterMachine(tap);
        for (int i = 1; i <= taps; i++) layout.AddPlaceable(new MachineInstance($"limit-{i}", tap, new GridCoord3D(i, 0, 0)));
        var machine = new MachineDef("cutter", GridCoord3D.One, ports: [Input(), Output()]);
        catalog.RegisterMachine(machine);
        catalog.RegisterRecipe(new RecipeDef("cut", 0.02, "cutter", new Dictionary<string, double> { ["ore"] = consumes },
            new Dictionary<string, double> { ["product"] = 3 }, preserveStacks: true));
        var cutter = new MachineInstance("process", machine, new GridCoord3D(taps + 1, 0, 0), assignedRecipeId: "cut");
        layout.AddPlaceable(cutter);
        var supply = Output().ToWorldPort(GridCoord3D.Zero, GridCoord3D.One, 0);
        var target = Input().ToWorldPort(new GridCoord3D(taps + 2, 0, 0), GridCoord3D.One, 0);
        var nets = new[]
        {
            new RouteNetRequest("feed", "ore", FlowChannel.Solid, .25, supply, cutter.GetExternalPorts()[0],
                Package: new PackageContents("ore", size)),
            new RouteNetRequest("result", "product", FlowChannel.Solid, .25, cutter.GetExternalPorts()[1], target,
                Package: new PackageContents("product", 3))
        };
        var routing = new PathFinder3DRouter().RouteAll(layout, nets);
        Assert.True(routing.CongestionResolved);
        foreach (var route in routing.Routes) layout.SetRoute(route);
        var simulation = TransportTimeline.Run(layout, catalog, 7);
        var result = Assert.Single(simulation.Deliveries, delivery => delivery.RouteId == "result");
        Assert.Equal(expected, result.Units);
        Assert.Equal(expected == 0 ? 0 : 1, result.Volumes);
        Assert.Equal(size - taps, Assert.Single(simulation.Deliveries, delivery => delivery.RouteId == "feed").Units);
        Assert.Equal(taps, simulation.Machines.Count);
        Assert.All(simulation.Machines, reading => Assert.Contains("ore ×1", reading.Contents));
    }

    [Fact]
    public void PackerChangesBeltOccupancyAndSurvivesSavingWithoutANewItem()
    {
        var catalog = MakeCatalog();
        var cell = new GridCoord3D(1, 0, 0);
        var packer = new TransportPieceDef("packer", "Empilhador", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            cell, [cell], maxRatePerSecond: 2, routingCost: 3, stackSize: 7,
            connections: new TransportConnections([Direction3D.West], [new TransportPort(cell, Direction3D.East)]),
            allowedHeadings: [Direction3D.East]);
        var belt = TransportPieceDef.CreateStraightBelt("belt", "Esteira", FlowChannel.Solid, 1, 2);
        catalog.RegisterTransportPiece(packer);
        catalog.RegisterTransportPiece(belt);
        var layout = CreateLayout();
        var from = Output().ToWorldPort(GridCoord3D.Zero, GridCoord3D.One, 0);
        var to = Input(1).ToWorldPort(new GridCoord3D(3, 0, 0), GridCoord3D.One, 0);
        var result = new PathFinder3DRouter().RouteAll(layout, [new RouteNetRequest("ore", "ore", FlowChannel.Solid, 7, from, to)],
            new RoutingOptions { MaxChannelRatePerCell = 2, TransportPieces = [packer, belt] });
        Assert.True(result.CongestionResolved);
        var route = Assert.Single(result.Routes);
        Assert.Equal("packer", route.Cells[0].PieceId);
        Assert.Equal(7, route.UnitsPerSecond);
        Assert.Equal(1, route.ArrivalVolumeRate);
        layout.SetRoute(route);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout, [packer, belt], catalog).IsValid);
        var repository = new JsonProjectRepository();
        var restored = repository.Deserialize(repository.Serialize(new ProjectDocument("Lotes", catalog, layout.Ruleset, layout.Space, layout)));
        Assert.Equal(7, restored.Catalog.TransportPieces["packer"].StackSize);
        Assert.Equal(7, restored.Layout!.Routes["ore"].Cells[1].UnitsPerVolume);
        var delivered = Assert.Single(TransportTimeline.Run(restored.Layout, restored.Catalog, 1.6).Deliveries);
        Assert.Equal(1, delivered.Volumes);
        Assert.Equal(7, delivered.Units);
    }

    [Fact]
    public void LimitCanReleaseOneUnitToAnAdjacentReceiverForEveryVolume()
    {
        var catalog = MakeCatalog();
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 2));
        var side = new PortDef("side", GridCoord3D.Zero, Direction3D.South, PortDirection.Output);
        var tap = new MachineDef("limit", GridCoord3D.One, ports: [Input(), Output(), side],
            buffers: [new MachineBuffer("hold", 1, ReleasePortId: "side")],
            inputPaths: [new MachinePortPath("in", BufferId: "hold", OutputPortId: "out", TakeUnitsPerVolume: 1)]);
        var receiver = new MachineDef("receiver", GridCoord3D.One, ports:
            [new PortDef("catch", GridCoord3D.Zero, Direction3D.North, PortDirection.Input)]);
        var layout = new FactoryLayout(area, new Grid2DRuleset());
        layout.AddPlaceable(new MachineInstance("limit", tap, new GridCoord3D(1, 0, 0)));
        layout.AddPlaceable(new MachineInstance("receiver", receiver, new GridCoord3D(1, 0, 1)));
        var from = Output().ToWorldPort(GridCoord3D.Zero, GridCoord3D.One, 0);
        var to = Input().ToWorldPort(new GridCoord3D(2, 0, 0), GridCoord3D.One, 0);
        var routing = new PathFinder3DRouter().RouteAll(layout, [new RouteNetRequest("main", "ore", FlowChannel.Solid, .25,
            from, to, Package: new PackageContents("ore", 5))]);
        Assert.True(routing.CongestionResolved);
        layout.SetRoute(Assert.Single(routing.Routes));
        var deliveries = TransportTimeline.Run(layout, catalog, 13).Deliveries.ToDictionary(d => d.RouteId);
        Assert.Equal(12, deliveries["main"].Units);
        Assert.Equal(3, deliveries["main"].Volumes);
        Assert.Equal(3, deliveries["retirada-limit-hold-ore"].Units);
    }

    [Fact]
    public void OptimizerCountsUnitsAndDoesNotDropAnActiveSubMicrosecondRecipe()
    {
        var catalog = MakeCatalog();
        var source = new MachineDef("mine", GridCoord3D.One, ports: [Output()]);
        var processor = new MachineDef("cutter", GridCoord3D.One, ports: [Input(), Output()]);
        catalog.RegisterMachine(source);
        catalog.RegisterMachine(processor);
        catalog.RegisterRecipe(new RecipeDef("mine ore", 1, "mine", null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("cut", 1e-10, "cutter", new Dictionary<string, double> { ["ore"] = 2 },
            new Dictionary<string, double> { ["product"] = 3 }, preserveStacks: true));
        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 3 }));
        var allocation = Assert.Single(plan.Allocations, entry => entry.RecipeId == "cut");
        Assert.Equal(1, allocation.RoundedMachines);
        Assert.Equal(2, allocation.InputRates["ore"]);
        Assert.Equal(3, allocation.OutputRates["product"]);
        Assert.Equal(2, Assert.Single(plan.FlowRequirements, flow => flow.TargetId == "cut").RatePerSecond);
    }

    [Fact]
    public void OptimizerRechecksTheDestinationUsingThePileThatReachesTheRecipe()
    {
        var catalog = MakeCatalog();
        catalog.RegisterMachine(new MachineDef("mine", GridCoord3D.One, ports: [Output()]));
        catalog.RegisterMachine(new MachineDef("cutter", GridCoord3D.One, ports: [Input(), Output()]));
        catalog.RegisterRecipe(new RecipeDef("mine ore", .2, "mine", null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("cut", .1, "cutter", new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["product"] = 3 }, preserveStacks: true));
        var cell = new GridCoord3D(1, 0, 0);
        catalog.RegisterTransportPiece(new TransportPieceDef("pack", "Empilhador", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            cell, [cell], maxRatePerSecond: 2, stackSize: 5,
            connections: new TransportConnections([Direction3D.West], [new TransportPort(cell, Direction3D.East)]),
            allowedHeadings: [Direction3D.East]));
        var bounds = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 1));
        var sink = new FixedAnchor("sink", "Venda", FixedAnchorKind.SellZone, new GridCoord3D(3, 0, 0), GridCoord3D.One, [Input(2)]);
        var space = new BuildSpace([bounds], fixedAnchors: [sink]);
        var pipeline = new FactoryOptimizationPipeline(placementSolver: new FixedLinePlacement());
        var result = pipeline.Optimize(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 15 }),
            space, new Grid2DRuleset(), physicsConfig: new PhysicsConfig(MaxBeltRatePerSecond: 2));
        Assert.True(result.IsFullyValid);
        var output = Assert.Single(result.Layout!.Routes.Values, route => route.ItemId == "product");
        Assert.Equal(15, output.UnitsPerSecond);
        Assert.Equal(1, output.RequiredRatePerSecond);
        var delivery = Assert.Single(TransportTimeline.Run(result.Layout, catalog, 1.9).Deliveries, d => d.ItemId == "product");
        Assert.Equal(15, delivery.Units);
        Assert.Equal(1, delivery.Volumes);
    }

    private sealed class FixedLinePlacement : IPlacementSolver
    {
        public PlacementResult Place(FactoryCatalog catalog, ProductionPlan plan, BoundingBox3D buildArea,
            GameRuleset ruleset, PlacementOptions? options = null)
        {
            var layout = new FactoryLayout(buildArea, ruleset);
            var source = new MachineInstance("source", catalog.Machines["mine"], GridCoord3D.Zero, assignedRecipeId: "mine ore");
            var cutter = new MachineInstance("cutter", catalog.Machines["cutter"], new GridCoord3D(2, 0, 0), assignedRecipeId: "cut");
            layout.AddPlaceable(source);
            layout.AddPlaceable(cutter);
            return new PlacementResult(layout, new Dictionary<string, IReadOnlyList<MachineInstance>>
            {
                ["mine ore"] = [source], ["cut"] = [cutter]
            }, [], 0, 0, 0);
        }
    }

    private static FactoryCatalog MakeCatalog()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterItem(new ItemDef("product"));
        return catalog;
    }

    private static FactoryLayout CreateLayout() =>
        new(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 1)), new Grid2DRuleset());

    private static PortDef Input(double rate = double.PositiveInfinity) =>
        new("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, maxRatePerSecond: rate);

    private static PortDef Output() => new("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output);
}
