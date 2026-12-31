using System.Diagnostics;
using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using FactoryOptimizer.Core.Validation;
using Xunit;
using Xunit.Abstractions;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage51T4OptimizationAndCascadedBusTests(ITestOutputHelper output)
{
    private static string ResolveT4Path()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src", "FactoryOptimizer.Godot", "t4.fopt.json");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Não foi possível localizar src/FactoryOptimizer.Godot/t4.fopt.json.");
    }

    [Fact]
    public void CanonicalCountsKey_CollapsesMirroredSlotRecipes()
    {
        var recA = new RecipeDef(
            "blend (a)", 3.75, "dual_asm",
            new Dictionary<string, double> { ["item_x"] = 1, ["item_y"] = 1 },
            new Dictionary<string, double> { ["item_z"] = 1 },
            inputPositions: [new("slot1", "item_x", 1), new("slot2", "item_y", 1)]);
        var recB = new RecipeDef(
            "blend (b)", 3.75, "dual_asm",
            new Dictionary<string, double> { ["item_y"] = 1, ["item_x"] = 1 },
            new Dictionary<string, double> { ["item_z"] = 1 },
            inputPositions: [new("slot1", "item_y", 1), new("slot2", "item_x", 1)]);

        var split1 = new Dictionary<RecipeDef, int> { [recA] = 32 };
        var split2 = new Dictionary<RecipeDef, int> { [recA] = 17, [recB] = 15 };
        var split3 = new Dictionary<RecipeDef, int> { [recB] = 32 };

        string k1 = PlotProfitOptimizer.BuildCanonicalCountsKey(split1, _ => "dual_asm");
        string k2 = PlotProfitOptimizer.BuildCanonicalCountsKey(split2, _ => "dual_asm");
        string k3 = PlotProfitOptimizer.BuildCanonicalCountsKey(split3, _ => "dual_asm");

        Assert.Equal(k1, k2);
        Assert.Equal(k2, k3);
    }

    [Fact]
    public void PlacementConflictRepairer_SkipsSystemicPairingFailures()
    {
        var emptyRouting = new RoutingResult(0, 0, [], []);
        var threeNotes = new List<string> { "n1", "n2", "n3" };
        Assert.False(PlacementConflictRepairer.ShouldAttemptRepair(emptyRouting, threeNotes, new Dictionary<string, string>()));
        Assert.True(PlacementConflictRepairer.ShouldAttemptRepair(emptyRouting, ["single"], new Dictionary<string, string>()));
    }

    [Fact]
    public void Router_WithTenContainers_RoutesRoundRobinFanoutFastWithoutIrrelevantContainers()
    {
        var box2x2x2 = TransportShape.Parse("2x2x2").ToArray();
        var westIn = new[]
        {
            new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
            new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.West)
        };
        var belt = new TransportPieceDef(
            "belt1", "Belt1", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), [new GridCoord3D(1, 0, 0)], maxRatePerSecond: 20,
            connections: new TransportConnections(
                [],
                [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East)],
                OutputDistribution.FirstCompatible,
                InputPorts:
                [
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.South)
                ],
                BeltInputs:
                [
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.West),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.South)
                ]));

        var splitter = new TransportPieceDef(
            "splitter", "Splitter", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 0), box2x2x2, maxRatePerSecond: 4, isSplitter: true,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.North),
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.South),
                    new TransportPort(new GridCoord3D(1, 1, 1), Direction3D.South)
                ],
                OutputDistribution.RoundRobinByFace, InputPorts: westIn, UseFixedLocalOutputPriority: true));

        var basic = new TransportPieceDef(
            "basic", "Basic", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 0), box2x2x2, maxRatePerSecond: 4,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East),
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East)
                ],
                OutputDistribution.RoundRobin, InputPorts: westIn, UseFixedLocalOutputPriority: true));

        var dropper = new TransportPieceDef(
            "dropper", "Dropper", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 0, 1), box2x2x2, maxRatePerSecond: 4,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down),
                    new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down),
                    new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.Down),
                    new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.Down)
                ],
                OutputDistribution.RoundRobin, InputPorts: westIn, UseFixedLocalOutputPriority: true,
                RoundRobinSequence: [0, 1, 0, 1, 2, 3]));

        var filter = new TransportPieceDef(
            "filter", "Filter", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), box2x2x2, maxRatePerSecond: 4, isFilter: true, bufferCapacity: 100, filterRetentionUnits: 1,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.East),
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.East)
                ],
                OutputDistribution.RoundRobin, InputPorts: westIn, UseFixedLocalOutputPriority: true));

        var elev = new TransportPieceDef(
            "elevator", "Elevator", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), box2x2x2, maxRatePerSecond: 4,
            connections: new TransportConnections(
                [],
                [
                    new TransportPort(new GridCoord3D(2, 1, 1), Direction3D.Up),
                    new TransportPort(new GridCoord3D(2, 1, 0), Direction3D.Up),
                    new TransportPort(new GridCoord3D(1, 1, 1), Direction3D.Up),
                    new TransportPort(new GridCoord3D(1, 1, 0), Direction3D.Up)
                ],
                OutputDistribution.RoundRobin,
                InputPorts:
                [
                    new TransportPort(new GridCoord3D(2, 0, 1), Direction3D.Down),
                    new TransportPort(new GridCoord3D(2, 0, 0), Direction3D.Down)
                ],
                UseFixedLocalOutputPriority: true,
                RoundRobinSequence: [0, 1, 0, 1, 2, 3]));

        var layout = new FactoryLayout(
            BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 8, 16))),
            new Voxel3DRuleset("3D", 8, supportsFreefall: true));
        var srcDef = new MachineDef("src", GridCoord3D.One, ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid)]);
        var dstDef = new MachineDef("dst", GridCoord3D.One, ports: [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, isBeltInput: true)]);
        var src = new MachineInstance("src#1", srcDef, new GridCoord3D(2, 0, 6));
        var dstA = new MachineInstance("dst#1", dstDef, new GridCoord3D(10, 1, 2));
        var dstB = new MachineInstance("dst#2", dstDef, new GridCoord3D(10, 1, 10));
        layout.AddPlaceable(src);
        layout.AddPlaceable(dstA);
        layout.AddPlaceable(dstB);

        var pieces = new[] { belt, splitter, basic, dropper, filter, elev };
        var rOpt = new RoutingOptions
        {
            TransportPieces = pieces,
            AllowIntermediateRoutingLayers = true,
            MaxNodeExpansionsPerNet = 12_000,
            MaxNegotiationIterations = 8
        };
        var nets = new[]
        {
            new RouteNetRequest("n1", "ore", FlowChannel.Solid, 1, src.GetExternalPorts()[0], dstA.GetExternalPorts()[0]),
            new RouteNetRequest("n2", "ore", FlowChannel.Solid, 1, src.GetExternalPorts()[0], dstB.GetExternalPorts()[0])
        };

        var sw = Stopwatch.StartNew();
        var result = new PathFinder3DRouter().RouteAll(layout, nets, rOpt);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 5000, $"Roteamento lento: {sw.ElapsedMilliseconds}ms");
        Assert.Equal(2, result.Routes.Count);
        var usedIds = result.Routes.SelectMany(r => r.Cells).Select(c => c.PieceId).Where(id => id is not null).Distinct().ToArray();
        Assert.DoesNotContain("dropper", usedIds);
        Assert.DoesNotContain("filter", usedIds);
        Assert.DoesNotContain("elevator", usedIds);
        Assert.DoesNotContain("basic", usedIds);
        Assert.Contains("splitter", usedIds);
    }

    [Fact]
    public void SplitRegion2D_Partitions60x14x60IntoFourIdentical30x14x30Sectors()
    {
        var box = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(60, 14, 60));
        var sectors = SidePickupBusPlacer.SplitRegion2D(box, 2, 2);
        Assert.Equal(4, sectors.Length);
        Assert.All(sectors, s => Assert.Equal(new GridCoord3D(30, 14, 30), s.Size));
        Assert.Equal(box.Volume, sectors.Sum(s => s.Volume));
    }

    [Fact]
    public void T4_GreaterLavaCharm_ThreeStageChain_ProducesValid2x2TiledLayout()
    {
        var session = new FactorySession();
        session.LoadProjectFromFile(ResolveT4Path());

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timer = new Timer(_ => runCtrl.Cancel(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);

        var sw = Stopwatch.StartNew();
        PlotProfitReport? report = null;
        try
        {
            report = session.ComputePlotProfitSnapshot(new PlotProfitRequest(focusItemId: "greater lava charm"));
        }
        finally
        {
            sw.Stop();
            output.WriteLine($"greater lava charm: {sw.Elapsed.TotalSeconds:0.2}s feasible={report?.IsFeasible} profit=${report?.ActualNetProfitPerMinute:N0}/min\n{runCtrl.BuildLogText(120)}");
        }

        string log = runCtrl.BuildLogText(120);
        Assert.True(report is { IsFeasible: true }, $"Falhou: {report?.Message}\n{log}");
        Assert.True(report!.OptimizationReport!.IsFullyValid, $"Layout inválido: {report.Message}\n{log}");
        Assert.True(report.ActualNetProfitPerMinute > 0, $"Lucro inválido.\n{log}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"Tempo excessivo: {sw.Elapsed.TotalSeconds:0.1}s");
    }

    [Fact]
    public void T4_ObsidianCharm_OnSingle30x14x30Plot_ProducesValidCascadedDualLayout()
    {
        var session = new FactorySession();
        session.LoadProjectFromFile(ResolveT4Path());
        var layout = session.ActiveLayout!;
        var singleRegion = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 14, 30));
        var singleSpace = new BuildSpace(
            [singleRegion],
            fixedAnchors: layout.Space.FixedAnchors.Where(a => a.IsAutoPlaced || singleRegion.Contains(a.Bounds)).ToArray());

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timer = new Timer(_ => runCtrl.Cancel(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);

        var sw = Stopwatch.StartNew();
        PlotProfitReport? report = null;
        try
        {
            var optimizer = new PlotProfitOptimizer();
            report = optimizer.OptimizeForMaxProfit(
                session.Catalog,
                new PlotProfitRequest(focusItemId: "obsidian charm"),
                singleSpace,
                layout.Ruleset,
                routingOptions: RoutingOptions.FromPhysics(layout.Physics) with { TransportPieces = session.Catalog.TransportPieces.Values.ToArray() },
                physicsConfig: layout.Physics);
        }
        finally
        {
            sw.Stop();
            output.WriteLine($"obsidian charm (30x14x30): {sw.Elapsed.TotalSeconds:0.2}s feasible={report?.IsFeasible} profit=${report?.ActualNetProfitPerMinute:N0}/min\n{runCtrl.BuildLogText(120)}");
        }

        string log = runCtrl.BuildLogText(120);
        Assert.True(report is { IsFeasible: true }, $"Falhou: {report?.Message}\n{log}");
        Assert.True(report!.OptimizationReport!.IsFullyValid, $"Layout inválido: {report.Message}\n{log}");
        Assert.Contains("strategy=cascaded_dual", log);
        Assert.True(report.ActualNetProfitPerMinute >= 11_000_000_000_000_000.0, $"Lucro abaixo do esperado: ${report.ActualNetProfitPerMinute:N0}/min\n{log}");
    }

    [Fact]
    public void T4_FreeProfit_On60x14x60_ProducesValidCascadedDualLayoutFast()
    {
        var session = new FactorySession();
        session.LoadProjectFromFile(ResolveT4Path());

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timer = new Timer(_ => runCtrl.Cancel(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);

        var sw = Stopwatch.StartNew();
        PlotProfitReport? report = null;
        try
        {
            report = session.ComputePlotProfitSnapshot(new PlotProfitRequest());
        }
        finally
        {
            sw.Stop();
            output.WriteLine($"t4 livre (60x14x60): {sw.Elapsed.TotalSeconds:0.2}s feasible={report?.IsFeasible} profit=${report?.ActualNetProfitPerMinute:N0}/min\n{runCtrl.BuildLogText(120)}");
        }

        string log = runCtrl.BuildLogText(120);
        Assert.True(report is { IsFeasible: true }, $"Falhou: {report?.Message}\n{log}");
        Assert.True(report!.OptimizationReport!.IsFullyValid, $"Layout inválido: {report.Message}\n{log}");
        Assert.Contains("strategy=cascaded_dual", log);
        Assert.True(report.ActualNetProfitPerMinute >= 45_000_000_000_000_000.0, $"Lucro abaixo do esperado: ${report.ActualNetProfitPerMinute:N0}/min\n{log}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"Tempo excessivo: {sw.Elapsed.TotalSeconds:0.1}s");
    }
}
