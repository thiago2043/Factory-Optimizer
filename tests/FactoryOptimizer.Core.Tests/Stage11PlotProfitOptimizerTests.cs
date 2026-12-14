using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Placement;
using FactoryOptimizer.Core.Solvers.Production;
using FactoryOptimizer.Core.Solvers.Routing;

namespace FactoryOptimizer.Core.Tests;

public class Stage11PlotProfitOptimizerTests
{
    [Fact]
    public void PlotProfitOptimizer_FreeProfitTestsAnotherProductWhenLpWinnerCannotBePlaced()
    {
        var catalog = new FactoryCatalog();
        var port = new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output);
        catalog.RegisterItem(new ItemDef("valuable", unitValue: 100));
        catalog.RegisterItem(new ItemDef("viable", unitValue: 10));
        catalog.RegisterMachine(new MachineDef("tall-machine", new GridCoord3D(1, 2, 1), ports: [port], purchasePrice: 5));
        catalog.RegisterMachine(new MachineDef("small-machine", new GridCoord3D(1, 1, 1), ports: [port], purchasePrice: 5));
        catalog.RegisterRecipe(new RecipeDef("make-valuable", 1, "tall-machine", null,
            new Dictionary<string, double> { ["valuable"] = 1 }));
        catalog.RegisterRecipe(new RecipeDef("make-viable", 1, "small-machine", null,
            new Dictionary<string, double> { ["viable"] = 1 }));

