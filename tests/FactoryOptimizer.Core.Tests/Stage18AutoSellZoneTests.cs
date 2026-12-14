using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Persistence;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class Stage18AutoSellZoneTests
{
    [Fact]
    public void ManualFacesSurviveAutosizingRotationAndProjectReload()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore"));
        catalog.RegisterMachine(new MachineDef("mine", GridCoord3D.One, ports:
            [new PortDef("out", GridCoord3D.Zero, Direction3D.East, PortDirection.Output)]));
        catalog.RegisterRecipe(new RecipeDef("extract", 1, "mine", null, new Dictionary<string, double> { ["ore"] = 1 }));
        PortDef[] chosen =
        [
            new("west-only", GridCoord3D.Zero, Direction3D.West, PortDirection.Input,
                itemFilter: new TagFilter(["ore"], null)),
            new("east-only", new GridCoord3D(3, 0, 2), Direction3D.East, PortDirection.Input),
            new("top-only", new GridCoord3D(0, 0, 0), Direction3D.Up, PortDirection.Input)
        ];
        var zone = new FixedAnchor("sell", "Venda", FixedAnchorKind.SellZone,
            new GridCoord3D(10, 0, 8), new GridCoord3D(4, 1, 3), chosen,
            placementMode: AnchorPlacementMode.AutoPlaceVariableSize,
            minSize: GridCoord3D.One, maxSize: new GridCoord3D(4, 1, 4), useManualPorts: true);
        var area = new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(20, 1, 14));
        var rules = new Grid2DRuleset();
        var space = BuildSpace.FromBox(area).WithAnchor(zone);
        var report = new FactoryOptimizationPipeline().Optimize(catalog,
            new ProductionRequest(new Dictionary<string, double> { ["ore"] = 1 }), space, rules,
            physicsConfig: PhysicsConfig.Default);

        Assert.True(report.IsFullyValid, string.Join("\n",
            report.UnpairedFlowNotes.Concat(report.Routing?.FailedNetIds ?? [])
                .Concat(report.Validation?.Errors.Select(issue => issue.Message) ?? [])
                .Concat(report.Layout!.Placeables.Values.Concat<IPlaceable>(report.Layout.Space.FixedAnchors)
                    .SelectMany(piece => piece.GetExternalPorts())
                    .Select(port => $"{port.Definition.Id} {port.WorldCell} {port.WorldFace}"))));
        var placed = Assert.Single(report.Layout!.Space.FixedAnchors);
        Assert.Equal(new GridCoord3D(1, 1, 3), placed.UnrotatedSize);
        Assert.Equal(chosen.Select(port => port.Id), placed.Ports.Select(port => port.Id));
        Assert.Equal(new GridCoord3D(0, 0, 2), placed.Ports.Single(port => port.Id == "east-only").LocalOffset);
        var routedPort = Assert.Single(report.Routing!.Routes).TargetPort;
        Assert.Contains(placed.GetExternalPorts(), port => port.Key == routedPort.Key);

        var rotated = placed.WithPlacement(placed.Origin, newRotationQuarterTurns: 1);
        Assert.Equal(Direction3D.North, rotated.GetExternalPorts().Single(port => port.Definition.Id == "west-only").WorldFace);

        var repository = new JsonProjectRepository();
        var reloaded = repository.Deserialize(repository.Serialize(
            new ProjectDocument("Manual", catalog, rules, report.Layout.Space)));
        var saved = Assert.Single(reloaded.BuildSpace.FixedAnchors);
        Assert.True(saved.UseManualPorts);
        Assert.Equal(placed.Ports.Select(port => (port.Face, port.LocalOffset)), saved.Ports.Select(port => (port.Face, port.LocalOffset)));
        Assert.Equal(new[] { "ore" }, saved.Ports.Single(port => port.Id == "west-only").ItemFilter.Whitelist);
    }

    [Fact]
    public void AutoPlaceFixedSizeSellZone_RelocatesNextToOutputMachinesToMinimizeBelts()
    {
        var session = new FactorySession();
        session.CreateNewProject("Auto Fixed SellZone", is3D: false);
        session.ResizePrimaryPlot(20, 1, 10, new Grid2DRuleset("2D AutoSell"));

        session.UpsertItem(new ItemDef("Ingot", "Lingote", FlowChannel.Solid, unitValue: 10));
        session.UpsertMachine(new MachineDef("Smelter", new GridCoord3D(2, 1, 2), "Fornalha", ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
        }));
        session.UpsertRecipe(new RecipeDef("make-ingot", 1.0, "smelter", null,
            new Dictionary<string, double> { ["ingot"] = 10 }, "Fazer Lingote"));

        // SellZone começa longe no canto (17, 0, 8), mas com AutoPlaceFixedSize -> o otimizador deve movê-la para perto da Fornalha!
        var sellSize = new GridCoord3D(2, 1, 1);
        var autoSell = new FixedAnchor(
            "auto-sell-fixed", "SellZone Auto", FixedAnchorKind.SellZone,
            origin: new GridCoord3D(17, 0, 8),
            size: sellSize,
            ports: FixedAnchor.CreateEdgePorts(sellSize, Direction3D.North, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true),
            placementMode: AnchorPlacementMode.AutoPlaceFixedSize,
            autoGenerateEdgePorts: true,
            autoPortFace: Direction3D.North);

        session.UpsertFixedAnchor(autoSell);
        session.UpsertTransportPiece(TestTransportPieces.Belt(20));
        session.ConfigureBeltRate(20.0);

        var report = session.ComputeOptimizationSnapshot("ingot", 10.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid);
        var placedSell = session.BuildSpace.FixedAnchors.Single(a => a.InstanceId == "auto-sell-fixed");
        Assert.Equal(sellSize, placedSell.UnrotatedSize);
        Assert.NotEqual(new GridCoord3D(17, 0, 8), placedSell.Origin);

        // Deve ter acoplado diretamente ou ficado a no máximo 2 células de distância!
        int totalBeltCells = report.Routing!.Routes.Sum(r => r.Cells.Count);
        Assert.True(totalBeltCells <= 2, $"Esperado <= 2 células de esteira com Auto-SellZone, mas gerou {totalBeltCells}.");
    }

    [Fact]
    public void AutoPlaceVariableSizeSellZone_ScalesCompactlyWithRequiredThroughput()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage18AutoSellZonePreset();
        session.LoadPreset(preset);

        // Caso 1: Taxa baixa (15/s <= cap 20/s) -> 1 porta basta, SellZone escolhe tamanho mínimo 1x1x1!
        var repLow = session.ComputeOptimizationSnapshot("cobalt bar", 15.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(repLow);

        Assert.True(repLow.IsFullyValid);
        var sellLow = session.BuildSpace.FixedAnchors.Single(a => a.InstanceId == "auto-sell-zone");
        Assert.Single(sellLow.Ports);
        Assert.Equal(new GridCoord3D(1, 1, 1), sellLow.UnrotatedSize);

        // Caso 2: Taxa alta (55/s > 2 * 20/s) -> precisa de 3 linhas paralelas -> SellZone cresce automaticamente para >= 3 portas!
        var repHigh = session.ComputeOptimizationSnapshot("cobalt bar", 55.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(repHigh);

        Assert.True(repHigh.IsFullyValid);
        var sellHigh = session.BuildSpace.FixedAnchors.Single(a => a.InstanceId == "auto-sell-zone");
        Assert.True(sellHigh.Ports.Count >= 3, $"Esperado >= 3 portas para 55/s (cap 20/s), mas gerou {sellHigh.Ports.Count}.");
        Assert.True(sellHigh.UnrotatedSize.X >= 3 && sellHigh.UnrotatedSize.X <= 6);
    }

    [Fact]
    public void MultipleAutoSellZones_DistributeCleanlyWithoutCollisions()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage18AutoSellZonePreset();
        session.LoadPreset(preset);

        // Adiciona uma 2ª Auto-SellZone com tamanho variável
        var secondSell = new FixedAnchor(
            "auto-sell-zone-2", "Auto SellZone 2", FixedAnchorKind.SellZone,
            origin: new GridCoord3D(15, 0, 9),
            size: new GridCoord3D(2, 1, 1),
            ports: FixedAnchor.CreateEdgePorts(new GridCoord3D(2, 1, 1), Direction3D.North, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true),
            placementMode: AnchorPlacementMode.AutoPlaceVariableSize,
            minSize: new GridCoord3D(1, 1, 1),
            maxSize: new GridCoord3D(4, 1, 2),
            autoGenerateEdgePorts: true,
            autoPortFace: Direction3D.North,
            autoPortMaxRate: 20.0,
            autoPortAcceptsMultipleItems: true);

        session.UpsertFixedAnchor(secondSell);

        var report = session.ComputeOptimizationSnapshot("cobalt bar", 60.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid);
        Assert.Equal(2, session.BuildSpace.FixedAnchors.Count);
        var s1 = session.BuildSpace.FixedAnchors[0];
        var s2 = session.BuildSpace.FixedAnchors[1];
        Assert.False(s1.Bounds.Intersects(s2.Bounds));
    }

    [Fact]
    public void PlotProfitOptimizerAndRepositoryV6_WorkWithVariableSizeAutoSellZone()
    {
        var session = new FactorySession();
        var preset = PresetFixtures.CreateStage18AutoSellZonePreset();
        session.LoadPreset(preset);

        var profitReport = session.ComputePlotProfitSnapshot(new PlotProfitRequest(
            cashBudget: 4000.0,
            focusItemId: "cobalt bar"));
        session.ApplyPlotProfitReport(profitReport);

        Assert.True(profitReport.IsFeasible, profitReport.Message);
        Assert.True(profitReport.OptimizationReport!.IsFullyValid);
        Assert.True(profitReport.ActualNetProfitPerMinute > 0.0);

        // Valida salvamento e carregamento completo (Schema v6) preservando modo e limites Min/Max
        var repo = new JsonProjectRepository();
        string json = repo.Serialize(new ProjectDocument(
            session.ActiveProfileName, session.Catalog, session.Ruleset,
            session.BuildSpace, session.ActiveLayout, session.Physics));
        var loaded = repo.Deserialize(json);

        var loadedSell = loaded.BuildSpace.FixedAnchors.Single(a => a.InstanceId == "auto-sell-zone");
        Assert.Equal(AnchorPlacementMode.AutoPlaceVariableSize, loadedSell.PlacementMode);
        Assert.Equal(new GridCoord3D(1, 1, 1), loadedSell.MinSize);
        Assert.Equal(new GridCoord3D(6, 1, 2), loadedSell.MaxSize);
    }
}
