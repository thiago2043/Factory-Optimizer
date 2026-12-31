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

public sealed class Stage52UnifiedCascadedDualTests(ITestOutputHelper output)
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
    public void T4_ObsidianCharm_60x14x60_UsesUnifiedCascadedDualBusWithHighProfit()
    {
        var session = new FactorySession();
        session.LoadProjectFromFile(ResolveT4Path());

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timer = new Timer(_ => runCtrl.Cancel(), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);

        var sw = Stopwatch.StartNew();
        PlotProfitReport? report = null;
        try
        {
            report = session.ComputePlotProfitSnapshot(new PlotProfitRequest());
        }
        finally
        {
            sw.Stop();
            var layout = report?.OptimizationReport?.Layout;
            string countsSummary = layout is null
                ? "(sem layout)"
                : string.Join(", ", layout.Placeables.Values
                    .OfType<MachineInstance>()
                    .GroupBy(m => m.Definition.Id)
                    .OrderBy(g => g.Key)
                    .Select(g => $"{g.Key}:{g.Count()}"));
            string transportSummary = layout is null
                ? "(sem transporte)"
                : string.Join(", ", layout.Routes.Values
                    .SelectMany(r => r.Cells)
                    .Where(c => c.PieceId is not null && c.PieceOrigin is not null)
                    .DistinctBy(c => (c.PieceId, c.PieceOrigin))
                    .GroupBy(c => c.PieceId!)
                    .OrderBy(g => g.Key)
                    .Select(g => $"{g.Key}:{g.Count()}"));
            output.WriteLine($"obsidian charm 60x14x60: {sw.Elapsed.TotalSeconds:0.00}s feasible={report?.IsFeasible} valid={report?.OptimizationReport?.IsFullyValid} profit=${report?.ActualNetProfitPerMinute:N0}/min");
            output.WriteLine($"machines: {countsSummary}");
            output.WriteLine($"anchors={layout?.Space.FixedAnchors.Count} routes={layout?.Routes.Count} transport: {transportSummary}");
            output.WriteLine(runCtrl.BuildLogText(120));
        }

        string log = runCtrl.BuildLogText(120);
        Assert.True(report is { IsFeasible: true }, $"Falhou: {report?.Message}\n{log}");
        Assert.True(report!.OptimizationReport!.IsFullyValid, $"Layout inválido: {report.Message}\n{log}");
        Assert.Contains("strategy=cascaded_dual_unified_aligned", log);

        var placed = report.OptimizationReport.Layout!.Placeables.Values.OfType<MachineInstance>().ToArray();
        int dualCount = placed.Count(m => m.Definition.Id == "t4 dual assembler advanced");
        int furnaceCount = placed.Count(m => m.Definition.Id == "t4 furnace");
        int pressCount = placed.Count(m => m.Definition.Id == "t4 press");
        int laserCount = placed.Count(m => m.Definition.Id == "t4 laser cutter");
        int mineCount = placed.Count(m => m.Definition.Id.EndsWith("mine advanced", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(54, dualCount);
        Assert.Equal(1, furnaceCount);
        Assert.Equal(1, pressCount);
        Assert.Equal(2, laserCount);
        Assert.True(mineCount >= 210, $"Esperado >= 210 minas, obtido {mineCount}.");
        Assert.True(report.ActualNetProfitPerMinute >= 63_000_000_000_000_000.0,
            $"Lucro abaixo do esperado ($63Q/min): ${report.ActualNetProfitPerMinute:N0}/min\n{log}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"Tempo excessivo: {sw.Elapsed.TotalSeconds:0.2}s");
    }

    [Fact]
    public void T4_ObsidianCharm_30x14x30_StillUsesTiledCascadedDual()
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
        using var timer = new Timer(_ => runCtrl.Cancel(), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);

        var optimizer = new PlotProfitOptimizer();
        var report = optimizer.OptimizeForMaxProfit(
            session.Catalog,
            new PlotProfitRequest(focusItemId: "obsidian charm"),
            singleSpace,
            layout.Ruleset,
            routingOptions: RoutingOptions.FromPhysics(layout.Physics) with { TransportPieces = session.Catalog.TransportPieces.Values.ToArray() },
            physicsConfig: layout.Physics);

        string log = runCtrl.BuildLogText(120);
        output.WriteLine(log);
        Assert.True(report is { IsFeasible: true }, $"Falhou: {report?.Message}\n{log}");
        Assert.True(report!.OptimizationReport!.IsFullyValid, $"Layout inválido: {report.Message}\n{log}");
        Assert.DoesNotContain("strategy=cascaded_dual_unified", log);
        Assert.Contains("strategy=cascaded_dual", log);
    }

    [Fact]
    public void SyntheticCatalog_UnifiedCascadedDual_ZeroHardcode() =>
        RunSyntheticUnifiedTest(includeWestEastSellPorts: true, expectedStrategy: "cascaded_dual_unified_aligned", expectedTwinCount: 54);

    [Fact]
    public void SyntheticCatalog_UnifiedCascadedDualHorizontalFallback_ZeroHardcode() =>
        RunSyntheticUnifiedTest(includeWestEastSellPorts: false, expectedStrategy: "cascaded_dual_unified", expectedTwinCount: 52);

    private void RunSyntheticUnifiedTest(bool includeWestEastSellPorts, string expectedStrategy, int expectedTwinCount)
    {
        var catalog = new FactoryCatalog();
        foreach (var id in new[] { "alpha_ore", "beta_ore", "gamma_ore", "alpha_gem", "beta_gem", "gamma_ingot", "gamma_plate", "core_duo" })
            catalog.RegisterItem(new ItemDef(id, channel: FlowChannel.Solid, unitValue: 0));
        catalog.RegisterItem(new ItemDef("final_relic", channel: FlowChannel.Solid, unitValue: 1_000_000));

        PortDef[] MakeProcPorts(int lenX, int minZ, int maxZ)
        {
            var list = new List<PortDef>();
            int pid = 0;
            for (int z = minZ; z <= maxZ; z++)
            {
                list.Add(new PortDef($"in-w-{++pid}", new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
                list.Add(new PortDef($"in-e-{++pid}", new GridCoord3D(lenX - 1, 0, z), Direction3D.East, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
                list.Add(new PortDef($"out-e-{++pid}", new GridCoord3D(lenX - 1, 0, z), Direction3D.East, PortDirection.Output, FlowChannel.Solid, maxDropSightHeight: 9));
                for (int x = 0; x < lenX; x++)
                    list.Add(new PortDef($"in-u-{++pid}", new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
            }
            return list.ToArray();
        }

        var drillPort = new[] { new PortDef("out-1", new GridCoord3D(4, 0, 2), Direction3D.East, PortDirection.Output, FlowChannel.Solid, maxDropSightHeight: 1) };
        catalog.RegisterMachine(new MachineDef("alpha_drill", new GridCoord3D(5, 5, 5), ports: drillPort, tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("beta_drill", new GridCoord3D(5, 5, 5), ports: drillPort, tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("gamma_drill", new GridCoord3D(5, 5, 5), ports: drillPort, tags: ["@miner"]));
        catalog.RegisterMachine(new MachineDef("gem_bench", new GridCoord3D(7, 2, 6), ports: MakeProcPorts(7, 2, 3), speedMultiplier: 2));
        catalog.RegisterMachine(new MachineDef("smelt_bay", new GridCoord3D(5, 2, 3), ports: MakeProcPorts(5, 0, 1), speedMultiplier: 2));
        catalog.RegisterMachine(new MachineDef("stamp_bay", new GridCoord3D(5, 3, 4), ports: MakeProcPorts(5, 1, 2), speedMultiplier: 2));

        var twinPorts = new List<PortDef>
        {
            new("out-1", new GridCoord3D(5, 0, 2), Direction3D.East, PortDirection.Output, FlowChannel.Solid),
            new("out-2", new GridCoord3D(5, 0, 3), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        };
        var twinPaths = new List<MachinePortPath>();
        int tpId = 0;
        foreach (int z in new[] { 0, 1 })
        {
            string w = $"in-w2-{++tpId}";
            twinPorts.Add(new PortDef(w, new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
            twinPaths.Add(new MachinePortPath(w, BufferId: "bufB"));
            string s = $"in-n2-{++tpId}";
            twinPorts.Add(new PortDef(s, new GridCoord3D(z, 0, 0), Direction3D.North, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
            twinPaths.Add(new MachinePortPath(s, BufferId: "bufB"));
            if (includeWestEastSellPorts)
            {
                foreach (int x in new[] { 0, 1 })
                {
                    string u = $"in-u2-{++tpId}";
                    twinPorts.Add(new PortDef(u, new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
                    twinPaths.Add(new MachinePortPath(u, BufferId: "bufB"));
                }
            }
        }
        foreach (int z in new[] { 4, 5 })
        {
            string w = $"in-w1-{++tpId}";
            twinPorts.Add(new PortDef(w, new GridCoord3D(0, 0, z), Direction3D.West, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
            twinPaths.Add(new MachinePortPath(w, BufferId: "bufA"));
            string s = $"in-s1-{++tpId}";
            twinPorts.Add(new PortDef(s, new GridCoord3D(z - 4, 0, 5), Direction3D.South, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
            twinPaths.Add(new MachinePortPath(s, BufferId: "bufA"));
            if (includeWestEastSellPorts)
            {
                foreach (int x in new[] { 0, 1 })
                {
                    string u = $"in-u1-{++tpId}";
                    twinPorts.Add(new PortDef(u, new GridCoord3D(x, 0, z), Direction3D.Up, PortDirection.Input, FlowChannel.Solid, isBeltInput: true));
                    twinPaths.Add(new MachinePortPath(u, BufferId: "bufA"));
                }
            }
        }
        catalog.RegisterMachine(new MachineDef("twin_fab", new GridCoord3D(6, 4, 6), ports: twinPorts,
            buffers: [new MachineBuffer("bufA", 1), new MachineBuffer("bufB", 1)],
            inputPaths: twinPaths, speedMultiplier: 2));

        // Receitas sintéticas (nomes 100% distintos de qualquer projeto real).
        catalog.RegisterRecipe(new RecipeDef("mine_alpha", 5, "alpha_drill", new Dictionary<string, double>(), new Dictionary<string, double> { ["alpha_ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("mine_beta", 5, "beta_drill", new Dictionary<string, double>(), new Dictionary<string, double> { ["beta_ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("mine_gamma", 5, "gamma_drill", new Dictionary<string, double>(), new Dictionary<string, double> { ["gamma_ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("cut_alpha", 0.01, "gem_bench", new Dictionary<string, double> { ["alpha_ore"] = 1 }, new Dictionary<string, double> { ["alpha_gem"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("cut_beta", 0.01, "gem_bench", new Dictionary<string, double> { ["beta_ore"] = 1 }, new Dictionary<string, double> { ["beta_gem"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("smelt_gamma", 0.01, "smelt_bay", new Dictionary<string, double> { ["gamma_ore"] = 1 }, new Dictionary<string, double> { ["gamma_ingot"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("stamp_gamma", 0.01, "stamp_bay", new Dictionary<string, double> { ["gamma_ingot"] = 1 }, new Dictionary<string, double> { ["gamma_plate"] = 1 }, preserveStacks: true));
        catalog.RegisterRecipe(new RecipeDef("duo_a", 3.75, "twin_fab",
            new Dictionary<string, double> { ["alpha_gem"] = 1, ["beta_gem"] = 1 },
            new Dictionary<string, double> { ["core_duo"] = 1 },
            inputPositions: [new("bufA", "alpha_gem", 1), new("bufB", "beta_gem", 1)]));
        catalog.RegisterRecipe(new RecipeDef("duo_b", 3.75, "twin_fab",
            new Dictionary<string, double> { ["beta_gem"] = 1, ["alpha_gem"] = 1 },
            new Dictionary<string, double> { ["core_duo"] = 1 },
            inputPositions: [new("bufA", "beta_gem", 1), new("bufB", "alpha_gem", 1)]));
        catalog.RegisterRecipe(new RecipeDef("relic_a", 3.75, "twin_fab",
            new Dictionary<string, double> { ["core_duo"] = 1, ["gamma_plate"] = 1 },
            new Dictionary<string, double> { ["final_relic"] = 1 },
            inputPositions: [new("bufA", "core_duo", 1), new("bufB", "gamma_plate", 1)]));
        catalog.RegisterRecipe(new RecipeDef("relic_b", 3.75, "twin_fab",
            new Dictionary<string, double> { ["gamma_plate"] = 1, ["core_duo"] = 1 },
            new Dictionary<string, double> { ["final_relic"] = 1 },
            inputPositions: [new("bufA", "gamma_plate", 1), new("bufB", "core_duo", 1)]));

        static TransportPort[] FlatInputs(int lenX)
        {
            var list = new List<TransportPort>();
            for (int x = 1; x <= lenX; x++)
                foreach (int z in new[] { 0, 1 })
                {
                    if (x == 1) list.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.West));
                    if (x == lenX) list.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.East));
                    if (z == 0) list.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.North));
                    if (z == 1) list.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.South));
                    list.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.Up));
                    list.Add(new TransportPort(new GridCoord3D(x, 0, z), Direction3D.Down));
                }
            return list.ToArray();
        }

        var flat1Cells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var flat3Cells = new[]
        {
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1),
            new GridCoord3D(2, 0, 0), new GridCoord3D(2, 0, 1),
            new GridCoord3D(3, 0, 0), new GridCoord3D(3, 0, 1)
        };
        var rampUpCells = new[]
        {
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1),
            new GridCoord3D(2, 1, 0), new GridCoord3D(2, 1, 1),
            new GridCoord3D(3, 2, 0), new GridCoord3D(3, 2, 1)
        };
        var rampDownCells = new[]
        {
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1),
            new GridCoord3D(2, 1, 0), new GridCoord3D(2, 1, 1),
            new GridCoord3D(3, 2, 0), new GridCoord3D(3, 2, 1)
        };
        var box2x2x2 = new[]
        {
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1), new GridCoord3D(2, 0, 0), new GridCoord3D(2, 0, 1),
            new GridCoord3D(1, 1, 0), new GridCoord3D(1, 1, 1), new GridCoord3D(2, 1, 0), new GridCoord3D(2, 1, 1)
        };

        var flat1 = new TransportPieceDef("flat_1", "Flat1", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), flat1Cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(new GridCoord3D(1, 0, 0), Direction3D.East), new(new GridCoord3D(1, 0, 1), Direction3D.East)],
                OutputDistribution.FirstCompatible, InputPorts: FlatInputs(1), BeltInputs: FlatInputs(1)));
        var flat3 = new TransportPieceDef("flat_3", "Flat3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(3, 0, 0), flat3Cells, maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(new GridCoord3D(3, 0, 0), Direction3D.East), new(new GridCoord3D(3, 0, 1), Direction3D.East)],
                OutputDistribution.FirstCompatible, InputPorts: FlatInputs(3), BeltInputs: FlatInputs(3)));
        var rampInputs = new TransportPort[]
        {
            new(new GridCoord3D(1, 0, 0), Direction3D.West), new(new GridCoord3D(1, 0, 1), Direction3D.West),
            new(new GridCoord3D(1, 0, 0), Direction3D.North), new(new GridCoord3D(1, 0, 1), Direction3D.South),
            new(new GridCoord3D(1, 0, 0), Direction3D.Up), new(new GridCoord3D(1, 0, 1), Direction3D.Up),
            new(new GridCoord3D(3, 2, 0), Direction3D.East), new(new GridCoord3D(3, 2, 1), Direction3D.East),
            new(new GridCoord3D(3, 2, 0), Direction3D.Up), new(new GridCoord3D(3, 2, 1), Direction3D.Up)
        };
        var riseExitOff = includeWestEastSellPorts ? new GridCoord3D(0, 1, 0) : (GridCoord3D?)null;
        var rise3 = new TransportPieceDef("rise_3", "Rise3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(3, 2, 0), rampUpCells, maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(new GridCoord3D(3, 2, 0), Direction3D.East, ExitOffset: riseExitOff), new(new GridCoord3D(3, 2, 1), Direction3D.East, ExitOffset: riseExitOff)],
                OutputDistribution.FirstCompatible, InputPorts: rampInputs, BeltInputs: rampInputs));
        var drop3 = new TransportPieceDef("drop_3", "Drop3", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), rampDownCells, maxRatePerSecond: 4,
            connections: new TransportConnections([], [new(new GridCoord3D(1, 0, 0), Direction3D.West), new(new GridCoord3D(1, 0, 1), Direction3D.West)],
                OutputDistribution.FirstCompatible, InputPorts: rampInputs, BeltInputs: rampInputs));
        var bundle2 = new TransportPieceDef("bundle_2", "Bundle2", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), box2x2x2, maxRatePerSecond: 1.33, stackSize: 5, bufferCapacity: 100, tags: ["@container"],
            connections: new TransportConnections([], [new(new GridCoord3D(2, 1, 1), Direction3D.East), new(new GridCoord3D(2, 1, 0), Direction3D.East)],
                OutputDistribution.RoundRobin, InputPorts: [new(new GridCoord3D(1, 0, 0), Direction3D.West), new(new GridCoord3D(1, 0, 1), Direction3D.West)],
                UseFixedLocalOutputPriority: true));
        var sip2 = new TransportPieceDef("sip_2", "Sip2", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(2, 1, 1), box2x2x2, maxRatePerSecond: 1.33, bufferCapacity: 1, takeUnitsPerVolume: 1, tags: ["@container"],
            connections: new TransportConnections([], [new(new GridCoord3D(2, 1, 1), Direction3D.East), new(new GridCoord3D(2, 1, 0), Direction3D.East)],
                OutputDistribution.RoundRobin, InputPorts: [new(new GridCoord3D(1, 0, 0), Direction3D.West), new(new GridCoord3D(1, 0, 1), Direction3D.West)],
                UseFixedLocalOutputPriority: true));

        var triFork = includeWestEastSellPorts
            ? new TransportPieceDef("tri_fork", "TriFork", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
                new GridCoord3D(2, 1, 1), box2x2x2, maxRatePerSecond: 1.33, bufferCapacity: 100, tags: ["@container"],
                connections: new TransportConnections([],
                    [
                        new(new GridCoord3D(2, 1, 0), Direction3D.North, MaxDropSightHeight: 1, MaxHorizontalSight: 2),
                        new(new GridCoord3D(1, 1, 0), Direction3D.North, MaxDropSightHeight: 1, MaxHorizontalSight: 2),
                        new(new GridCoord3D(2, 1, 1), Direction3D.South, MaxDropSightHeight: 1, MaxHorizontalSight: 2),
                        new(new GridCoord3D(1, 1, 1), Direction3D.South, MaxDropSightHeight: 1, MaxHorizontalSight: 2),
                        new(new GridCoord3D(2, 1, 1), Direction3D.East, MaxDropSightHeight: 1, MaxHorizontalSight: 2),
                        new(new GridCoord3D(2, 1, 0), Direction3D.East, MaxDropSightHeight: 1, MaxHorizontalSight: 2)
                    ],
                    OutputDistribution.RoundRobinByFace,
                    InputPorts: [new(new GridCoord3D(1, 0, 0), Direction3D.West, MaxHorizontalSight: 2), new(new GridCoord3D(1, 0, 1), Direction3D.West, MaxHorizontalSight: 2)],
                    UseFixedLocalOutputPriority: true))
            : null;

        var pieceList = new List<TransportPieceDef> { flat1, flat3, rise3, drop3, bundle2, sip2 };
        if (triFork is not null) pieceList.Add(triFork);
        foreach (var p in pieceList)
            catalog.RegisterTransportPiece(p);

        var sellPorts = new List<PortDef>();
        for (int i = 0; i < 3; i++)
        {
            sellPorts.Add(new PortDef($"sn-{i}", new GridCoord3D(i, 0, 0), Direction3D.North, PortDirection.Input, FlowChannel.Solid));
            sellPorts.Add(new PortDef($"ss-{i}", new GridCoord3D(i, 0, 2), Direction3D.South, PortDirection.Input, FlowChannel.Solid));
            if (includeWestEastSellPorts)
            {
                sellPorts.Add(new PortDef($"sw-{i}", new GridCoord3D(0, 0, i), Direction3D.West, PortDirection.Input, FlowChannel.Solid));
                sellPorts.Add(new PortDef($"se-{i}", new GridCoord3D(2, 0, i), Direction3D.East, PortDirection.Input, FlowChannel.Solid));
            }
        }
        var sellAnchor = new FixedAnchor("sell_pad", "SellPad", FixedAnchorKind.SellZone,
            GridCoord3D.Zero, new GridCoord3D(3, 1, 3), ports: sellPorts,
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, useManualPorts: true);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(60, 14, 60))], fixedAnchors: [sellAnchor]);
        var ruleset = new Voxel3DRuleset("3D", 14, supportsFreefall: true);
        var physics = new PhysicsConfig(FactoryRules:
        [
            new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferLeftOutput, FactoryRuleCondition.Always, [Direction3D.North, Direction3D.West]),
            new FactoryRule("*", GridCoord3D.Zero, "", false, FactoryRuleEffect.PreferRightOutput, FactoryRuleCondition.Always, [Direction3D.East, Direction3D.South]),
            new FactoryRule("@container", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireBeltInput, FactoryRuleCondition.Always),
            new FactoryRule("@container", GridCoord3D.Zero, "", false, FactoryRuleEffect.RequireStraightSidePickup, FactoryRuleCondition.Always),
            new FactoryRule("@container", GridCoord3D.Zero, "", false, FactoryRuleEffect.IgnoreGlobalOutputPriority, FactoryRuleCondition.Always),
            new FactoryRule("@miner", GridCoord3D.Zero, "", false, FactoryRuleEffect.SetDropSightHeight, FactoryRuleCondition.Always, DropSightHeight: 1)
        ]);

        var pieces = pieceList.ToArray();
        var rOpt = RoutingOptions.FromPhysics(physics) with { TransportPieces = pieces, AllowIntermediateRoutingLayers = true };
        var pOpt = new PlacementOptions { Physics = physics };

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timer = new Timer(_ => runCtrl.Cancel(), null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);

        var optimizer = new PlotProfitOptimizer();
        PlotProfitReport? report = null;
        try
        {
            report = optimizer.OptimizeForMaxProfit(
                catalog,
                new PlotProfitRequest(focusItemId: "final_relic"),
                space,
                ruleset,
                placementOptions: pOpt,
                routingOptions: rOpt,
                physicsConfig: physics);
        }
        finally
        {
            output.WriteLine($"synthetic ({expectedStrategy}): feasible={report?.IsFeasible} valid={report?.OptimizationReport?.IsFullyValid} profit=${report?.ActualNetProfitPerMinute:N0}/min\n{runCtrl.BuildLogText(500)}");
        }

        string log = runCtrl.BuildLogText(500);
        Assert.True(report is { IsFeasible: true }, $"Falhou: {report?.Message}\n{log}");
        Assert.True(report!.OptimizationReport!.IsFullyValid, $"Inválido: {report.Message}\n{log}");
        Assert.Contains($"strategy={expectedStrategy}", log);
        Assert.Equal(expectedTwinCount, report.OptimizationReport.Layout!.Placeables.Values.OfType<MachineInstance>().Count(m => m.Definition.Id == "twin_fab"));
    }
}