        var sellZone = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone,
            new GridCoord3D(1, 0, 0), new GridCoord3D(1, 1, 1),
            [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)]);
        var bounds = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(2, 1, 1));
        var space = new BuildSpace([bounds], fixedAnchors: [sellZone]);
        var optimizer = new PlotProfitOptimizer();
        var ruleset = new Grid2DRuleset();

        var focused = optimizer.OptimizeForMaxProfit(catalog,
            new PlotProfitRequest(cashBudget: 5, plotFillFactor: 1, focusItemId: "valuable"), space, ruleset);
        Assert.False(focused.IsFeasible);

        var report = optimizer.OptimizeForMaxProfit(catalog, new PlotProfitRequest(cashBudget: 5, plotFillFactor: 1), space, ruleset);
        Assert.True(report.IsFeasible, report.Message);
        Assert.True(report.OptimizationReport!.IsFullyValid);
        Assert.Equal("viable", Assert.Single(report.SoldItemsPerSecond).Key);
        Assert.Equal(600.0, report.ActualNetProfitPerMinute, precision: 6);
        Assert.Equal(6000.0, report.LpUpperBoundProfitPerMinute, precision: 6);
        Assert.Equal(5.0, report.TotalMoneySpent, precision: 6);
    }

    [Fact]
    public void PlotProfitOptimizer_RepeatsAValidRoutedModuleWithIndependentSales()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("product", unitValue: 10));
        catalog.RegisterMachine(new MachineDef("producer", GridCoord3D.One, purchasePrice: 5,
            ports: [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]));
        catalog.RegisterRecipe(new RecipeDef("make-product", 1, "producer", null,
            new Dictionary<string, double> { ["product"] = 1 }));
        var sellZone = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone, new GridCoord3D(2, 0, 1), GridCoord3D.One,
            [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)],
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, useManualPorts: true);
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(8, 1, 4))], fixedAnchors: [sellZone]);
        var request = new PlotProfitRequest(cashBudget: 10, maxTotalMachines: 2);
        var optimizer = new PlotProfitOptimizer(placementSolver: new SingleMachinePlacementSolver());

        var report = optimizer.OptimizeForMaxProfit(catalog, request, space, new Grid2DRuleset());

        Assert.True(report.IsFeasible, report.Message);
        Assert.True(report.OptimizationReport!.IsFullyValid);
        Assert.Equal(2, report.ModuleCopiesPlaced);
        Assert.Equal(2, report.Layout!.Placeables.Count);
        Assert.Equal(2, report.Layout.Space.FixedAnchors.Count);
        Assert.Equal(2, report.Layout.Routes.Count);
        Assert.Equal(2.0, report.SoldItemsPerSecond["product"], precision: 6);
        Assert.Equal(1200.0, report.ActualNetProfitPerMinute, precision: 6);
        Assert.Equal(10.0, report.TotalMoneySpent, precision: 6);
    }

    [Fact]
    public void PlotProfitOptimizer_RotatesRoutedModuleToFitPerpendicularRegion()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("product", unitValue: 10));
        catalog.RegisterMachine(new MachineDef("producer", new GridCoord3D(2, 1, 1),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterRecipe(new RecipeDef("make-product", 1, "producer", null,
            new Dictionary<string, double> { ["product"] = 1 }));
        var sellZone = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone, new GridCoord3D(2, 0, 0), GridCoord3D.One,
            [new PortDef("in", GridCoord3D.Zero, Direction3D.West, PortDirection.Input)],
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize, useManualPorts: true);
        var space = new BuildSpace(
            [new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(3, 1, 1)),
             new BoundingBox3D(new GridCoord3D(4, 0, 2), new GridCoord3D(1, 1, 3))],
            fixedAnchors: [sellZone]);
        var optimizer = new PlotProfitOptimizer(placementSolver: new SingleMachinePlacementSolver());

        var report = optimizer.OptimizeForMaxProfit(catalog, new PlotProfitRequest(maxTotalMachines: 2),
            space, new Voxel3DRuleset());

        Assert.True(report.IsFeasible, report.Message);
        Assert.True(report.OptimizationReport!.IsFullyValid);
        Assert.Equal(2, report.ModuleCopiesPlaced);
        Assert.Equal(2.0, report.SoldItemsPerSecond["product"], precision: 6);
        Assert.Equal(2, report.Layout!.Routes.Values.Select(r => r.SourcePort.WorldFace is Direction3D.East or Direction3D.West)
            .Distinct().Count());
    }

    private sealed class SingleMachinePlacementSolver : IPlacementSolver
    {
        private readonly TopologicalPackingPlacer _placer = new();

        public PlacementResult Place(FactoryCatalog catalog, ProductionPlan plan, BoundingBox3D buildArea,
            GameRuleset ruleset, PlacementOptions? options = null) =>
            Place(catalog, plan, BuildSpace.FromBox(buildArea), ruleset, options);

        public PlacementResult Place(FactoryCatalog catalog, ProductionPlan plan, BuildSpace buildSpace,
            GameRuleset ruleset, PlacementOptions? options = null)
        {
            if (plan.TotalRoundedMachines <= 1)
                return _placer.Place(catalog, plan, buildSpace, ruleset, options);

            var layout = new FactoryLayout(buildSpace, ruleset);
            return new PlacementResult(layout, new Dictionary<string, IReadOnlyList<MachineInstance>>(),
                [new UnplacedMachineEntry("make-product", "producer", "Somente uma máquina por posicionamento no teste.")],
                0, 0, 0);
        }
    }

    [Fact]
    public void PlotProfitOptimizer_InventoryOnly_UsesOnlyOwnedMachinesWithZeroSpend()
    {
        var preset = BuiltinPresets.Create2DGearFactory();
        var optimizer = new PlotProfitOptimizer();

        var request = new PlotProfitRequest(
            machineInventory: new Dictionary<string, int>
            {
                ["miner"] = 2,
                ["smelter"] = 2,
                ["assembler"] = 1
            },
            inventoryOnly: true,
            focusItemId: "gear");

        var report = optimizer.OptimizeForMaxProfit(
            preset.Catalog,
            request,
            preset.EffectiveBuildSpace,
            preset.DefaultRuleset);

        Assert.True(report.IsFeasible, report.Message);
        Assert.Equal(0.0, report.TotalMoneySpent, precision: 6);
        Assert.True(report.ActualNetProfitPerMinute > 0.0);
        Assert.True(report.ActualNetProfitPerMinute <= report.LpUpperBoundProfitPerMinute + 1e-3);
        Assert.True(report.OptimizationReport!.IsFullyValid);
        Assert.All(report.MachineBreakdown, b => Assert.Equal(0, b.ToBuy));
    }

    [Fact]
    public void PlotProfitOptimizer_InventoryPlusBudget_BuysSecondModuleAndRoutesToSellZone()
    {
        // Preset L-Plot: T10 Drill ($500) + T10 Smelter ($1200) = $1700 por módulo (produz 20 barras/s = $30.000/min)
        // Inventário: 1 Drill + 1 Smelter | Orçamento: $1700 -> deve montar exatamente 2 módulos ($60.000/min)
        var preset = PresetFixtures.CreateFactorySimulatorLPlot();
        var optimizer = new PlotProfitOptimizer();

        var request = new PlotProfitRequest(
            machineInventory: new Dictionary<string, int>
            {
                ["t10 drill"] = 1,
                ["t10 smelter"] = 1
            },
            cashBudget: 1700.0,
            focusItemId: "titanium bar");

        var report = optimizer.OptimizeForMaxProfit(
            preset.Catalog,
            request,
            preset.EffectiveBuildSpace,
            preset.DefaultRuleset,
            routingOptions: new RoutingOptions
            {
                MaxChannelRatePerCell = preset.DefaultMaxBeltRate,
                TransportPieces = preset.DefaultTransportPieces
            });

        Assert.True(report.IsFeasible, report.Message);
        Assert.True(report.OptimizationReport!.IsFullyValid);
        Assert.Equal(2, report.ModuleCopiesPlaced);
        Assert.Equal(4, report.Layout!.Placeables.Count);
        Assert.Equal(1700.0, report.TotalMoneySpent, precision: 4);
        Assert.Equal(0.0, report.RemainingBudget!.Value, precision: 4);
        Assert.Equal(60_000.0, report.ActualNetProfitPerMinute, precision: 2);
        Assert.True(report.PaybackMinutes > 0.0);
        Assert.NotEmpty(report.UpgradeRecommendations);
    }

    [Fact]
    public void PlotProfitOptimizer_FillsTightPlotUsingBinarySearchInLogarithmicTrials()
    {
        var preset = BuiltinPresets.Create2DGearFactory();
        var optimizer = new PlotProfitOptimizer();

        // Plot 2D compacta 14x1x8 com orçamento folgado ($50.000) -> enche a plot em poucas tentativas
        var tightSpace = BuildSpace.FromBox(new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(14, 1, 8)));
        var request = new PlotProfitRequest(
            cashBudget: 50_000.0,
            focusItemId: "gear",
            maxModuleCopiesToSearch: 16);

        var report = optimizer.OptimizeForMaxProfit(
            preset.Catalog,
            request,
            tightSpace,
            preset.DefaultRuleset);

        Assert.True(report.IsFeasible, report.Message);
        Assert.True(report.OptimizationReport!.IsFullyValid);
        Assert.True(report.ModuleCopiesPlaced >= 1);
        Assert.True(report.EvaluatedPhysicalCandidates <= 20); // Busca binária: pouquíssimas tentativas!
        Assert.True(report.ActualNetProfitPerMinute > 0.0);
    }

    [Fact]
    public void InventoryTextParserAndSession_ExecutePlotProfitEndToEnd()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateFactorySimulatorLPlot();
        session.LoadPreset(preset);

        var parsed = InventoryTextParser.ParseMachineInventory(
            "T10 Drill: 1\nT10 Smelter x1",
            session.Catalog);

        Assert.Equal(1, parsed["t10 drill"]);
        Assert.Equal(1, parsed["t10 smelter"]);

        var report = session.ComputePlotProfitSnapshot(new PlotProfitRequest(
            machineInventory: parsed,
            cashBudget: 1700.0,
            focusItemId: "titanium bar"));

        session.ApplyPlotProfitReport(report);

        Assert.True(report.IsFeasible);
        Assert.Same(report, session.LastPlotProfitReport);
        Assert.Equal(4, session.ActiveLayout!.Placeables.Count);
        Assert.True(session.LatestValidation!.IsValid);
    }
}
