using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class Stage17PlotResizeAndMultiSellZoneTests
{
    [Fact]
    public void ResizePrimaryPlot_UpdatesDimensionsAndMaxHeightWhilePreservingAnchorsAndPlatforms()
    {
        var session = new FactorySession();
        session.LoadPreset(PresetFixtures.CreateStage15PlatformsAndTeleportersPreset());

        int initialAnchors = session.BuildSpace.FixedAnchors.Count;
        int initialPlatforms = session.BuildSpace.Platforms.Count;

        // Redimensiona a plot para um tamanho bem maior (60x20x45) sem perder SellZones nem plataformas
        session.ResizePrimaryPlot(60, 20, 45);

        Assert.Equal(new GridCoord3D(60, 20, 45), session.BuildSpace.AllowedRegions[0].Size);
        Assert.Equal(initialAnchors, session.BuildSpace.FixedAnchors.Count);
        Assert.Equal(initialPlatforms, session.BuildSpace.Platforms.Count);
        Assert.True(session.Ruleset is Voxel3DRuleset v3 && v3.MaxHeightY >= 20);
        Assert.True(session.BuildSpace.Contains(new GridCoord3D(55, 18, 40)));
    }

    [Fact]
    public void MultipleSellZones_CanBeCreatedMovedResizedRotatedAndRoutedSmartly()
    {
        var session = new FactorySession();
        session.CreateNewProject("Multi SellZone Test", is3D: true, supportsFreefall: true);
        session.ResizePrimaryPlot(24, 6, 14);

        session.UpsertItem(new ItemDef("Iron Bar", "Barra de Ferro", FlowChannel.Solid, unitValue: 10));
        session.UpsertMachine(new MachineDef("Drill", new GridCoord3D(2, 1, 2), "Broca", ports: new[]
        {
            new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output, FlowChannel.Solid, 20.0, required: true)
        }));
        session.UpsertRecipe(new RecipeDef("mine-bar", 1.0, "drill", null,
            new Dictionary<string, double> { ["iron bar"] = 20 }, "Produzir Barra"));

        // Cria 2 SellZones distintas com tamanhos diferentes
        var sz1Size = new GridCoord3D(3, 1, 2);
        var sell1 = new FixedAnchor("sell-1", "Sell Zone 1", FixedAnchorKind.SellZone, new GridCoord3D(10, 0, 1), sz1Size,
            FixedAnchor.CreateEdgePorts(sz1Size, Direction3D.West, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true));

        var sz2Size = new GridCoord3D(4, 1, 2);
        var sell2 = new FixedAnchor("sell-2", "Sell Zone 2", FixedAnchorKind.SellZone, new GridCoord3D(18, 0, 9), sz2Size,
            FixedAnchor.CreateEdgePorts(sz2Size, Direction3D.North, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true));

        session.UpsertFixedAnchor(sell1);
        session.UpsertFixedAnchor(sell2);
        Assert.Equal(2, session.BuildSpace.FixedAnchors.Count);

        // Seleciona sell-1 e move / gira via comandos da sessao
        session.SelectEntity("sell-1");
        Assert.True(session.TryMoveSelected(new GridCoord3D(2, 0, 1)));
        Assert.Equal(new GridCoord3D(12, 0, 2), session.BuildSpace.FixedAnchors[0].Origin);

        Assert.True(session.TryRotateSelected(1));
        Assert.Equal(1, session.BuildSpace.FixedAnchors[0].RotationQuarterTurns);

        // Redimensiona sell-2 para 6x1x2 com 6 portas na borda Norte
        var newSz2 = new GridCoord3D(6, 1, 2);
        var resizedSell2 = new FixedAnchor("sell-2", "Sell Zone 2 Grande", FixedAnchorKind.SellZone, new GridCoord3D(16, 0, 10), newSz2,
            FixedAnchor.CreateEdgePorts(newSz2, Direction3D.North, PortDirection.Input, FlowChannel.Solid, 20.0, acceptsMultipleItems: true));
        Assert.True(session.ReplaceFixedAnchor("sell-2", resizedSell2));
        Assert.Equal(6, session.BuildSpace.FixedAnchors[1].Ports.Count);

        // Otimiza 20/s (1 Drill): deve criar exatamente 1 rota para a porta mais próxima (sem spammar todas as 8 portas!)
        foreach (var piece in TransportPieceFixtures.CreateFactorySimulatorDefaults())
            session.UpsertTransportPiece(piece);
        session.ConfigureBeltRate(20.0);
        var report = session.ComputeOptimizationSnapshot("iron bar", 20.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        Assert.True(report.IsFullyValid);
        Assert.Single(report.Routing!.Routes);
    }
}
