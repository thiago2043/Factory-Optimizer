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

public class FidelityAndMachineFlowTests
{
    [Fact]
    public void UnknownTargetAndInputWithoutAnAnchorDoNotApproveAnEmptyFactory()
    {
        var catalog = new FactoryCatalog();
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 4));
        var pipeline = new FactoryOptimizationPipeline();
        var target = new ProductionRequest(new Dictionary<string, double> { ["ore"] = 1 });
        var unknown = pipeline.Optimize(catalog, target, area, new Grid2DRuleset());
        Assert.Equal(ProductionSolveStatus.InvalidInput, unknown.Production.Status);

        catalog.RegisterItem(new ItemDef("ore", isRawResource: true));
        var withoutSource = pipeline.Optimize(catalog, target, area, new Grid2DRuleset());
        Assert.False(withoutSource.IsFullyValid);
        Assert.Contains(withoutSource.UnpairedFlowNotes, note => note.Contains("fonte externa"));
    }

    [Fact]
    public void ProfitBudgetIncludesPaidTransportAndAnchorsAndDeductsOwnedPieces()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", unitValue: 100));
        catalog.RegisterMachine(new MachineDef("mine", GridCoord3D.One, purchasePrice: 10, ports: [Port("out", Direction3D.East, PortDirection.Output)]));
        catalog.RegisterRecipe(new RecipeDef("mine ore", 1, "mine", null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterTransportPiece(TransportPieceDef.CreateStraightBelt("belt", "Belt", FlowChannel.Solid, 1, 4,
            buildCost: new Dictionary<string, double> { ["money"] = 50 }, allowsTurns: true));
        var sale = new FixedAnchor("sale", "Venda", FixedAnchorKind.SellZone, new GridCoord3D(6, 0, 2), GridCoord3D.One,
            [Port("in", Direction3D.West, PortDirection.Input)], purchasePrice: 25);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 5))], fixedAnchors: [sale]);
        var settings = new PhysicsConfig(AllowDirectCoupling: false);
        var optimizer = new PlotProfitOptimizer();
        PlotProfitReport Optimize(double budget, IReadOnlyDictionary<string, int>? owned = null) => optimizer.OptimizeForMaxProfit(catalog,
            new PlotProfitRequest(owned, cashBudget: budget, maxTotalMachines: 1), space, new Grid2DRuleset(), physicsConfig: settings);

        Assert.False(Optimize(35).IsFeasible);
        var covered = Optimize(10_000);
        Assert.True(covered.IsFeasible);
        Assert.True(covered.InfrastructureMoneySpent >= 75);
        Assert.Equal(covered.InfrastructureMoneySpent + 10, covered.TotalMoneySpent);
        var fromInventory = Optimize(10, new Dictionary<string, int> { ["belt"] = 100, ["sale"] = 1 });
        Assert.True(fromInventory.IsFeasible);
        Assert.Equal(0, fromInventory.InfrastructureMoneySpent);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EveryAssemblyPositionMustBeReadyAndWrongHeadNeverConsumesTheOtherSlots(int positions)
    {
        var (catalog, layout, _, _) = Assembly(positions, wrongFirst: false);
        var correct = TransportTimeline.Run(layout, catalog, 2);
        Assert.Equal(1, correct.Deliveries.Single().Volumes);
        Assert.False(correct.Machines.Single().WrongItemAtFront);

        var (blockedCatalog, blockedLayout, _, _) = Assembly(positions, wrongFirst: true);
        var blocked = TransportTimeline.Run(blockedLayout, blockedCatalog, 2);
        Assert.Equal(0, blocked.Deliveries.Single().Volumes);
        Assert.True(blocked.Machines.Single().WrongItemAtFront);
        Assert.Contains("wrong ×1, part-1 ×1", blocked.Machines.Single().Contents);
        Assert.Contains($"part-{positions} ×1", blocked.Machines.Single().Contents);
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(blockedLayout, catalog: blockedCatalog).Errors,
            issue => issue.Code == "MACHINE_BUFFER_BLOCKED");
    }

    [Fact]
    public void OneInputCanAcceptMultipleKindsAndAFullBufferKeepsTheWaitingVolumesOutside()
    {
        var (catalog, layout, assembler, _) = Assembly(2, wrongFirst: true);
        var input = assembler.GetExternalPorts().Single(port => port.Definition.Id == "in-1");
        var source = Port("out", Direction3D.East, PortDirection.Output).ToWorldPort(new GridCoord3D(1, 0, 1), GridCoord3D.One, 0);
        layout.SetRoute(Direct("loose", "wrong", 2, source, input));
        layout.SetRoute(Direct("right", "part-1", 2, source, input));

        var simulation = TransportTimeline.Run(layout, catalog, 1.25);
        Assert.All(simulation.Deliveries, delivery => Assert.Equal(0, delivery.Volumes));
        Assert.Equal(4, simulation.Machines.Single().WaitingOutside);
        Assert.Contains("part-2 ×1", simulation.Machines.Single().Contents);
    }

    [Fact]
    public void AnIncorrectArrivalStallsTheRecipeAndTheNextCorrectArrivalStaysBehindIt()
    {
        var (catalog, layout, assembler, _) = Assembly(2, wrongFirst: false, seedFirst: false);
        var input = assembler.GetExternalPorts().Single(port => port.Definition.Id == "in-1");
        var source = Port("out", Direction3D.East, PortDirection.Output).ToWorldPort(new GridCoord3D(1, 0, 1), GridCoord3D.One, 0);
        layout.SetRoute(Direct("wrong", "wrong", 2, source, input));
        layout.SetRoute(Direct("right", "part-1", 1, source, input));

        var simulation = TransportTimeline.Run(layout, catalog, 1.1);
        Assert.Equal(0, simulation.Deliveries.Single(delivery => delivery.RouteId == "finished").Volumes);
        var machine = Assert.Single(simulation.Machines);
        Assert.True(machine.WrongItemAtFront);
        Assert.Contains("wrong ×1, part-1 ×1", machine.Contents);
        Assert.Contains("part-2 ×1", machine.Contents);
    }

    [Fact]
    public void PlannerAssignsRepeatedIngredientsToDifferentPortsAndUsesTheRequestedOutput()
    {
        var (catalog, layout, assembler, _) = Assembly(2, wrongFirst: false);
        var main = new RecipeDef("build", 1, "assembler",
            new Dictionary<string, double> { ["part-1"] = 3 },
            new Dictionary<string, double> { ["product"] = 1 },
            inputPositions: [new RecipePosition("p1", "part-1", 2), new RecipePosition("p2", "part-1", 1)],
            outputPorts: new Dictionary<string, string> { ["product"] = "out-2" });
        catalog.RegisterRecipe(main);
        var mine = new MachineDef("mine", GridCoord3D.One, ports: [Port("out", Direction3D.East, PortDirection.Output)]);
        catalog.RegisterMachine(mine);
        catalog.RegisterRecipe(new RecipeDef("extract", 1, "mine", null, new Dictionary<string, double> { ["part-1"] = 3 }));
        var source = new MachineInstance("source", mine, new GridCoord3D(0, 0, 1), assignedRecipeId: "extract");
        layout.AddPlaceable(source);
        var plan = new SimplexProductionSolver().Solve(catalog, new ProductionRequest(new Dictionary<string, double> { ["product"] = 1 }));
        Assert.True(plan.IsMathematicallyOptimal);

        var (routes, notes) = FlowPortMatcher.BuildRouteNets(catalog, plan, new Dictionary<string, IReadOnlyList<MachineInstance>>
        {
            ["extract"] = [source], ["build"] = [assembler]
        }, layout.Space, layout: layout);
        Assert.Empty(notes);
        Assert.Equal(2, routes.Single(route => route.TargetPort.Definition.Id == "in-1").RequiredRatePerSecond);
        Assert.Equal(1, routes.Single(route => route.TargetPort.Definition.Id == "in-2").RequiredRatePerSecond);
        Assert.Equal("out-2", routes.Single(route => route.ItemId == "product").SourcePort.Definition.Id);
    }

    [Fact]
    public void ADirectPathBypassesRecipesOnlyAtItsOwnInput()
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(7, 1, 2)), new Grid2DRuleset());
        var machine = new MachineDef("gateway", new GridCoord3D(2, 1, 2), ports:
        [
            Port("pass", Direction3D.West, PortDirection.Input),
            new PortDef("store", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)
        ], buffers: [new MachineBuffer("p", 1)], inputPaths:
        [new MachinePortPath("pass", OutputPortId: "out"), new MachinePortPath("store", BufferId: "p")]);
        layout.AddPlaceable(new MachineInstance("gateway-1", machine, new GridCoord3D(2, 0, 0), assignedRecipeId: "melt ore"));
        var target = Port("in", Direction3D.West, PortDirection.Input).ToWorldPort(new GridCoord3D(6, 0, 0), GridCoord3D.One, 0);
        var belt = TransportPieceDef.CreateStraightBelt("belt", "Belt", FlowChannel.Solid, 1);
        RoutingResult Route(int z)
        {
            var source = Port("out", Direction3D.East, PortDirection.Output).ToWorldPort(new GridCoord3D(0, 0, z), GridCoord3D.One, 0);
            return new PathFinder3DRouter().RouteAll(layout,
                [new RouteNetRequest("test", "ore", FlowChannel.Solid, 1, source, target)], new RoutingOptions { TransportPieces = [belt] });
        }

        var result = Route(0);
        Assert.True(result.CongestionResolved);
        var route = Assert.Single(result.Routes);
        Assert.Contains(route.Cells, cell => cell.Kind == TransportSegmentKind.MachineBypass);
        Assert.Equal("ore", route.ItemId);
        layout.SetRoute(route);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout, [belt]).IsValid);
        Assert.False(Route(1).CongestionResolved);
        layout.RemovePlaceable("gateway-1");
        Assert.Contains(LayoutValidationPipeline.CreateDefault().Validate(layout, [belt]).Errors, issue => issue.Code == "MACHINE_BYPASS_INVALID");
    }

    [Fact]
    public void ASharedOutputAcceptsDeclaredTopBottomLateralAndSameFaceInputsAfterRotation()
    {
        var inputs = new[]
        {
            new PortDef("top", new GridCoord3D(0, 1, 1), Direction3D.Up, PortDirection.Input),
            Port("bottom", Direction3D.Down, PortDirection.Input),
            Port("side", Direction3D.West, PortDirection.Input),
            new PortDef("front", new GridCoord3D(1, 0, 1), Direction3D.East, PortDirection.Input)
        };
        var definition = new MachineDef("passage", new GridCoord3D(2, 2, 2), requiresFloorSupport: false,
            ports: [.. inputs, new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)],
            inputPaths: inputs.Select(input => new MachinePortPath(input.Id, OutputPortId: "out")));
        var instance = new MachineInstance("rotated", definition, new GridCoord3D(3, 2, 3), rotationQuarterTurns: 1);
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 6, 8)), new Voxel3DRuleset("Test", 6));
        layout.AddPlaceable(instance);

        var ports = instance.GetExternalPorts();
        var output = ports.Single(port => port.Definition.Id == "out");
        var sink = Port("sink", output.WorldFace.Opposite(), PortDirection.Input)
            .ToWorldPort(output.ExternalNeighborCell, GridCoord3D.One, 0);
        var requests = ports.Where(port => port.Definition.Direction == PortDirection.Input)
            .Select(input => new RouteNetRequest(input.Definition.Id, "ore", FlowChannel.Solid, 1,
                Port("source", input.WorldFace.Opposite(), PortDirection.Output).ToWorldPort(input.ExternalNeighborCell, GridCoord3D.One, 0),
                sink)).ToArray();

        var result = new PathFinder3DRouter().RouteAll(layout, requests);
        Assert.True(result.CongestionResolved);
        Assert.Equal(4, result.Routes.Count);
        foreach (var route in result.Routes)
        {
            var passage = Assert.Single(route.Cells);
            Assert.Equal(TransportSegmentKind.MachineBypass, passage.Kind);
            Assert.Equal(route.NetId, passage.MachineEntryPortId);
            Assert.Equal("out", passage.MachineExitPortId);
            Assert.Equal(output.WorldFace, passage.OutgoingDirection);
            layout.SetRoute(route);
        }
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout, []).IsValid);
    }

    [Fact]
    public void AReusedBidirectionalPortCountsOnceAndIgnoresOverlappingFilteredPorts()
    {
        var definition = new MachineDef("returner", GridCoord3D.One, ports:
        [
            new PortDef("io", GridCoord3D.Zero, Direction3D.West, PortDirection.Bidirectional, maxRatePerSecond: 1),
            new PortDef("other", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, maxRatePerSecond: .1, itemFilter: new TagFilter(["wood"], null))
        ], inputPaths: [new MachinePortPath("io", OutputPortId: "io"), new MachinePortPath("other", OutputPortId: "io")]);
        var catalog = new FactoryCatalog();
        catalog.RegisterMachine(definition);
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 2)), new Grid2DRuleset());
        layout.AddPlaceable(new MachineInstance("returner-1", definition, new GridCoord3D(2, 0, 0)));
        var neighbor = new GridCoord3D(1, 0, 0);
        var source = Port("supply", Direction3D.East, PortDirection.Output).ToWorldPort(neighbor, GridCoord3D.One, 0);
        var sink = Port("sink", Direction3D.East, PortDirection.Input).ToWorldPort(neighbor, GridCoord3D.One, 0);
        var net = new RouteNetRequest("return", "ore", FlowChannel.Solid, 1, source, sink);
        var result = new PathFinder3DRouter().RouteAll(layout, [net]);
        Assert.True(result.CongestionResolved);
        layout.SetRoute(Assert.Single(result.Routes));

        var repository = new JsonProjectRepository();
        var restored = repository.Deserialize(repository.Serialize(new ProjectDocument("Retorno", catalog, layout.Ruleset, layout.Space, layout, layout.Physics)));
        var passage = Assert.Single(restored.Layout!.Routes[net.NetId].Cells);
        Assert.Equal(Direction3D.West, passage.OutgoingDirection);
        Assert.Equal("io", passage.MachineEntryPortId);
        Assert.Equal("io", passage.MachineExitPortId);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(restored.Layout, []).IsValid);
    }

    [Fact]
    public void BatchFormationPreservesContentsAndThePhysicalMixedLimitIsIndependent()
    {
        var catalog = new FactoryCatalog();
        var package = new PackageContents("ore", 5);
        catalog.RegisterItem(new ItemDef("stack", package: package));
        var packer = new MachineDef("packer", GridCoord3D.One, ports:
            [Port("in", Direction3D.West, PortDirection.Input), Port("out", Direction3D.East, PortDirection.Output)]);
        catalog.RegisterMachine(packer);
        catalog.RegisterRecipe(new RecipeDef("pack", 0.5, "packer", new Dictionary<string, double> { ["ore"] = 5 },
            new Dictionary<string, double> { ["stack"] = 1 }));
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 1)), new Grid2DRuleset());
        var instance = new MachineInstance("packer-1", packer, new GridCoord3D(1, 0, 0), assignedRecipeId: "pack");
        layout.AddPlaceable(instance);
        var source = Port("out", Direction3D.East, PortDirection.Output).ToWorldPort(GridCoord3D.Zero, GridCoord3D.One, 0);
        var sink = Port("in", Direction3D.West, PortDirection.Input).ToWorldPort(new GridCoord3D(2, 0, 0), GridCoord3D.One, 0);
        layout.SetRoute(Direct("ore", "ore", 5, source, instance.GetExternalPorts()[0]));
        layout.SetRoute(Direct("stack", "stack", 1, instance.GetExternalPorts()[1], sink, package));
        Assert.Equal(0, TransportTimeline.Run(layout, catalog, 1.49).Deliveries.Single(d => d.RouteId == "stack").Volumes);
        var packed = TransportTimeline.Run(layout, catalog, 1.5).Deliveries.Single(d => d.RouteId == "stack");
        Assert.Equal(1, packed.Volumes);
        Assert.Equal(5L, packed.Units);

        var belt = new TransportPieceDef("belt", "Belt", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), [new GridCoord3D(1, 0, 0)], 4, maxPackedRatePerSecond: 3.2, maxMixedRatePerSecond: 3.2);
        Assert.True(belt.SupportsRates(4, 0));
        Assert.False(belt.SupportsRates(0, 3.21));
        Assert.True(belt.SupportsRates(1.8, 1.32));
        Assert.False(belt.SupportsRates(2, 1.32));
    }

    [Fact]
    public void ProjectRoundTripKeepsPortPathsRecipesAndInitialQueueOrder()
    {
        var (catalog, layout, _, _) = Assembly(2, wrongFirst: true);
        var repository = new JsonProjectRepository();
        var copy = repository.Deserialize(repository.Serialize(
            new ProjectDocument("Filas", catalog, layout.Ruleset, layout.Space, layout, layout.Physics)));
        Assert.Equal(new[] { "wrong", "part-1" }, copy.Catalog.Machines["assembler"].Buffers["p1"].InitialItems!.Select(item => item.ItemId));
        Assert.Equal("p2", copy.Catalog.Machines["assembler"].InputPaths["in-2"].BufferId);
        Assert.Equal("out-2", copy.Catalog.Recipes["build"].OutputPorts["product"]);
        Assert.True(TransportTimeline.Run(copy.Layout!, copy.Catalog, 2).Machines.Single().WrongItemAtFront);
    }

    private static (FactoryCatalog Catalog, FactoryLayout Layout, MachineInstance Assembler, FixedAnchor Sink) Assembly(
        int positions, bool wrongFirst, bool seedFirst = true)
    {
        var catalog = new FactoryCatalog();
        var buffers = Enumerable.Range(1, positions).Select(i => new MachineBuffer($"p{i}", 2, i == 1
            ? wrongFirst ? [new MachineStoredItem("wrong", 1), new MachineStoredItem("part-1", 1)]
                : seedFirst ? [new MachineStoredItem("part-1", 1)] : []
            : [new MachineStoredItem($"part-{i}", 1)])).ToArray();
        var paths = Enumerable.Range(1, positions).Select(i => new MachinePortPath($"in-{i}", $"p{i}")).ToArray();
        var ports = Enumerable.Range(1, positions).Select(i => new PortDef($"in-{i}", new GridCoord3D(0, 0, i - 1),
            Direction3D.West, PortDirection.Input, acceptsMultipleItems: true)).ToList();
        ports.Add(Port("out-1", Direction3D.East, PortDirection.Output));
        ports.Add(new PortDef("out-2", new GridCoord3D(0, 0, 1), Direction3D.East, PortDirection.Output));
        var machine = new MachineDef("assembler", new GridCoord3D(1, 1, positions), ports: ports, buffers: buffers, inputPaths: paths);
        catalog.RegisterMachine(machine);
        var requirements = Enumerable.Range(1, positions).Select(i => new RecipePosition($"p{i}", $"part-{i}")).ToArray();
        foreach (var requirement in requirements) catalog.RegisterItem(new ItemDef(requirement.ItemId));
        catalog.RegisterItem(new ItemDef("product"));
        catalog.RegisterRecipe(new RecipeDef("build", 1, "assembler", requirements.ToDictionary(req => req.ItemId, _ => 1.0),
            new Dictionary<string, double> { ["product"] = 1 }, inputPositions: requirements,
            outputPorts: new Dictionary<string, string> { ["product"] = "out-2" }));

        var sink = new FixedAnchor("sink", "Saída", FixedAnchorKind.SellZone, new GridCoord3D(3, 0, 2), GridCoord3D.One,
            [Port("in", Direction3D.West, PortDirection.Input)]);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 7))], fixedAnchors: [sink]);
        var layout = new FactoryLayout(space, new Grid2DRuleset());
        var instance = new MachineInstance("assembler-1", machine, new GridCoord3D(2, 0, 1), assignedRecipeId: "build");
        layout.AddPlaceable(instance);
        layout.SetRoute(Direct("finished", "product", 1, instance.GetExternalPorts().Last(), sink.GetExternalPorts().Single()));
        return (catalog, layout, instance, sink);
    }

    private static PortDef Port(string id, Direction3D face, PortDirection direction) => new(id, GridCoord3D.Zero, face, direction);

    private static TransportRoute Direct(string id, string item, double rate, WorldPort source, WorldPort target, PackageContents? package = null) =>
        new(id, item, FlowChannel.Solid, rate, source, target, [], 0, isDirectCoupling: true, package: package);
}
