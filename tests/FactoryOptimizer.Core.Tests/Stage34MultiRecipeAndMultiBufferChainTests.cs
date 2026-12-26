using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage34MultiRecipeAndMultiBufferChainTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public void SharedFurnaceAndDualBufferAssembler_KeepBothBuffersReachableOnGround_AndNoMissingIntermediates()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("oreA", "Ore A", unitValue: 10));
        catalog.RegisterItem(new ItemDef("oreB", "Ore B", unitValue: 10));
        catalog.RegisterItem(new ItemDef("ingA", "Ingot A", unitValue: 20));
        catalog.RegisterItem(new ItemDef("ingB", "Ingot B", unitValue: 20));
        catalog.RegisterItem(new ItemDef("plateA", "Plate A", unitValue: 40));
        catalog.RegisterItem(new ItemDef("plateB", "Plate B", unitValue: 40));
        catalog.RegisterItem(new ItemDef("alloy", "Living Alloy", unitValue: 500));

        var beltCells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var belt = new TransportPieceDef("belt2x1", "Belt 2x1", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), beltCells, maxRatePerSecond: 4.0, routingCost: 1.0,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
                new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)], OutputDistribution.FirstCompatible, AllExternalInputs: true));
        catalog.RegisterTransportPiece(belt);

        var mineA = new MachineDef("mineA", new GridCoord3D(3, 3, 3), ports: [new PortDef("out", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);
        var mineB = new MachineDef("mineB", new GridCoord3D(3, 3, 3), ports: [new PortDef("out", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);

        var furnace = new MachineDef("furnace", new GridCoord3D(3, 2, 2),
            ports:
            [
                new PortDef("in-w", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
                new PortDef("in-top", new GridCoord3D(0, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
                new PortDef("out-1", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true),
                new PortDef("out-2", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)
            ],
            outputPriority: ["out-1", "out-2"], isPassThrough: true, supportsMultiRecipePassThrough: true);

        var press = new MachineDef("press", new GridCoord3D(3, 2, 2),
            ports:
            [
                new PortDef("in-w0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("in-w1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("out-1", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)
            ],
            isPassThrough: true, supportsMultiRecipePassThrough: true);

        var dual = new MachineDef("dual", new GridCoord3D(4, 4, 4),
            ports:
            [
                new PortDef("s1-south", new GridCoord3D(1, 0, 3), Direction3D.South, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("s1-up", new GridCoord3D(1, 3, 3), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("s2-north", new GridCoord3D(1, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("s2-up", new GridCoord3D(1, 3, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: false),
                new PortDef("out", new GridCoord3D(3, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)
            ],
            buffers: [new MachineBuffer("slot1", 1), new MachineBuffer("slot2", 1)],
            inputPaths:
            [
                new MachinePortPath("s1-south", BufferId: "slot1"),
                new MachinePortPath("s1-up", BufferId: "slot1"),
                new MachinePortPath("s2-north", BufferId: "slot2"),
                new MachinePortPath("s2-up", BufferId: "slot2")
            ]);

        catalog.RegisterMachine(mineA);
        catalog.RegisterMachine(mineB);
        catalog.RegisterMachine(furnace);
        catalog.RegisterMachine(press);
        catalog.RegisterMachine(dual);

        catalog.RegisterRecipe(new RecipeDef("r-oreA", 5.0, "mineA", null, new Dictionary<string, double> { ["oreA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-oreB", 5.0, "mineB", null, new Dictionary<string, double> { ["oreB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-ingA", 0.05, "furnace", new Dictionary<string, double> { ["oreA"] = 1 }, new Dictionary<string, double> { ["ingA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-ingB", 0.05, "furnace", new Dictionary<string, double> { ["oreB"] = 1 }, new Dictionary<string, double> { ["ingB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-plateA", 0.05, "press", new Dictionary<string, double> { ["ingA"] = 1 }, new Dictionary<string, double> { ["plateA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-plateB", 0.05, "press", new Dictionary<string, double> { ["ingB"] = 1 }, new Dictionary<string, double> { ["plateB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-alloy", 5.0, "dual",
            new Dictionary<string, double> { ["plateA"] = 1, ["plateB"] = 1 },
            new Dictionary<string, double> { ["alloy"] = 1 },
            inputPositions: [new RecipePosition("slot1", "plateA", 1), new RecipePosition("slot2", "plateB", 1)]));

        var sz = new GridCoord3D(3, 1, 3);
        var szPorts = FixedAnchor.CreateEdgePorts(sz, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, idPrefix: "up")
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.West, PortDirection.Input, idPrefix: "w"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.East, PortDirection.Input, idPrefix: "e"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.North, PortDirection.Input, idPrefix: "n"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.South, PortDirection.Input, idPrefix: "s"))
            .ToList();
        var sellZone = new FixedAnchor("sell", "sell", FixedAnchorKind.SellZone, new GridCoord3D(20, 0, 10), sz, szPorts,
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
            autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(26, 10, 26))], fixedAnchors: [sellZone]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);

                using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, System.Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timeoutTimer = new System.Threading.Timer(_ => runCtrl.Cancel(), null, 30000, System.Threading.Timeout.Infinite);

        PlotProfitReport? report = null;
        string? canceledMsg = null;
        try
        {
            report = new PlotProfitOptimizer().OptimizeForMaxProfit(
                catalog, new PlotProfitRequest(focusItemId: "alloy"), space, rules,
                routingOptions: new RoutingOptions { TransportPieces = [belt] });
        }
        catch (OperationCanceledException)
        {
            canceledMsg = "TIMEOUT 30s atingido no Stage34.";
        }

        var diag = new System.Text.StringBuilder();
        if (canceledMsg is not null) diag.AppendLine(canceledMsg);
        if (report is not null)
        {
            diag.AppendLine($"IsFeasible={report.IsFeasible} | Msg={report.Message}");
            var traceProp = report.GetType().GetProperty("DebugTrace") ?? report.GetType().GetProperty("Trace") ?? report.GetType().GetProperty("ProfitTrace");
            if (traceProp?.GetValue(report) is System.Collections.IEnumerable lines && lines is not string)
            {
                diag.AppendLine("=== REPORT TRACE ===");
                foreach (var item in lines) diag.AppendLine("  " + item);
            }
        }
        diag.AppendLine("=== LIVE LOG ===");
        diag.AppendLine(runCtrl.BuildLogText(120));

        Assert.True(report is not null && report.IsFeasible, diag.ToString());
    }

    [Fact]
    public void Diag_SmallModule_TenMachines()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("oreA", "Ore A", unitValue: 10));
        catalog.RegisterItem(new ItemDef("oreB", "Ore B", unitValue: 10));
        catalog.RegisterItem(new ItemDef("ingA", "Ingot A", unitValue: 20));
        catalog.RegisterItem(new ItemDef("ingB", "Ingot B", unitValue: 20));
        catalog.RegisterItem(new ItemDef("plateA", "Plate A", unitValue: 40));
        catalog.RegisterItem(new ItemDef("plateB", "Plate B", unitValue: 40));
        catalog.RegisterItem(new ItemDef("alloy", "Living Alloy", unitValue: 500));

        var beltCells = new[] { new GridCoord3D(1, 0, 0), new GridCoord3D(1, 0, 1) };
        var belt = new TransportPieceDef("belt2x1", "Belt 2x1", FlowChannel.Solid, TransportSegmentKind.BeltOrPipe,
            new GridCoord3D(1, 0, 0), beltCells, maxRatePerSecond: 4.0, routingCost: 1.0,
            connections: new TransportConnections([], [new TransportPort(new GridCoord3D(1, 0, 0), Direction3D.East, MaxDropSightHeight: 9),
                new TransportPort(new GridCoord3D(1, 0, 1), Direction3D.East, MaxDropSightHeight: 9)], OutputDistribution.FirstCompatible, AllExternalInputs: true));
        catalog.RegisterTransportPiece(belt);

        var mineA = new MachineDef("mineA", new GridCoord3D(3, 3, 3), ports: [new PortDef("out", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);
        var mineB = new MachineDef("mineB", new GridCoord3D(3, 3, 3), ports: [new PortDef("out", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, maxDropSightHeight: 1)]);
        var furnace = new MachineDef("furnace", new GridCoord3D(3, 2, 2),
            ports: [new PortDef("in-w", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
                    new PortDef("in-top", new GridCoord3D(0, 1, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: true, capturesAirborne: true),
                    new PortDef("out-1", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true),
                    new PortDef("out-2", new GridCoord3D(2, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)],
            outputPriority: ["out-1", "out-2"], isPassThrough: true, supportsMultiRecipePassThrough: true);
        var press = new MachineDef("press", new GridCoord3D(3, 2, 2),
            ports: [new PortDef("in-w0", new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input, acceptsMultipleItems: false),
                    new PortDef("in-w1", new GridCoord3D(0, 0, 1), Direction3D.West, PortDirection.Input, acceptsMultipleItems: false),
                    new PortDef("out-1", new GridCoord3D(2, 0, 0), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)],
            isPassThrough: true, supportsMultiRecipePassThrough: true);
        var dual = new MachineDef("dual", new GridCoord3D(4, 4, 4),
            ports: [new PortDef("s1-south", new GridCoord3D(1, 0, 3), Direction3D.South, PortDirection.Input, acceptsMultipleItems: false),
                    new PortDef("s1-up", new GridCoord3D(1, 3, 3), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: false),
                    new PortDef("s2-north", new GridCoord3D(1, 0, 0), Direction3D.North, PortDirection.Input, acceptsMultipleItems: false),
                    new PortDef("s2-up", new GridCoord3D(1, 3, 0), Direction3D.Up, PortDirection.Input, acceptsMultipleItems: false),
                    new PortDef("out", new GridCoord3D(3, 0, 1), Direction3D.East, PortDirection.Output, acceptsMultipleItems: true)],
            buffers: [new MachineBuffer("slot1", 1), new MachineBuffer("slot2", 1)],
            inputPaths: [new MachinePortPath("s1-south", BufferId: "slot1"), new MachinePortPath("s1-up", BufferId: "slot1"),
                         new MachinePortPath("s2-north", BufferId: "slot2"), new MachinePortPath("s2-up", BufferId: "slot2")]);

        catalog.RegisterMachine(mineA); catalog.RegisterMachine(mineB); catalog.RegisterMachine(furnace); catalog.RegisterMachine(press); catalog.RegisterMachine(dual);
        catalog.RegisterRecipe(new RecipeDef("r-oreA", 5.0, "mineA", null, new Dictionary<string, double> { ["oreA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-oreB", 5.0, "mineB", null, new Dictionary<string, double> { ["oreB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-ingA", 0.05, "furnace", new Dictionary<string, double> { ["oreA"] = 1 }, new Dictionary<string, double> { ["ingA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-ingB", 0.05, "furnace", new Dictionary<string, double> { ["oreB"] = 1 }, new Dictionary<string, double> { ["ingB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-plateA", 0.05, "press", new Dictionary<string, double> { ["ingA"] = 1 }, new Dictionary<string, double> { ["plateA"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-plateB", 0.05, "press", new Dictionary<string, double> { ["ingB"] = 1 }, new Dictionary<string, double> { ["plateB"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("r-alloy", 5.0, "dual",
            new Dictionary<string, double> { ["plateA"] = 1, ["plateB"] = 1 }, new Dictionary<string, double> { ["alloy"] = 1 },
            inputPositions: [new RecipePosition("slot1", "plateA", 1), new RecipePosition("slot2", "plateB", 1)]));

        var sz = new GridCoord3D(3, 1, 3);
        var szPorts = FixedAnchor.CreateEdgePorts(sz, Direction3D.Up, PortDirection.Input, capturesAirborne: true, captureHeight: 2, idPrefix: "up")
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.West, PortDirection.Input, idPrefix: "w"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.East, PortDirection.Input, idPrefix: "e"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.North, PortDirection.Input, idPrefix: "n"))
            .Concat(FixedAnchor.CreateEdgePorts(sz, Direction3D.South, PortDirection.Input, idPrefix: "s")).ToList();
        var sellZone = new FixedAnchor("sell", "sell", FixedAnchorKind.SellZone, new GridCoord3D(20, 0, 10), sz, szPorts,
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, minSize: sz, maxSize: sz,
            autoGenerateEdgePorts: true, autoPortFace: Direction3D.Up, autoPortCapturesAirborne: true, autoPortCaptureHeight: 2);

        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(26, 10, 26))], fixedAnchors: [sellZone]);
        var rules = new Voxel3DRuleset("3D", maxHeightY: 10, supportsFreefall: true, requireGroundOrSupport: false);

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, System.Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        using var timeoutTimer = new System.Threading.Timer(_ => runCtrl.Cancel(), null, 10000, System.Threading.Timeout.Infinite);

        PlotProfitReport? report = null;
        try
        {
            report = new PlotProfitOptimizer().OptimizeForMaxProfit(
                catalog, new PlotProfitRequest(focusItemId: "alloy", maxTotalMachines: 10), space, rules,
                routingOptions: new RoutingOptions { TransportPieces = [belt] });
        }
        catch (OperationCanceledException) { }

        Assert.True(report is not null && report.IsFeasible, runCtrl.BuildLogText(120));
    }

    [Fact]
    public void Diag_RealT3FreeProfit()
    {
        var dir = new System.IO.DirectoryInfo(System.AppContext.BaseDirectory);
        string? t3Path = null;
        while (dir is not null)
        {
            var candidate = System.IO.Path.Combine(dir.FullName, "src", "FactoryOptimizer.Godot", "t3.fopt.json");
            if (System.IO.File.Exists(candidate)) { t3Path = candidate; break; }
            dir = dir.Parent;
        }
        if (t3Path is null) return;

        var session = new FactoryOptimizer.Core.Application.FactorySession();
        session.LoadProjectFromFile(t3Path);

        using var runCtrl = new OptimizationRunControl();
        runCtrl.ConfigureResources(CpuScheduleMode.Max, System.Environment.ProcessorCount, 0, appHasFocus: true);
        using var runScope = OptimizationRunContext.Enter(runCtrl);
        // O lucro livre também testa produtos alternativos após o objetivo principal.
        var timeout = TimeSpan.FromMinutes(3);
        using var timeoutTimer = new System.Threading.Timer(_ => runCtrl.Cancel(), null, timeout, System.Threading.Timeout.InfiniteTimeSpan);

        PlotProfitReport? report = null;
        string? canceled = null;
        try
        {
            report = session.ComputePlotProfitSnapshot(new PlotProfitRequest());
        }
        catch (OperationCanceledException)
        {
            canceled = $"TIMEOUT de {timeout.TotalSeconds:N0}s no t3.fopt.json.";
        }

        var msg = $"{canceled ?? ""} IsFeasible={report?.IsFeasible} Msg={report?.Message}\n{runCtrl.BuildLogText(140)}";
        // Quatro linhas de diamond charm com fontes balanceadas vendem 120 itens/min neste cenário.
        Assert.True(report is { IsFeasible: true, OptimizationReport.IsFullyValid: true,
            ActualNetProfitPerMinute: >= 17_999_999_999 }, msg);
    }
}
