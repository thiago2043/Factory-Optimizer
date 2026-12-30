using FactoryOptimizer.Core.Application;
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
using System.Text.Json.Nodes;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

/// <summary>
/// Valida a detecção genérica de estágio terminal de pós-processamento (1 entrada com buffer)
/// após o consumidor duplo no barramento 3D, preservando o isolamento das estratégias existentes.
/// </summary>
public sealed class Stage46PostProcessingBusTests
{
    private static (FactoryCatalog Catalog, BuildSpace Space, GameRuleset Ruleset, PhysicsConfig Physics)
        CreateSyntheticPostBusCatalog(bool addSecondDownstreamStage = false)
    {
        var catalog = new FactoryCatalog();
        foreach (var id in new[] { "ore0", "ingot0", "plate0", "ore1", "ingot1", "plate1", "alloy", "gear" })
            catalog.RegisterItem(new ItemDef(id));
        if (addSecondDownstreamStage)
            catalog.RegisterItem(new ItemDef("super_gear"));

        var beltCells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var beltOuts = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East)
        };
        var beltIns = beltOuts
            .SelectMany(o => new[] { Direction3D.North, Direction3D.South, Direction3D.East, Direction3D.West, Direction3D.Up, Direction3D.Down }
                .Select(f => new TransportPort(o.Cell, f)))
            .ToArray();
        catalog.RegisterTransportPiece(new TransportPieceDef("belt2x1", "Esteira", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(1, 0, 0), beltCells, maxRatePerSecond: 4, routingCost: 1,
            connections: new TransportConnections([], beltOuts, InputPorts: beltIns, BeltInputs: beltIns)));

        var limitCells = (from x in Enumerable.Range(1, 2) from y in Enumerable.Range(0, 2) from z in Enumerable.Range(0, 2)
            select new GridCoord3D(x, y, z)).ToArray();
        catalog.RegisterTransportPiece(new TransportPieceDef("limit2x2", "Limit", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(2, 1, 0), limitCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([],
                [new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East), new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)],
                Distribution: OutputDistribution.RoundRobin),
            bufferCapacity: 2, takeUnitsPerVolume: 1));

        catalog.RegisterTransportPiece(new TransportPieceDef("stack2x2", "Stack", FlowChannel.Solid,
            TransportSegmentKind.BeltOrPipe, new GridCoord3D(2, 1, 0), limitCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([],
                [new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East), new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)],
                BeltInputs: [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West), new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)]),
            bufferCapacity: 5, stackSize: 5));

        var descCells = new[] { new GridCoord3D(1, 1, 0), new GridCoord3D(1, 0, 0), new GridCoord3D(2, 0, 0) };
        catalog.RegisterTransportPiece(new TransportPieceDef("desc2x2", "Descida", FlowChannel.Solid,
            TransportSegmentKind.RampOrLiftDown, new GridCoord3D(2, 0, 0), descCells, maxRatePerSecond: 4, routingCost: 2,
            connections: new TransportConnections([],
                [new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.East)],
                InputPorts: [new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.West)],
                BeltInputs: [new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.West)])));

        PortDef[] AllInputs(int sx, int sz) =>
            (from x in Enumerable.Range(0, sx) from z in Enumerable.Range(0, sz)
                from f in new[] { Direction3D.North, Direction3D.South, Direction3D.East, Direction3D.West, Direction3D.Up }
                where (x == 0 && f == Direction3D.West) || (x == sx - 1 && f == Direction3D.East) ||
                      (z == 0 && f == Direction3D.North) || (z == sz - 1 && f == Direction3D.South) ||
                      f == Direction3D.Up
                select new PortDef($"in-{x}-{z}-{f}", new GridCoord3D(x, 0, z), f, PortDirection.Input, isBeltInput: true)).ToArray();

        catalog.RegisterMachine(new MachineDef("ext0", new GridCoord3D(5, 5, 5), speedMultiplier: 2,
            ports: [new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)], tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("ext1", new GridCoord3D(5, 5, 5), speedMultiplier: 2,
            ports: [new PortDef("out", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output)], tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("pre0", new GridCoord3D(5, 2, 3),
            ports: AllInputs(5, 3).Concat([new PortDef("out-1", new(4, 0, 0), Direction3D.East, PortDirection.Output)]).ToArray()));
        catalog.RegisterMachine(new MachineDef("proc0", new GridCoord3D(5, 3, 4),
            ports: AllInputs(5, 4).Concat([new PortDef("out-1", new(4, 0, 1), Direction3D.East, PortDirection.Output)]).ToArray()));
        catalog.RegisterMachine(new MachineDef("pre1", new GridCoord3D(5, 2, 3),
            ports: AllInputs(5, 3).Concat([new PortDef("out-1", new(4, 0, 0), Direction3D.East, PortDirection.Output)]).ToArray()));
        catalog.RegisterMachine(new MachineDef("proc1", new GridCoord3D(5, 3, 4),
            ports: AllInputs(5, 4).Concat([new PortDef("out-1", new(4, 0, 1), Direction3D.East, PortDirection.Output)]).ToArray()));

        var consPorts = new List<PortDef>
        {
            new("out-1", new(5, 0, 2), Direction3D.East, PortDirection.Output),
            new("out-2", new(5, 0, 3), Direction3D.East, PortDirection.Output)
        };
        var consPaths = new List<MachinePortPath>();
        int cid = 0;
        void AddConsPort(GridCoord3D c, Direction3D f, string buf)
        {
            string id = $"in-{++cid}";
            consPorts.Add(new PortDef(id, c, f, PortDirection.Input, isBeltInput: true));
            consPaths.Add(new MachinePortPath(id, BufferId: buf));
        }
        foreach (int z in new[] { 0, 1 })
        {
            AddConsPort(new(0, 0, z), Direction3D.West, "slot2");
            AddConsPort(new(0, 0, z), Direction3D.North, "slot2");
            AddConsPort(new(1, 0, z), Direction3D.North, "slot2");
        }
        foreach (int z in new[] { 4, 5 })
        {
            AddConsPort(new(0, 0, z), Direction3D.West, "slot1");
            AddConsPort(new(0, 0, z), Direction3D.South, "slot1");
            AddConsPort(new(1, 0, z), Direction3D.South, "slot1");
        }
        catalog.RegisterMachine(new MachineDef("consumer", new GridCoord3D(6, 4, 6), speedMultiplier: 2,
            ports: consPorts, buffers: [new MachineBuffer("slot1", 1), new MachineBuffer("slot2", 1)],
            inputPaths: consPaths, outputPriority: ["out-1", "out-2"]));

        var postPorts = new[]
        {
            new PortDef("in-0", new(0, 0, 0), Direction3D.West, PortDirection.Input, isBeltInput: true),
            new PortDef("in-1", new(0, 0, 1), Direction3D.West, PortDirection.Input, isBeltInput: true),
            new PortDef("out-1", new(4, 0, 0), Direction3D.East, PortDirection.Output)
        };
        var postPaths = new[]
        {
            new MachinePortPath("in-0", BufferId: "slot1"),
            new MachinePortPath("in-1", BufferId: "slot1")
        };
        catalog.RegisterMachine(new MachineDef("post_proc", new GridCoord3D(5, 3, 4), speedMultiplier: 2,
            ports: postPorts, buffers: [new MachineBuffer("slot1", 1)], inputPaths: postPaths));
        if (addSecondDownstreamStage)
        {
            catalog.RegisterMachine(new MachineDef("post_proc2", new GridCoord3D(5, 3, 4), speedMultiplier: 2,
                ports: postPorts, buffers: [new MachineBuffer("slot1", 1)], inputPaths: postPaths));
        }

        catalog.RegisterRecipe(new RecipeDef("r_ext0", 10, "ext0", null, new Dictionary<string, double> { ["ore0"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_ext1", 10, "ext1", null, new Dictionary<string, double> { ["ore1"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r_pre0", 0.01, "pre0", new Dictionary<string, double> { ["ore0"] = 1 }, new Dictionary<string, double> { ["ingot0"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_proc0", 0.01, "proc0", new Dictionary<string, double> { ["ingot0"] = 1 }, new Dictionary<string, double> { ["plate0"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_pre1", 0.01, "pre1", new Dictionary<string, double> { ["ore1"] = 1 }, new Dictionary<string, double> { ["ingot1"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_proc1", 0.01, "proc1", new Dictionary<string, double> { ["ingot1"] = 1 }, new Dictionary<string, double> { ["plate1"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("r_cons_a", 3.75, "consumer", new Dictionary<string, double> { ["plate0"] = 1, ["plate1"] = 1 }, new Dictionary<string, double> { ["alloy"] = 1 },
            inputPositions: [new RecipePosition("slot1", "plate0"), new RecipePosition("slot2", "plate1")]));
        catalog.RegisterRecipe(new RecipeDef("r_cons_b", 3.75, "consumer", new Dictionary<string, double> { ["plate1"] = 1, ["plate0"] = 1 }, new Dictionary<string, double> { ["alloy"] = 1 },
            inputPositions: [new RecipePosition("slot1", "plate1"), new RecipePosition("slot2", "plate0")]));
        catalog.RegisterRecipe(new RecipeDef("r_post", 6.25, "post_proc", new Dictionary<string, double> { ["alloy"] = 1 }, new Dictionary<string, double> { ["gear"] = 1 },
            inputPositions: [new RecipePosition("slot1", "alloy")]));
        if (addSecondDownstreamStage)
        {
            catalog.RegisterRecipe(new RecipeDef("r_post2", 6.25, "post_proc2", new Dictionary<string, double> { ["gear"] = 1 }, new Dictionary<string, double> { ["super_gear"] = 1 },
                inputPositions: [new RecipePosition("slot1", "gear")]));
        }

        var sellPorts = (from x in Enumerable.Range(0, 3) from z in Enumerable.Range(0, 3)
            from face in new[] { Direction3D.North, Direction3D.South, Direction3D.West, Direction3D.East, Direction3D.Up }
            select new PortDef($"s-{x}-{z}-{face}", new GridCoord3D(x, 0, z), face, PortDirection.Input, isBeltInput: true)).ToArray();
        var sellTemplate = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone, GridCoord3D.Zero, new GridCoord3D(3, 1, 3),
            sellPorts, placementMode: AnchorPlacementMode.AutoPlaceFixedSize);

        var space = new BuildSpace(
        [
            new BoundingBox3D(new GridCoord3D(0, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(30, 0, 0), new GridCoord3D(30, 14, 30)),
            new BoundingBox3D(new GridCoord3D(0, 0, 30), new GridCoord3D(30, 14, 30))
        ], fixedAnchors: [sellTemplate]);
        var ruleset = new Voxel3DRuleset(supportsFreefall: true);
        var physics = PhysicsConfig.Default with { AllowBackboardFreefall = true, AllowDirectCoupling = true };
        return (catalog, space, ruleset, physics);
    }

    [Fact]
    public void TryProbePostConsumerTopology_DetectsGenericSyntheticPostProcessedChain()
    {
        var (catalog, space, ruleset, physics) = CreateSyntheticPostBusCatalog();
        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["gear"] = 12.0 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);

        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };

        // Estratégias existentes sem opt-in continuam rejeitando cadeias com pós-processamento.
        Assert.Null(SidePickupBusPlacer.TryAnalyzeGeometry(catalog, plan, space, ruleset, routing));
        Assert.Empty(SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, plan, space, ruleset, routing));

        var probe = SidePickupBusPlacer.TryProbePostConsumerTopology(catalog, plan, space, ruleset, routing);
        Assert.NotNull(probe);
        Assert.Equal("r_cons_a", probe!.ConsumerPrimaryRecipeId);
        Assert.Equal("r_cons_b", probe.ConsumerMirrorRecipeId);
        Assert.Equal("consumer", probe.ConsumerMachineId);
        Assert.Equal("r_post", probe.PostConsumerRecipeId);
        Assert.Equal("post_proc", probe.PostConsumerMachineId);
        Assert.Equal("alloy", probe.PostInputItemId);
        Assert.Equal("gear", probe.PostOutputItemId);
        Assert.Equal("r_pre0", probe.Chain0PreRecipeId);
        Assert.Equal("r_pre1", probe.Chain1PreRecipeId);
        Assert.Contains("r_ext0", probe.Chain0ExtractorRecipeIds);
        Assert.Contains("r_ext1", probe.Chain1ExtractorRecipeIds);
    }

    [Fact]
    public void TryProbePostConsumerTopology_RejectsChainWithSecondDownstreamStage()
    {
        var (catalog, space, ruleset, physics) = CreateSyntheticPostBusCatalog(addSecondDownstreamStage: true);
        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["super_gear"] = 12.0 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);

        var routing = RoutingOptions.FromPhysics(physics) with { TransportPieces = catalog.TransportPieces.Values.ToArray() };
        Assert.Null(SidePickupBusPlacer.TryProbePostConsumerTopology(catalog, plan, space, ruleset, routing));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void TryProbePostConsumerTopology_RecognizesLivingAlloyGearOnT3LProject()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json");

        var session = new FactorySession();
        session.LoadProjectFromFile(path);
        var catalog = session.Catalog;
        var reference = session.ActiveLayout!;
        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["living alloy gear"] = 16.0 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);

        var routing = RoutingOptions.FromPhysics(reference.Physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray(),
            AllowIntermediateRoutingLayers = true
        };

        var probe = SidePickupBusPlacer.TryProbePostConsumerTopology(catalog, plan, reference.Space, reference.Ruleset, routing);
        Assert.NotNull(probe);
        Assert.Equal("living alloy gear craft", probe!.PostConsumerRecipeId);
        Assert.Equal("assembler advanced", probe.PostConsumerMachineId);
        Assert.Equal("dual assembler advanced", probe.ConsumerMachineId);
        Assert.NotNull(probe.Chain0PreRecipeId);
        Assert.NotNull(probe.Chain1PreRecipeId);
    }

    private static TransportCell MakeUnitPieceCell(
        TransportPieceDef piece, GridCoord3D pos, Direction3D incoming, Direction3D outgoing,
        int outIdx, int unitsPerVolume, bool isSidePickup = false, Direction3D? heading = null) =>
        new(pos, incoming, outgoing, piece.Channel, piece.SegmentKind, piece.Id, piece.CustomChannelId,
            pos, piece.ObjectCount, heading ?? outgoing, outIdx, pos, incoming,
            IsSidePickup: isSidePickup, UnitsPerVolume: unitsPerVolume);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SidePickupNetFlow_LooseSharedBelt_AcceptsDrainedAndRejectsOverloaded(bool includeTap, bool expectCapError)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));

        var unit = new[] { GridCoord3D.Zero };
        var allFaces = new[] { Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West };
        var beltIns = allFaces.Select(f => new TransportPort(GridCoord3D.Zero, f)).ToArray();
        var belt = new TransportPieceDef("belt1x1", "Esteira", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, unit, maxRatePerSecond: 4.0, routingCost: 1,
            connections: new TransportConnections([], [new TransportPort(GridCoord3D.Zero, Direction3D.East)],
                InputPorts: beltIns, BeltInputs: beltIns));
        var tap = new TransportPieceDef("tap1x1", "Retirada", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, unit, maxRatePerSecond: 2.0, routingCost: 1,
            connections: new TransportConnections([], [new TransportPort(GridCoord3D.Zero, Direction3D.East)],
                InputPorts: [new TransportPort(GridCoord3D.Zero, Direction3D.West)]),
            bufferCapacity: 1, takeUnitsPerVolume: 1);
        catalog.RegisterTransportPiece(belt);
        catalog.RegisterTransportPiece(tap);

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var sinkDef = new MachineDef("sink", new GridCoord3D(1, 1, 1),
            ports:
            [
                new PortDef("in-w", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, isBeltInput: true),
                new PortDef("in-n", GridCoord3D.Zero, Direction3D.North, PortDirection.Input, isBeltInput: true)
            ],
            buffers: [new MachineBuffer("b1", 1)],
            inputPaths: [new MachinePortPath("in-w", "b1"), new MachinePortPath("in-n", "b1")]);
        catalog.RegisterMachine(srcDef);
        catalog.RegisterMachine(sinkDef);
        catalog.RegisterRecipe(new RecipeDef("r_tap", 2.0, "sink",
            new Dictionary<string, double> { ["ore"] = 3.0 }, new Dictionary<string, double>(),
            inputPositions: [new RecipePosition("b1", "ore", 3)]));

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 4, 10))]);
        var layout = new FactoryLayout(space, new Voxel3DRuleset(supportsFreefall: true), PhysicsConfig.Default);
        var srcA = new MachineInstance("srcA", srcDef, new GridCoord3D(0, 0, 4), 0);
        var srcB = new MachineInstance("srcB", srcDef, new GridCoord3D(3, 0, 3), 1); // saída Sul para (3,0,4)
        var sink = new MachineInstance("sink", sinkDef, new GridCoord3D(5, 0, 4), 0);
        var tapSink = new MachineInstance("tapSink", sinkDef, new GridCoord3D(2, 0, 6), 0, "r_tap");
        layout.AddPlaceable(srcA);
        layout.AddPlaceable(srcB);
        layout.AddPlaceable(sink);
        layout.AddPlaceable(tapSink);

        var srcAPort = srcA.GetExternalPorts().Single(p => p.Definition.Direction == PortDirection.Output);
        var srcBPort = srcB.GetExternalPorts().Single(p => p.Definition.Direction == PortDirection.Output);
        var sinkIn = sink.GetExternalPorts().Single(p => p.WorldFace == Direction3D.West);
        var tapSinkIn = tapSink.GetExternalPorts().Single(p => p.WorldFace == Direction3D.North);

        // main-a (3.0/s) + main-b (2.0/s) = 5.0/s em (3,0,4) e (4,0,4), acima de 4.0/s sem retirada lateral.
        layout.SetRoute(new TransportRoute("main-a", "ore", FlowChannel.Solid, 3.0, srcAPort, sinkIn,
        [
            MakeUnitPieceCell(belt, new(1, 0, 4), Direction3D.East, Direction3D.East, 0, 1),
            MakeUnitPieceCell(belt, new(2, 0, 4), Direction3D.East, Direction3D.East, 0, 1),
            MakeUnitPieceCell(belt, new(3, 0, 4), Direction3D.East, Direction3D.East, 0, 1),
            MakeUnitPieceCell(belt, new(4, 0, 4), Direction3D.East, Direction3D.East, 0, 1)
        ], 4));
        layout.SetRoute(new TransportRoute("main-b", "ore", FlowChannel.Solid, 2.0, srcBPort, sinkIn,
        [
            MakeUnitPieceCell(belt, new(3, 0, 4), Direction3D.South, Direction3D.East, 0, 1),
            MakeUnitPieceCell(belt, new(4, 0, 4), Direction3D.East, Direction3D.East, 0, 1)
        ], 2));

        if (includeTap)
        {
            layout.SetRoute(new TransportRoute("tap-a", "ore", FlowChannel.Solid, 1.5, srcAPort, tapSinkIn,
            [
                MakeUnitPieceCell(tap, new(2, 0, 5), Direction3D.South, Direction3D.South, 0, 1, isSidePickup: true)
            ], 1));
        }

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog);
        if (expectCapError)
            Assert.Contains(report.Errors, e => e.Code == "TRANSPORT_CAPACITY");
        else
            Assert.DoesNotContain(report.Errors, e => e.Code == "TRANSPORT_CAPACITY");
        Assert.Equal(!expectCapError, report.IsValid);
    }

    [Theory]
    [InlineData(true, OutputDistribution.RoundRobin, 5, 2, false)]
    [InlineData(true, OutputDistribution.RoundRobin, 5, 1, false)]
    [InlineData(true, OutputDistribution.RoundRobin, 1, 2, true)]
    [InlineData(false, OutputDistribution.RoundRobin, 1, 2, true)]
    [InlineData(true, OutputDistribution.FirstCompatible, 5, 2, true)]
    public void SidePickupNetFlow_PackedRepackingPiece_AcceptsDrainedRoundRobinAndRejectsOverloaded(
        bool includeTaps, OutputDistribution distribution, int unitsTaken, int routesPerOutput, bool expectPackageCapError)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));

        var unit = new[] { GridCoord3D.Zero };
        var allFaces = new[] { Direction3D.North, Direction3D.East, Direction3D.South, Direction3D.West };
        var beltIns = allFaces.Select(f => new TransportPort(GridCoord3D.Zero, f)).ToArray();
        var belt = new TransportPieceDef("belt1x1", "Esteira", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, unit, maxRatePerSecond: 4.0, routingCost: 1,
            connections: new TransportConnections([], [new TransportPort(GridCoord3D.Zero, Direction3D.East)],
                InputPorts: beltIns, BeltInputs: beltIns));
        var repack = new TransportPieceDef("repack1x1", "Reempilhador", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, unit, maxRatePerSecond: 1.33, maxPackedRatePerSecond: 1.33, routingCost: 2,
            connections: new TransportConnections([],
                [new TransportPort(GridCoord3D.Zero, Direction3D.East), new TransportPort(GridCoord3D.Zero, Direction3D.South)],
                InputPorts: [new TransportPort(GridCoord3D.Zero, Direction3D.West)],
                Distribution: distribution),
            bufferCapacity: 5, stackSize: 5);
        var tap = new TransportPieceDef("tap1x1", "Retirada", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            GridCoord3D.Zero, unit, maxRatePerSecond: 6.0, routingCost: 1,
            connections: new TransportConnections([], [new TransportPort(GridCoord3D.Zero, Direction3D.East)],
                InputPorts: [new TransportPort(GridCoord3D.Zero, Direction3D.West)]),
            bufferCapacity: unitsTaken, takeUnitsPerVolume: unitsTaken);
        catalog.RegisterTransportPiece(belt);
        catalog.RegisterTransportPiece(repack);
        catalog.RegisterTransportPiece(tap);

        var srcDef = new MachineDef("src", new GridCoord3D(1, 1, 1),
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]);
        var sinkDef = new MachineDef("sink", new GridCoord3D(1, 1, 1),
            ports:
            [
                new PortDef("in-w", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, isBeltInput: true),
                new PortDef("in-n", GridCoord3D.Zero, Direction3D.North, PortDirection.Input, isBeltInput: true)
            ],
            buffers: [new MachineBuffer("b1", 1)],
            inputPaths: [new MachinePortPath("in-w", "b1"), new MachinePortPath("in-n", "b1")]);
        catalog.RegisterMachine(srcDef);
        catalog.RegisterMachine(sinkDef);
        catalog.RegisterRecipe(new RecipeDef("r_tap", 1.0, "sink",
            new Dictionary<string, double> { ["ore"] = 5.0 }, new Dictionary<string, double>(),
            inputPositions: [new RecipePosition("b1", "ore", 5)]));

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 4, 10))]);
        var layout = new FactoryLayout(space, new Voxel3DRuleset(supportsFreefall: true), PhysicsConfig.Default);
        var src = new MachineInstance("src", srcDef, new GridCoord3D(0, 0, 4), 0);
        var sinkEast = new MachineInstance("sinkE", sinkDef, new GridCoord3D(5, 0, 4), 0);
        var sinkSouth = new MachineInstance("sinkS", sinkDef, new GridCoord3D(3, 0, 6), 0);
        var tapSink1 = new MachineInstance("tapS1", sinkDef, new GridCoord3D(1, 0, 6), 0, "r_tap");
        var tapSink2 = new MachineInstance("tapS2", sinkDef, new GridCoord3D(2, 0, 6), 0, "r_tap");
        layout.AddPlaceable(src);
        layout.AddPlaceable(sinkEast);
        layout.AddPlaceable(sinkSouth);
        layout.AddPlaceable(tapSink1);
        layout.AddPlaceable(tapSink2);

        var srcPort = src.GetExternalPorts().Single(p => p.Definition.Direction == PortDirection.Output);
        var sinkEIn = sinkEast.GetExternalPorts().Single(p => p.WorldFace == Direction3D.West);
        var sinkSIn = sinkSouth.GetExternalPorts().Single(p => p.WorldFace == Direction3D.North);
        var tapS1In = tapSink1.GetExternalPorts().Single(p => p.WorldFace == Direction3D.North);
        var tapS2In = tapSink2.GetExternalPorts().Single(p => p.WorldFace == Direction3D.North);
        var pkg = new PackageContents("ore", 5);

        // Dividir um ramal em várias rotas preserva a mesma vazão física de 1.5 volumes/s naquele ramal.
        for (int i = 0; i < routesPerOutput; i++)
        {
            layout.SetRoute(new TransportRoute($"trunk-e-{i}", "ore", FlowChannel.Solid, 1.5 / routesPerOutput, srcPort, sinkEIn,
            [
                MakeUnitPieceCell(belt, new(1, 0, 4), Direction3D.East, Direction3D.East, 0, 5),
                MakeUnitPieceCell(belt, new(2, 0, 4), Direction3D.East, Direction3D.East, 0, 5),
                MakeUnitPieceCell(repack, new(3, 0, 4), Direction3D.East, Direction3D.East, 0, 5, heading: Direction3D.East),
                MakeUnitPieceCell(belt, new(4, 0, 4), Direction3D.East, Direction3D.East, 0, 5)
            ], 4, package: pkg));
            layout.SetRoute(new TransportRoute($"trunk-s-{i}", "ore", FlowChannel.Solid, 1.5 / routesPerOutput, srcPort, sinkSIn,
            [
                MakeUnitPieceCell(belt, new(1, 0, 4), Direction3D.East, Direction3D.East, 0, 5),
                MakeUnitPieceCell(belt, new(2, 0, 4), Direction3D.East, Direction3D.East, 0, 5),
                MakeUnitPieceCell(repack, new(3, 0, 4), Direction3D.East, Direction3D.South, 1, 5, heading: Direction3D.East),
                MakeUnitPieceCell(belt, new(3, 0, 5), Direction3D.South, Direction3D.South, 0, 5)
            ], 4, package: pkg));
        }

        if (includeTaps)
        {
            // A mesma demanda de 10 u/s é impossível com retiradas de uma unidade de cada uma das três pilhas/s.
            layout.SetRoute(new TransportRoute("tap-1", "ore", FlowChannel.Solid, 5.0, srcPort, tapS1In,
            [
                MakeUnitPieceCell(tap, new(1, 0, 5), Direction3D.South, Direction3D.South, 0, 1, isSidePickup: true)
            ], 1));
            layout.SetRoute(new TransportRoute("tap-2", "ore", FlowChannel.Solid, 5.0, srcPort, tapS2In,
            [
                MakeUnitPieceCell(tap, new(2, 0, 5), Direction3D.South, Direction3D.South, 0, 1, isSidePickup: true)
            ], 1));
        }

        var report = LayoutValidationPipeline.CreateDefault().Validate(layout, catalog.TransportPieces.Values, catalog);
        if (expectPackageCapError)
            Assert.Contains(report.Errors, e => e.Code == "TRANSPORT_PACKAGE_CAP" && e.Location == new GridCoord3D(3, 0, 4));
        else
            Assert.Empty(report.Errors);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("living alloy gear", false)]
    [InlineData(null, false)]
    [InlineData("living alloy gear", true)]
    public void CentralLPostOptimizer_T3L_LivingAlloyGear_BeatsDiamondCharm_ValidAndSteadyState(
        string? focusItemId, bool addCheaperIncompatibleRamp)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json");

        var repository = new JsonProjectRepository();
        string data = File.ReadAllText(path);
        if (addCheaperIncompatibleRamp)
        {
            var document = JsonNode.Parse(data)!;
            var transports = document["transportPieces"]!.AsArray();
            var ramp = transports.Single(piece => piece!["id"]!.GetValue<string>() == "rampa subida 2x3x3")!.DeepClone();
            ramp["id"] = "rampa alternativa";
            ramp["routingCost"] = ramp["routingCost"]!.GetValue<double>() / 2;
            foreach (var output in ramp["connections"]!["outputs"]!.AsArray())
                output!["exitOffset"] = null;
            transports.Add(ramp);
            data = document.ToJsonString();
        }
        var project = repository.Deserialize(data);
        var catalog = project.Catalog;
        var reference = project.Layout!;
        var pieces = catalog.TransportPieces.Values.ToArray();
        var routing = RoutingOptions.FromPhysics(reference.Physics) with
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true
        };

        var optimizer = new PlotProfitOptimizer();
        var report = optimizer.OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(focusItemId: focusItemId),
            reference.Space,
            reference.Ruleset,
            placementOptions: new PlacementOptions { Physics = reference.Physics },
            routingOptions: routing,
            physicsConfig: reference.Physics);

        Assert.True(report.IsFeasible, report.Message);
        Assert.NotNull(report.Layout);
        Assert.True(report.ActualNetProfitPerMinute >= 165_000_000_000.0,
            $"Lucro abaixo de $165B/min: {report.ActualNetProfitPerMinute:N0}/min");

        var layout = report.Layout!;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        Assert.Equal(236, machines.Length);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(layout, pieces, catalog);
        Assert.True(validation.IsValid, string.Join(" | ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));
        Assert.Empty(validation.Errors);
        Assert.DoesNotContain(layout.Routes.Values.SelectMany(route => route.Cells), cell => cell.PieceId == "rampa alternativa");

        double slowestCycle = machines
            .SelectMany(m => m.AssignedRecipeIds.Select(r => 1.0 / catalog.Recipes[r].CyclesPerSecond(m.Definition, 1)))
            .DefaultIfEmpty(1).Max();
        var (before, after) = TransportTimeline.MeasureProduction(layout, catalog, slowestCycle);
        Assert.False(before.Truncated);
        Assert.False(after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);

        long waitBefore = before.Machines.Sum(m => m.WaitingUnitsOutside);
        long waitAfter = after.Machines.Sum(m => m.WaitingUnitsOutside);
        Assert.True(waitAfter <= waitBefore + 10, $"Fila crescente: {waitBefore} -> {waitAfter}.");

        var guide = BuildGuidePlanner.Create(layout, catalog);
        Assert.True(guide.Steps.Count > 0);
        Assert.All(guide.OrderHints, h => Assert.NotNull(h.FirstReceiver));
        var seenEntities = guide.Steps.SelectMany(s => s.EntityIds).ToList();
        var seenPieces = guide.Steps.SelectMany(s => s.TransportPieces.Select(p => p.Key)).ToList();
        Assert.Equal(guide.TotalPieceCount, seenEntities.Count + seenPieces.Count);
    }

    [Fact]
    public void PlannedStackDeliveryDoesNotFallBackToDirectLooseDelivery()
    {
        var layout = new FactoryLayout(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(4, 1, 2)),
            new Grid2DRuleset());
        var source = new WorldPort(new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output),
            GridCoord3D.Zero, Direction3D.East);
        var target = new WorldPort(new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input),
            GridCoord3D.One with { Y = 0, Z = 0 }, Direction3D.West);
        var net = new RouteNetRequest("feed", "ore", FlowChannel.Solid, 1, source, target);
        var router = new PathFinder3DRouter();
        Assert.True(router.RouteAll(layout, [net], new RoutingOptions()).AllRouted);
        Assert.False(router.RouteAll(layout, [net with { MinimumArrivalUnitsPerVolume = 5 }], new RoutingOptions()).AllRouted);
        Assert.True(router.RouteAll(layout,
            [net with { Package = new PackageContents("ore", 5), MinimumArrivalUnitsPerVolume = 5 }],
            new RoutingOptions()).AllRouted);
    }

    [Theory]
    [InlineData(true, 923.5)]
    [InlineData(false, 575.5)]
    [Trait("Category", "Integration")]
    public void OptimizerSellsCustomProductOnOverlappingOrUnequalTerrain(bool overlappingL, double minimumPerMinute)
    {
        string data = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json"))
            .Replace("\"living alloy\"", "\"liga beta\"", StringComparison.Ordinal)
            .Replace("\"living alloy (a)\"", "\"prensagem alfa\"", StringComparison.Ordinal)
            .Replace("\"living alloy (b)\"", "\"prensagem espelhada\"", StringComparison.Ordinal);
        var project = new JsonProjectRepository().Deserialize(data);
        var catalog = project.Catalog;
        Assert.True(catalog.RemoveRecipe("living alloy gear craft"));
        var shiftedOrigin = new GridCoord3D(-7, 0, -11);
        BoundingBox3D[] regions = overlappingL
            ? [new(shiftedOrigin, new(60, 14, 30)), new(shiftedOrigin, new(30, 14, 60))]
            : [new(GridCoord3D.Zero, new(30, 14, 30)), new(new(30, 0, 0), new(31, 14, 30))];
        var space = new BuildSpace(regions, fixedAnchors: project.BuildSpace.FixedAnchors);
        var routing = RoutingOptions.FromPhysics(project.Physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray(),
            AllowIntermediateRoutingLayers = true
        };
        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(catalog,
            new PlotProfitRequest(focusItemId: "liga beta"), space, project.Ruleset,
            new PlacementOptions { Physics = project.Physics }, routing, project.Physics);
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);
        var layout = report.Layout!;
        foreach (var region in space.AllowedRegions)
            Assert.Contains(layout.Placeables.Values.OfType<MachineInstance>(),
                machine => region.Contains(machine.Origin) && machine.AssignedRecipeId == "prensagem alfa");

        var sells = layout.Space.FixedAnchors.Where(anchor => anchor.Kind == FixedAnchorKind.SellZone)
            .SelectMany(anchor => anchor.GetExternalPorts()).Select(port => port.Key).ToHashSet();
        var before = TransportTimeline.Run(layout, catalog, 720, maxEvents: 3_000_000);
        var after = TransportTimeline.Run(layout, catalog, 1320, maxEvents: 5_000_000);
        Assert.False(before.Truncated);
        Assert.False(after.Truncated);
        Assert.True(after.Machines.Sum(machine => machine.WaitingUnitsOutside) <=
            before.Machines.Sum(machine => machine.WaitingUnitsOutside) + 10);
        double Sold(TransportTimelineResult result) => result.Deliveries.Where(delivery => delivery.ItemId == "liga beta" &&
            sells.Contains(layout.Routes[delivery.RouteId].TargetPort.Key)).Sum(delivery => delivery.Units);
        double perMinute = (Sold(after) - Sold(before)) * 60 / (after.Seconds - before.Seconds);
        Assert.True(perMinute >= minimumPerMinute, $"Vazão medida: {perMinute:F2}/min.");
        if (overlappingL)
        {
            var productRoutes = layout.Routes.Values.Where(route => route.ItemId == "liga beta").ToArray();
            Assert.Contains(productRoutes, route => route.IsDirectCoupling);
            Assert.Contains(productRoutes, route => route.Cells.Count > 0);
        }
    }

    [Fact]
    public void SidePickupBusPlacer_TwoByTwoTallFinals_CompactCorridorFitsWithoutOverlap()
    {
        var (catalog, lSpace, ruleset, physics) = CreateSyntheticPostBusCatalog();
        Assert.True(catalog.RemoveRecipe("r_post"));
        var sellTemplate = lSpace.FixedAnchors.Single();
        var singleSpace = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))],
            fixedAnchors: [sellTemplate]);
        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["alloy"] = 5.33 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);

        var routing = RoutingOptions.FromPhysics(physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray(),
            AllowIntermediateRoutingLayers = true
        };
        var bus = SidePickupBusPlacer.TryBuild(catalog, plan, singleSpace, ruleset,
            new PlacementOptions { Physics = physics }, routing, compactCorridor: true);
        Assert.NotNull(bus);
        Assert.True(bus!.Placement.AllPlaced);

        var layout = bus.Placement.Layout;
        var final0 = layout.Placeables.Values.OfType<MachineInstance>().Single(m => m.Definition.Id == "proc0");
        var final1 = layout.Placeables.Values.OfType<MachineInstance>().Single(m => m.Definition.Id == "proc1");
        Assert.False(final0.Bounds.Intersects(final1.Bounds));

        var northIntakes = final1.GetExternalPorts()
            .Where(p => p.Definition.Direction != PortDirection.Output && p.WorldFace == Direction3D.North)
            .Select(p => p.ExternalNeighborCell)
            .Distinct()
            .ToArray();
        Assert.NotEmpty(northIntakes);
        Assert.All(northIntakes, cell => Assert.False(layout.IsCellOccupied(cell),
            $"Entrada Norte de final1 bloqueada em {cell}."));
    }

    [Fact]
    public void SidePickupBusPlacer_EastExtras_StayOnDeck2AndNeverBlockServiceCorridorOrPorts()
    {
        var (catalog, lSpace, ruleset, physics) = CreateSyntheticPostBusCatalog();
        Assert.True(catalog.RemoveRecipe("r_post"));
        var sellTemplate = lSpace.FixedAnchors.Single();
        var singleSpace = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))],
            fixedAnchors: [sellTemplate]);
        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["alloy"] = 5.33 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);

        var routing = RoutingOptions.FromPhysics(physics) with
        {
            TransportPieces = catalog.TransportPieces.Values.ToArray(),
            AllowIntermediateRoutingLayers = true
        };
        var bus = SidePickupBusPlacer.TryBuild(catalog, plan, singleSpace, ruleset,
            new PlacementOptions { Physics = physics }, routing, compactCorridor: false);
        Assert.NotNull(bus);
        Assert.True(bus!.Placement.AllPlaced);

        var layout = bus.Placement.Layout;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        var extractors = machines.Where(m => m.Definition.Id is "ext0" or "ext1").ToArray();
        Assert.Equal(54, extractors.Length);

        var eastExtras = extractors.Where(m => m.Origin.X >= 24).ToArray();
        Assert.Equal(6, eastExtras.Length);
        Assert.All(eastExtras, m => Assert.Equal(9, m.Origin.Y));
        Assert.DoesNotContain(extractors, m => m.Bounds.MaxExclusive.X > 24 && m.Bounds.Min.Y < 9 && m.Bounds.MaxExclusive.Y > 4);

        var processorPorts = machines
            .Where(m => m.Definition.Id is "pre0" or "pre1" or "proc0" or "proc1")
            .SelectMany(m => m.GetExternalPorts())
            .Select(p => p.ExternalNeighborCell)
            .ToHashSet();
        foreach (var extra in eastExtras)
        {
            Assert.DoesNotContain(bus.ReservedBusZones, zone => extra.Bounds.Intersects(zone));
            Assert.DoesNotContain(processorPorts, cell => extra.Bounds.Contains(cell));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CentralLPost_WithoutPostStage_RoutesDirectAndBeltedConsumerSales()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json");
        var session = new FactorySession();
        session.LoadProjectFromFile(path);
        var catalog = session.Catalog;
        Assert.True(catalog.RemoveRecipe("living alloy gear craft"));
        var reference = session.ActiveLayout!;
        var plan = new SimplexProductionSolver().Solve(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["living alloy"] = 15.4 }));
        Assert.Equal(ProductionSolveStatus.Optimal, plan.Status);

        var pieces = catalog.TransportPieces.Values.ToArray();
        var routing = RoutingOptions.FromPhysics(reference.Physics) with
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true
        };
        var geom = SidePickupBusPlacer.TryAnalyzeMultiRegionGeometries(catalog, plan, reference.Space, reference.Ruleset, routing)
            .Single(g => g.Strategy == "central_l_post");
        var bus = SidePickupBusPlacer.TryBuildMultiRegion(catalog, plan, reference.Space, reference.Ruleset,
            new PlacementOptions { Physics = reference.Physics }, routing, geom, allowedRecipeIds: null, (_, _) => null);
        Assert.NotNull(bus);
        Assert.NotNull(bus!.CentralLPostSpec);
        Assert.Null(bus.CentralLPostSpec!.Post);

        var routed = FlowPortMatcher.TryRouteThroughSidePickups(
            catalog, bus.EffectivePlan, bus.Placement, routing, new PathFinder3DRouter(), bus);
        Assert.NotNull(routed);
        var validation = LayoutValidationPipeline.CreateDefault().Validate(routed!, pieces, catalog);
        Assert.True(validation.IsValid, string.Join(" | ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));

        var productRoutes = routed!.Routes.Values.Where(r => r.ItemId == "living alloy").ToArray();
        Assert.Contains(productRoutes, r => r.IsDirectCoupling);
        Assert.Contains(productRoutes, r => r.Cells.Count > 0);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void CentralL_TwoByTwoChain_ReachesNinetyMinesAndThirtyFiveConsumersSteadyState()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "T3L-catalogo.fopt.json");
        var session = new FactorySession();
        session.LoadProjectFromFile(path);
        var catalog = session.Catalog;
        Assert.True(catalog.RemoveRecipe("living alloy gear craft"));
        var reference = session.ActiveLayout!;
        var pieces = catalog.TransportPieces.Values.ToArray();
        var routing = RoutingOptions.FromPhysics(reference.Physics) with
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true
        };

        var report = new PlotProfitOptimizer().OptimizeForMaxProfit(catalog,
            new PlotProfitRequest(focusItemId: "living alloy"), reference.Space, reference.Ruleset,
            new PlacementOptions { Physics = reference.Physics }, routing, reference.Physics);
        Assert.True(report.OptimizationReport is { IsFullyValid: true }, report.Message);

        var layout = report.Layout!;
        var machines = layout.Placeables.Values.OfType<MachineInstance>().ToArray();
        Assert.Equal(219, machines.Length);
        Assert.Equal(35, machines.Count(m => m.Definition.Id == "dual assembler advanced"));
        Assert.Equal(90, machines.Count(m => m.Definition.Id == "resinite mine advanced"));
        Assert.Equal(90, machines.Count(m => m.Definition.Id == "titanium mine advanced"));
        Assert.Equal(2, machines.Count(m => m.Definition.Id == "furnace"));
        Assert.Equal(2, machines.Count(m => m.Definition.Id == "press"));

        var validation = LayoutValidationPipeline.CreateDefault().Validate(layout, pieces, catalog);
        Assert.True(validation.IsValid, string.Join(" | ", validation.Errors.Select(e => $"{e.Code}:{e.Message}")));
        Assert.Empty(validation.Errors);

        var sells = layout.Space.FixedAnchors.Where(a => a.Kind == FixedAnchorKind.SellZone)
            .SelectMany(a => a.GetExternalPorts()).Select(p => p.Key).ToHashSet();
        var before = TransportTimeline.Run(layout, catalog, 720, maxEvents: 3_000_000);
        var after = TransportTimeline.Run(layout, catalog, 1320, maxEvents: 5_000_000);
        Assert.False(before.Truncated);
        Assert.False(after.Truncated);
        Assert.DoesNotContain(after.Machines, m => m.WrongItemAtFront);
        Assert.True(after.Machines.Sum(m => m.WaitingUnitsOutside) <=
            before.Machines.Sum(m => m.WaitingUnitsOutside) + 10);

        double Sold(TransportTimelineResult result) => result.Deliveries
            .Where(d => d.ItemId == "living alloy" && sells.Contains(layout.Routes[d.RouteId].TargetPort.Key))
            .Sum(d => d.Units);
        double perMinute = (Sold(after) - Sold(before)) * 60.0 / (after.Seconds - before.Seconds);
        Assert.True(perMinute >= 1075.0, $"Vazão medida: {perMinute:F2}/min.");

        int activeSellRoutes = after.Deliveries
            .Where(d => d.ItemId == "living alloy" && sells.Contains(layout.Routes[d.RouteId].TargetPort.Key))
            .GroupBy(d => d.RouteId)
            .Count(g => g.Sum(d => d.Units) > before.Deliveries.Where(d => d.RouteId == g.Key).Sum(d => d.Units));
        Assert.Equal(35, activeSellRoutes);
    }
}
