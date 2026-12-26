using System.Text;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Tests;

public class Stage19RealFactoryBenchmarkTests
{
    private static FactoryCatalog CreateRealCopperCatalog(out BuildSpace space, out Voxel3DRuleset rules, out PhysicsConfig physics)
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("copper ore", "copper ore", unitValue: 45));
        catalog.RegisterItem(new ItemDef("copper ingot", "copper ingot", unitValue: 85, tags: ["@furnace"]));
        catalog.RegisterItem(new ItemDef("copper wire", "copper wire", unitValue: 225, tags: ["@extruder"]));

        var minePorts = new[] { new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output) };
        catalog.RegisterMachine(new MachineDef("copper mine advanced", new GridCoord3D(5, 5, 5), ports: minePorts));

        var procPorts = new[]
        {
            new PortDef("out-1", new GridCoord3D(4, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true),
            new PortDef("out-2", new GridCoord3D(4, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true),
            new PortDef("in-1",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  acceptsMultipleItems: true),
            new PortDef("in-2",  new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input,  acceptsMultipleItems: true),
            new PortDef("in-n0", new GridCoord3D(0, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: true),
            new PortDef("in-n1", new GridCoord3D(1, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: true),
            new PortDef("in-top", new GridCoord3D(0, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true),
            new PortDef("in-down", new GridCoord3D(0, 0, 0), Direction3D.Down, PortDirection.Input, acceptsMultipleItems: true),
            new PortDef("in-bypass", new GridCoord3D(4, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: true)
        };
        var bypassPaths = new[] { new MachinePortPath("in-bypass", UseOutputPriority: true) };

        catalog.RegisterMachine(new MachineDef("furnace", new GridCoord3D(5, 2, 3), speedMultiplier: 1.0,
            ports: procPorts, inputPaths: bypassPaths, outputPriority: ["out-2", "out-1"],
            isPassThrough: true, supportsMultiRecipePassThrough: true, tags: ["@furnace"]));

        catalog.RegisterMachine(new MachineDef("extruder", new GridCoord3D(5, 2, 6), speedMultiplier: 1.0,
            ports: procPorts, inputPaths: bypassPaths, outputPriority: ["out-2", "out-1"],
            isPassThrough: true, supportsMultiRecipePassThrough: true, tags: ["@extruder"]));

        catalog.RegisterRecipe(new RecipeDef("copper advanced", 5.0, "copper mine advanced", null,
            new Dictionary<string, double> { ["copper ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper ingot craft", 0.01, "@furnace",
            new Dictionary<string, double> { ["copper ore"] = 1 },
            new Dictionary<string, double> { ["copper ingot"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("copper wire craft", 0.01, "@extruder",
            new Dictionary<string, double> { ["copper ingot"] = 1 },
            new Dictionary<string, double> { ["copper wire"] = 1 }));

        var right = new TransportPort(new GridCoord3D(3, 0, 1), Direction3D.East);
        var left  = new TransportPort(new GridCoord3D(3, 0, 0), Direction3D.East);
        catalog.RegisterTransportPiece(new TransportPieceDef("esteira 2x3", "esteira 2x3",
            FlowChannel.Solid, TransportSegmentKind.BeltOrPipe, right.Cell, TransportShape.Parse("3x1x2"),
            maxRatePerSecond: 4.0, routingCost: 1.0, objectCount: 1,
            connections: new TransportConnections([], [right, left], AllExternalInputs: true)));

        FixedAnchor MakeSellZone(string id, GridCoord3D startOrigin)
        {
            var sz = new GridCoord3D(3, 1, 3);
            var ports = FixedAnchor.CreateEdgePorts(sz, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, idPrefix: "up")
                .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.West, PortDirection.Input, idPrefix: "w"))
                .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.East, PortDirection.Input, idPrefix: "e"))
                .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.North, PortDirection.Input, idPrefix: "n"))
                .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.South, PortDirection.Input, idPrefix: "s"))
                .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.Down, PortDirection.Input, idPrefix: "d"))
                .ToList();

            return new FixedAnchor(id, id, FixedAnchorKind.SellZone, startOrigin, sz, ports,
                placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
                autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2);
        }

        space = new BuildSpace(
            allowedRegions: [new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30))],
            fixedAnchors: [MakeSellZone("sell-zone-1", new GridCoord3D(1, 0, 10)), MakeSellZone("sell-zone-2", new GridCoord3D(1, 0, 20))]);

        rules = new Voxel3DRuleset("3D Queda Livre", maxHeightY: 14, supportsFreefall: true, requireGroundOrSupport: false, gravity: 9.6);
        physics = new PhysicsConfig(
            EnableBallisticArcs: true,
            BallisticLaunchSpeed: 0.5,
            MaxBallisticDropCells: 1,
            AllowMixedItemsOnLine: true,
            AllowBackboardFreefall: true,
            AllowDirectCoupling: true,
            FactoryRules: [new FactoryRule("*", GridCoord3D.Zero, "*", false, FactoryRuleEffect.ReverseOutputPriority, FactoryRuleCondition.Always, [Direction3D.North, Direction3D.East])]);

        return catalog;
    }

    private static string BuildDetailedDiagnostics(FullOptimizationReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[RESUMO] ProdOpt={report.Production.IsMathematicallyOptimal} | AllPlaced={report.Placement?.AllPlaced} (unp={report.Placement?.UnplacedMachines.Count}) | Routed={report.Routing?.AllRouted} | Conflicts={report.Routing?.RemainingConflicts} | Valid={report.Validation?.IsValid}");

        if (report.Layout is not null)
        {
            var minesByY = report.Layout.Placeables.Values.OfType<MachineInstance>()
                .Where(m => m.Definition.Id == "copper mine advanced")
                .GroupBy(m => m.Origin.Y)
                .Select(g => $"Y={g.Key}:{g.Count()}");
            sb.AppendLine($"[MINAS] {string.Join(", ", minesByY)}");

            foreach (var m in report.Layout.Placeables.Values.OfType<MachineInstance>()
                .Where(m => m.Definition.Id != "copper mine advanced")
                .OrderBy(m => m.InstanceId))
            {
                sb.AppendLine($"  [MAQ] {m.InstanceId} ({m.Definition.Id}) @ {m.Origin} rot={m.RotationQuarterTurns * 90}deg bounds={m.Bounds.Min}..{m.Bounds.MaxExclusive}");
            }

            foreach (var a in report.Layout.Space.FixedAnchors)
                sb.AppendLine($"  [ANCHOR] {a.InstanceId} ({a.Kind}) @ {a.Origin} rot={a.RotationQuarterTurns * 90}deg bounds={a.Bounds.Min}..{a.Bounds.MaxExclusive}");
        }

        if (report.UnpairedFlowNotes.Count > 0)
            sb.AppendLine("[UNPAIRED] " + string.Join(" | ", report.UnpairedFlowNotes));

        if (report.Validation is { Errors.Count: > 0 })
        {
            sb.AppendLine("[VALIDATION_ERRORS]");
            foreach (var e in report.Validation.Errors.Take(10))
                sb.AppendLine($"  - {e.Code} @ {e.Location}: {e.Message}");
        }

        var netDiag = PathFinder3DRouter.LastNetDiagnostics;
        if (report.Routing is { FailedNetIds.Count: > 0 })
        {
            sb.AppendLine($"[FAILED_NETS ({report.Routing.FailedNetIds.Count})]");
            var routeById = report.Routing.Routes.ToDictionary(r => r.NetId, StringComparer.OrdinalIgnoreCase);
            foreach (var id in report.Routing.FailedNetIds.Take(20))
            {
                string reason = netDiag.GetValueOrDefault(id, "NO_DIAG_RECORDED");
                string endpoints = routeById.TryGetValue(id, out var rt)
                    ? $"src={rt.SourcePort.WorldCell}({rt.SourcePort.WorldFace}) -> dst={rt.TargetPort.WorldCell}({rt.TargetPort.WorldFace}) cells={rt.Cells.Count}"
                    : "(sem rota gerada)";
                sb.AppendLine($"  - {id}: {reason} | {endpoints}");
            }
        }

        foreach (var kv in netDiag.Where(kv => kv.Key.StartsWith("CONFLICT@")).Take(10))
            sb.AppendLine($"  [{kv.Key}] {kv.Value}");

        return sb.ToString();
    }

    [Fact]
    public void SixtyCopperMinesBenchmark_AllocatesThreeFurnacesAndExtruders_AndBuildsValid3DFactory()
    {
        var catalog = CreateRealCopperCatalog(out var space, out var rules, out var physics);
        var pipeline = new FactoryOptimizationPipeline();

        var report = pipeline.Optimize(
            catalog,
            new ProductionRequest(new Dictionary<string, double> { ["copper wire"] = 12.0 }),
            space,
            rules,
            physicsConfig: physics);

        Assert.True(report.Production.IsMathematicallyOptimal, report.Production.Message);
        Assert.Equal(60, report.Production.RoundedMachinesByType["copper mine advanced"]);
        Assert.Equal(3, report.Production.RoundedMachinesByType["furnace"]);
        Assert.Equal(3, report.Production.RoundedMachinesByType["extruder"]);

        if (!report.IsFullyValid)
            Assert.Fail(BuildDetailedDiagnostics(report));

        Assert.All(report.Layout!.Space.FixedAnchors, a => Assert.Equal(0, a.Origin.Y));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void PlotProfitOptimizer_HandlesExtreme500To1RecipeRatiosWithoutModuleBlowup()
    {
        var catalog = CreateRealCopperCatalog(out var space, out var rules, out var physics);
        var optimizer = new PlotProfitOptimizer();

        var profit = optimizer.OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(focusItemId: "copper wire"),
            space,
            rules,
            physicsConfig: physics);

        if (!profit.IsFeasible)
            Assert.Fail($"{profit.Message}\n[TRACE]\n" + string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace) + "\n\n" + (PlotProfitOptimizer.LastFailedRoutingSnapshot ?? ""));

        Assert.True(profit.OptimizationReport!.IsFullyValid);
        Assert.True(profit.ActualNetProfitPerMinute > 0);
    }

    [Fact]
    public void SubSecondRecipes_CountActualMachinesInsteadOfCyclesInMaxTotalMachines()
    {
        var catalog = CreateRealCopperCatalog(out _, out _, out _);
        var solver = new SimplexProductionSolver();

        var plan = solver.Solve(catalog, new ProductionRequest(
            targetRates: new Dictionary<string, double> { ["copper wire"] = 12.0 },
            maxTotalMachines: 66));

        Assert.True(plan.IsMathematicallyOptimal, plan.Message);
        Assert.Equal(66, plan.TotalRoundedMachines);
    }
    [Fact]
    [Trait("Category", "Integration")]
    public void PlotProfitOptimizer_WithRequireAdjacentInput_FillsBeyond40MinesUsingPerpendicularStrip()
    {
        var catalog = CreateRealCopperCatalog(out var space, out var rules, out var basePhysics);

        var oldMiner = catalog.Machines["copper mine advanced"];
        catalog.RegisterMachine(new MachineDef(oldMiner.Id, oldMiner.Size, ports: oldMiner.Ports, tags: ["@miner"]));

        var physics = basePhysics with
        {
            FactoryRules =
            [
                .. (basePhysics.FactoryRules ?? Array.Empty<FactoryRule>()),
                new FactoryRule("@miner", GridCoord3D.Zero, "", false,
                    FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
            ]
        };

        var optimizer = new PlotProfitOptimizer();
        var profit = optimizer.OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(focusItemId: "copper wire"),
            space,
            rules,
            physicsConfig: physics);

        if (!profit.IsFeasible)
            Assert.Fail($"{profit.Message}\n[TRACE]\n" + string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace) + "\n\n" + (PlotProfitOptimizer.LastFailedRoutingSnapshot ?? ""));

        int placedMines = profit.OptimizationReport!.Production.RoundedMachinesByType["copper mine advanced"];
        Assert.True(profit.OptimizationReport.IsFullyValid);
        Assert.True(placedMines >= 56,
            $"Esperava >= 56 minas aproveitando a faixa X=24..29 e busca fracionaria, mas alocou apenas {placedMines}.\n" +
            string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace) + "\n\n" + (PlotProfitOptimizer.LastFailedRoutingSnapshot ?? ""));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public void PlotProfitOptimizer_WithRequireAdjacentInput_Reaches60MinesUsingVerticalColumnStaggering()
    {
        var catalog = CreateRealCopperCatalog(out var space, out var rules, out var basePhysics);

        var oldMiner = catalog.Machines["copper mine advanced"];
        catalog.RegisterMachine(new MachineDef(oldMiner.Id, oldMiner.Size, ports: oldMiner.Ports, tags: ["@miner"]));

        var physics = basePhysics with
        {
            FactoryRules =
            [
                .. (basePhysics.FactoryRules ?? Array.Empty<FactoryRule>()),
                new FactoryRule("@miner", GridCoord3D.Zero, "", false,
                    FactoryRuleEffect.RequireAdjacentInput, FactoryRuleCondition.Always)
            ]
        };

        var optimizer = new PlotProfitOptimizer();
        var profit = optimizer.OptimizeForMaxProfit(
            catalog,
            new PlotProfitRequest(focusItemId: "copper wire"),
            space,
            rules,
            physicsConfig: physics);

        if (!profit.IsFeasible)
            Assert.Fail($"{profit.Message}\n[TRACE]\n" + string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace) + "\n\n" + (PlotProfitOptimizer.LastFailedRoutingSnapshot ?? ""));

        int placedMines = profit.OptimizationReport!.Production.RoundedMachinesByType["copper mine advanced"];
        Assert.True(profit.OptimizationReport.IsFullyValid);
        Assert.True(placedMines >= 60,
            $"Esperava >= 60 minas usando escalonamento vertical em Y, mas alocou apenas {placedMines}.\n" +
            string.Join("\n", PlotProfitOptimizer.LastDiagnosticTrace) + "\n\n" + (PlotProfitOptimizer.LastFailedRoutingSnapshot ?? ""));
    }
}