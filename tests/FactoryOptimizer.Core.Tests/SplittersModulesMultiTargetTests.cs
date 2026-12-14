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

namespace FactoryOptimizer.Core.Tests;

public class SplittersModulesMultiTargetTests
{
    [Fact]
    public void PathFinder3DRouter_CreatesSplitterJunctions_WhenOneMinerFeedsThreeSmelters()
    {
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(10, 1, 9));
        var layout = new FactoryLayout(area, new Grid2DRuleset());

        var minerDef = new MachineDef("Miner", GridCoord3D.One, ports: new[]
        {
            new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        });
        var smelterDef = new MachineDef("Smelter", GridCoord3D.One, ports: new[]
        {
            new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input, FlowChannel.Solid, required: true)
        });

        var miner = new MachineInstance("m1", minerDef, new GridCoord3D(1, 0, 4));
        var s1 = new MachineInstance("s1", smelterDef, new GridCoord3D(7, 0, 1));
        var s2 = new MachineInstance("s2", smelterDef, new GridCoord3D(7, 0, 4));
        var s3 = new MachineInstance("s3", smelterDef, new GridCoord3D(7, 0, 7));

        layout.AddPlaceable(miner);
        layout.AddPlaceable(s1);
        layout.AddPlaceable(s2);
        layout.AddPlaceable(s3);

        var outPort = miner.GetExternalPorts()[0];
        var nets = new[]
        {
            new RouteNetRequest("fan-1", "iron ore", FlowChannel.Solid, 1.0, outPort, s1.GetExternalPorts()[0]),
            new RouteNetRequest("fan-2", "iron ore", FlowChannel.Solid, 1.0, outPort, s2.GetExternalPorts()[0]),
            new RouteNetRequest("fan-3", "iron ore", FlowChannel.Solid, 1.0, outPort, s3.GetExternalPorts()[0])
        };

        var router = new PathFinder3DRouter();
        var result = router.RouteAll(layout, nets, new RoutingOptions
        {
            TransportPieces = new[]
            {
                TestTransportPieces.Belt(),
                TransportPieceDef.CreateJunctionPiece("test-splitter", "Divisor de teste", FlowChannel.Solid, isMerger: false)
            }
        });

        Assert.True(result.AllRouted);
        Assert.True(result.CongestionResolved);
        Assert.Equal(0, result.RemainingConflicts);
        Assert.True(result.JunctionCells.Count >= 1);

        foreach (var route in result.Routes)
            layout.SetRoute(route);

        var validation = LayoutValidationPipeline.CreateDefault().Validate(layout);
        Assert.True(validation.IsValid);
    }

    [Fact]
    public void RatioModuleDecomposer_TilesIdenticalCompactModulesAutomatically()
    {
        var preset = BuiltinPresets.Create2DGearFactory();
        var pipeline = new FactoryOptimizationPipeline();

        // Meta 3.0/s de engrenagens com menor custo de MP -> 3 Miner + 3 Smelter + 3 Assembler (MDC = 3 -> 3 módulos 1+1+1!)
        var report = pipeline.Optimize(
            preset.Catalog,
            new ProductionRequest(
                targetRates: new Dictionary<string, double> { ["gear"] = 3.0 },
                objective: ProductionObjective.MinimizeRawCost()),
            new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(30, 1, 20)),
            new Grid2DRuleset("2D Modular"),
            new PlacementOptions { UseRepeatableModules = true });

        Assert.True(report.IsFullyValid, FormatReportDiagnostics(report));
        Assert.Equal(3, report.Placement!.ModuleTileCount);
        Assert.NotNull(report.Placement.ModuleUnitBounds);
        Assert.Equal(9, report.Layout!.Placeables.Count);
    }

    [Fact]
    public void FactorySession_OptimizesMultipleSimultaneousTargets()
    {
        var session = new FactorySession();
        session.LoadPreset(BuiltinPresets.Create2DGearFactory());

        var targets = new Dictionary<string, double>
        {
            ["gear"] = 1.0,
            ["iron plate"] = 2.0
        };

        var report = session.ComputeOptimizationSnapshot(targets, ProductionObjective.MinimizeRawCost());
        session.ApplyOptimizationReport(report);

        Assert.True(report.Production.IsMathematicallyOptimal);
        Assert.True(report.IsFullyValid, FormatReportDiagnostics(report));
        // 1 gear precisa 2 plates + 2 plates extras = 4 plates/s -> 2 smelters + 2 miners + 1 assembler = 5 máquinas
        Assert.Equal(5, report.Production.TotalRoundedMachines);
    }
    [Fact]
    public void FullPipeline_RoutesRealMerger_WhenTwoMinersFeedOneFastSmelter()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(TestTransportPieces.Belt());
        catalog.RegisterTransportPiece(TransportPieceDef.CreateJunctionPiece("test-merger", "Combinador de teste", FlowChannel.Solid, isSplitter: false));
        catalog.RegisterItem(new ItemDef("Ore"));
        catalog.RegisterItem(new ItemDef("Plate"));

        catalog.RegisterMachine(new MachineDef("Miner", new GridCoord3D(2, 1, 2), ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("Fast Smelter", new GridCoord3D(2, 1, 2), ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        }));

        // 2 Mineradoras (1 ore/s cada) alimentam 1 Fornalha RÃ¡pida (consome 2 ore/s -> 1 plate/s)
        catalog.RegisterRecipe(new RecipeDef("Mine", 1.0, "miner", null, new Dictionary<string, double> { ["ore"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("Smelt", 1.0, "fast smelter",
            new Dictionary<string, double> { ["ore"] = 2 },
            new Dictionary<string, double> { ["plate"] = 1 }));

        var pipeline = new FactoryOptimizationPipeline();
        var report = pipeline.Optimize(
            catalog,
            new ProductionRequest(new Dictionary<string, double> { ["plate"] = 1.0 }),
            new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 1, 10)),
            new Grid2DRuleset("2D Merger Test"));

        Assert.True(report.IsFullyValid, FormatReportDiagnostics(report));
        Assert.Equal(3, report.Layout!.Placeables.Count);
        Assert.Equal(2, report.Routing!.Routes.Count);
        Assert.True(report.Routing.JunctionCells.Count >= 1);
    }
    [Fact]
    public void FullPipeline_RoutesRealSplitter_WhenOneFastMinerFeedsTwoSmelters()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterTransportPiece(TestTransportPieces.Belt());
        catalog.RegisterTransportPiece(TransportPieceDef.CreateJunctionPiece("test-splitter", "Divisor de teste", FlowChannel.Solid, isMerger: false));
        catalog.RegisterItem(new ItemDef("Ore"));
        catalog.RegisterItem(new ItemDef("Plate"));

        catalog.RegisterMachine(new MachineDef("Fast Miner", new GridCoord3D(2, 1, 2), ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, required: true)
        }));
        catalog.RegisterMachine(new MachineDef("Smelter", new GridCoord3D(2, 1, 2), ports: new[]
        {
            new PortDef("in",  new GridCoord3D(0, 0, 0), Direction3D.West, PortDirection.Input,  FlowChannel.Solid, required: true),
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid)
        }));

        // 1 Mineradora RÃ¡pida (2 ore/s) alimenta 2 Fornalhas (1 ore/s cada -> 2 plate/s)
        catalog.RegisterRecipe(new RecipeDef("Mine Fast", 1.0, "fast miner", null, new Dictionary<string, double> { ["ore"] = 2 }));
        catalog.RegisterRecipe(new RecipeDef("Smelt", 1.0, "smelter",
            new Dictionary<string, double> { ["ore"] = 1 },
            new Dictionary<string, double> { ["plate"] = 1 }));

        var pipeline = new FactoryOptimizationPipeline();
        var report = pipeline.Optimize(
            catalog,
            new ProductionRequest(new Dictionary<string, double> { ["plate"] = 2.0 }),
            new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(16, 1, 10)),
            new Grid2DRuleset("2D Splitter Test"));

        Assert.True(report.IsFullyValid, FormatReportDiagnostics(report));
        Assert.Equal(3, report.Layout!.Placeables.Count);
        Assert.Equal(2, report.Routing!.Routes.Count);
        Assert.True(report.Routing.JunctionCells.Count >= 1);
    }
    private static string FormatReportDiagnostics(FullOptimizationReport report)
    {
        var errs = report.Validation?.Errors.Select(e => $"{e.Code}: {e.Message}") ?? Array.Empty<string>();
        var failed = report.Routing?.FailedNetIds ?? Array.Empty<string>();
        var unplaced = report.Placement?.UnplacedMachines.Select(u => u.RecipeId) ?? Array.Empty<string>();
        var poses = report.Layout?.Placeables.Values.Select(p => $"{p.InstanceId}@{p.Origin}r{p.RotationQuarterTurns}") ?? Array.Empty<string>();
        return $"ProdOpt={report.Production.IsMathematicallyOptimal} | AllPlaced={report.Placement?.AllPlaced} (unplaced:[{string.Join(",", unplaced)}]) | Routed={report.Routing?.AllRouted} Conflicts={report.Routing?.RemainingConflicts} FailedNets:[{string.Join(",", failed)}] | Valid={report.Validation?.IsValid} Errs:[{string.Join("; ", errs)}] | Poses:[{string.Join(", ", poses)}]";
    }
}
