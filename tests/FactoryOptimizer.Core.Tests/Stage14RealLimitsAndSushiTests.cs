using FactoryOptimizer.Core.Application;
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

public class Stage14RealLimitsAndSushiTests
{
    [Fact]
    public void SushiBeltAndMultiItemPort_MergesDifferentItemsWithinCapAndValidatesCleanly()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 1, 7)));
        var physics = new PhysicsConfig(MaxBeltRatePerSecond: 20.0, AllowMixedItemsOnLine: true);
        var layout = new FactoryLayout(space, new Grid2DRuleset("Sushi Belt Test"), physics);

        var srcDef = new MachineDef("Prod", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0)
        });
        var sellDef = new MachineDef("Sell", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true)
        });

        var pA = new MachineInstance("pA", srcDef, new GridCoord3D(1, 0, 2));
        var pB = new MachineInstance("pB", srcDef, new GridCoord3D(1, 0, 4));
        var sell = new MachineInstance("sell", sellDef, new GridCoord3D(10, 0, 3));
        layout.AddPlaceable(pA);
        layout.AddPlaceable(pB);
        layout.AddPlaceable(sell);

        // Itens DIFERENTES (8/s + 9/s = 17/s <= 20/s) indo para a MESMA porta multi-item!
        var nets = new[]
        {
            new RouteNetRequest("sushi-a", "copper bar", FlowChannel.Solid, 8.0, pA.GetExternalPorts()[0], sell.GetExternalPorts()[0]),
            new RouteNetRequest("sushi-b", "gold bar",   FlowChannel.Solid, 9.0, pB.GetExternalPorts()[0], sell.GetExternalPorts()[0])
        };

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, nets, new RoutingOptions
        {
            AllowMixedItemsOnLine = true,
            MaxChannelRatePerCell = 20.0,
            TransportPieces = new[]
            {
                TestTransportPieces.Belt(20),
                TransportPieceDef.CreateJunctionPiece("test-merger", "Combinador de teste", FlowChannel.Solid, isSplitter: false, maxRatePerSecond: 20)
            }
        });

        Assert.True(result.CongestionResolved);
        Assert.Equal(2, result.Routes.Count);
        Assert.True(result.JunctionCells.Count >= 1); // Fundiu os dois itens diferentes em uma Sushi Belt!

        foreach (var r in result.Routes) layout.SetRoute(r);
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void LongConveyorPieces_SignificantlyReduceObjectCountUnderObjectCap()
    {
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 1, 5)));
        var physics = new PhysicsConfig(MaxBeltRatePerSecond: 20.0, MaxTotalObjects: 8);
        var layout = new FactoryLayout(space, new Grid2DRuleset("Long Belt Object Cap"), physics);

        var outDef = new MachineDef("Out", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0)
        });
        var inDef = new MachineDef("In", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0)
        });

        // 12 células livres entre (1,0,2) e (14,0,2): com esteiras 1x1 seriam 14 objetos (estoura Object Cap = 8),
        // mas com long_conveyor_4 (1 objeto cada) fica abaixo do limite!
        var s = new MachineInstance("s", outDef, new GridCoord3D(1, 0, 2));
        var t = new MachineInstance("t", inDef,  new GridCoord3D(14, 0, 2));
        layout.AddPlaceable(s);
        layout.AddPlaceable(t);

        var pieces = TransportPieceFixtures.CreateFactorySimulatorDefaults(20.0, includeLongBelts: true);
        var net = new RouteNetRequest("long-run", "ore", FlowChannel.Solid, 15.0, s.GetExternalPorts()[0], t.GetExternalPorts()[0]);

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions
        {
            TransportPieces = pieces,
            MaxChannelRatePerCell = 20.0,
            ObjectCapPenaltyWeight = 0.30
        });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        Assert.Contains(result.Routes[0].Cells, c => c.PieceId == "long_conveyor_4");

        layout.SetRoute(result.Routes[0]);
        int totalObjs = layout.ComputeTotalPlacedObjects();
        Assert.True(totalObjs <= 8, $"Esperado <= 8 objetos com esteira 1x4, mas usou {totalObjs}.");
        Assert.True(LayoutValidationPipeline.CreateDefault().Validate(layout).IsValid);
    }

    [Fact]
    public void MachineMaxCountPerPlot_CapsProfitOptimizerAndFlagsExcessInValidator()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage14RealLimitsPreset();
        session.LoadPreset(preset);

        // Gold Drill tem MaxCountPerPlot = 2 -> mesmo com orçamento gigante ($50.000), não pode passar de 2 Gold Drills!
        var profitReport = session.ComputePlotProfitSnapshot(new PlotProfitRequest(
            cashBudget: 50_000.0,
            focusItemId: "gold bar"));

        Assert.True(profitReport.IsFeasible, profitReport.Message);
        Assert.True(profitReport.OptimizationReport!.IsFullyValid);
        int goldDrills = profitReport.Layout!.Placeables.Values
            .OfType<MachineInstance>()
            .Count(m => m.Definition.Id == "gold drill");
        Assert.True(goldDrills <= 2, $"MaxCountPerPlot=2 violado: posicionou {goldDrills} Gold Drills.");

        // Validador também acusa erro se alguém colocar manualmente uma 3ª máquina acima do limite
        var manualLayout = new FactoryLayout(preset.EffectiveBuildSpace, preset.DefaultRuleset, preset.DefaultPhysics);
        var gd = preset.Catalog.Machines["gold drill"];
        manualLayout.AddPlaceable(new MachineInstance("gd1", gd, new GridCoord3D(0, 0, 0)));
        manualLayout.AddPlaceable(new MachineInstance("gd2", gd, new GridCoord3D(3, 0, 0)));
        manualLayout.AddPlaceable(new MachineInstance("gd3", gd, new GridCoord3D(6, 0, 0)));

        var val = LayoutValidationPipeline.CreateDefault().Validate(manualLayout);
        Assert.False(val.IsValid);
        Assert.Contains(val.Errors, e => e.Code == "MACHINE_PLOT_LIMIT_EXCEEDED");
    }

    [Fact]
    public void SharedMultiRecipePassThrough_ReusesSinglePhysicalMachineForTwoRecipes()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage14RealLimitsPreset();
        session.LoadPreset(preset);

        // 8/s Copper Bar (0.5 Shared Smelter) + 6/s Gold Bar (0.375 Shared Smelter) = 0.875 <= 1.0 -> 1 única fornalha física!
        var targets = new Dictionary<string, double>
        {
            ["copper bar"] = 8.0,
            ["gold bar"] = 6.0
        };

        var report = session.ComputeOptimizationSnapshot(targets, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid, FactoryOptimizer.Core.Application.FactorySnapshotExporter.Export(report.Layout, report));
        var smelters = report.Layout!.Placeables.Values
            .OfType<MachineInstance>()
            .Where(m => m.Definition.Id == "shared smelter")
            .ToList();

        Assert.Single(smelters); // Compartilhou 1 única máquina física para Cobre e Ouro!
        Assert.Equal(2, smelters[0].AssignedRecipeIds.Count);
    }

    [Fact]
    public void BackboardVerticalDropAndPersistenceV4_WorkAndRoundTripCleanly()
    {
        // Queda vertical reta (dx = 0) com Backboard de Y=3 direto para o receptor em Y=0 abaixo
        var space = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(6, 5, 5)));
        var rules = new Voxel3DRuleset("Backboard Test", maxHeightY: 5, supportsFreefall: true, gravity: 9.81);
        var physics = new PhysicsConfig(AllowBackboardFreefall: true, AllowMixedItemsOnLine: true, MaxTotalObjects: 30, MaxDroppedItems: 80);
        var layout = new FactoryLayout(space, rules, physics);

        var topDef = new MachineDef("Top", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0)
        });
        var botDef = new MachineDef("Bot", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true)
        });

        // Saída do topo cai em (2,3,2); entrada do fundo está logo abaixo em (2,0,2) -> dx = 0!
        var top = new MachineInstance("top-1", topDef, new GridCoord3D(1, 3, 2));
        var bot = new MachineInstance("bot-1", botDef, new GridCoord3D(3, 0, 2));
        layout.AddPlaceable(top);
        layout.AddPlaceable(bot);

        var net = new RouteNetRequest("drop-vert", "ore", FlowChannel.Solid, 10.0, top.GetExternalPorts()[0], bot.GetExternalPorts()[0]);
        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, new[] { net }, new RoutingOptions
        {
            AllowBackboardFreefall = true,
            EnableBallisticArcs = true,
            TransportPieces = new[] { TestTransportPieces.Belt(20), TestTransportPieces.Drop(3) }
        });

        Assert.True(result.CongestionResolved);
        Assert.Single(result.Routes);
        Assert.Contains(result.Routes[0].Cells, c => c.PieceId == "backboard_drop");
        layout.SetRoute(result.Routes[0]);

        // Valida round-trip completo no JsonProjectRepository v4
        var session = new FactorySession();
        session.LoadPreset(PresetFixtures.CreateStage14RealLimitsPreset());
        session.UpsertTransportPiece(TestTransportPieces.Belt(20));
        session.UpsertTransportPiece(TestTransportPieces.Drop(3));
        var repo = new JsonProjectRepository();
        string json = repo.Serialize(new ProjectDocument("Stage14 Save", session.Catalog, session.Ruleset, session.BuildSpace, layout, physics));
        var loaded = repo.Deserialize(json);

        Assert.True(loaded.Physics.AllowMixedItemsOnLine);
        Assert.True(loaded.Physics.AllowBackboardFreefall);
        Assert.Equal(30, loaded.Physics.MaxTotalObjects);
        Assert.Equal(80, loaded.Physics.MaxDroppedItems);
        Assert.Equal(2, loaded.Catalog.Machines["gold drill"].MaxCountPerPlot);
        Assert.True(loaded.Catalog.Machines["shared smelter"].SupportsMultiRecipePassThrough);
        Assert.True(loaded.Catalog.Machines["shared smelter"].Ports[0].AcceptsMultipleItems);
        Assert.Equal(1, loaded.Catalog.TransportPieces["long_conveyor_4"].ObjectCount);
    }
}
