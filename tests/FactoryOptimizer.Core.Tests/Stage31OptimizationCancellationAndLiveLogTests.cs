using FactoryOptimizer.Core.Domain;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Layout;
using FactoryOptimizer.Core.Optimization;
using FactoryOptimizer.Core.Rules;
using FactoryOptimizer.Core.Solvers.Routing;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage31OptimizationCancellationAndLiveLogTests
{
    [Fact]
    public void LiveRunContext_RecordsProgressLogs_AndSupportsImmediateCancellation()
    {
        var catalog = new FactoryCatalog();
        catalog.RegisterItem(new ItemDef("ore", "Ore", unitValue: 10));
        catalog.RegisterTransportPiece(TransportPieceDef.CreateStraightBelt("belt", "Belt", FlowChannel.Solid, 1, allowsTurns: true));
        catalog.RegisterMachine(new MachineDef("miner", new GridCoord3D(2, 1, 2),
            ports: [new PortDef("out", new GridCoord3D(1, 0, 0), Direction3D.East, PortDirection.Output)]));
        catalog.RegisterRecipe(new RecipeDef("mine-ore", 1.0, "miner", null, new Dictionary<string, double> { ["ore"] = 1.0 }));

        var sz = new FixedAnchor("sell", "Sell", FixedAnchorKind.SellZone, new GridCoord3D(6, 0, 0), new GridCoord3D(2, 1, 2),
            FixedAnchor.CreateEdgePorts(new GridCoord3D(2, 1, 2), Direction3D.West, PortDirection.Input));
        var space = new BuildSpace([new BoundingBox3D(GridCoord3D.Zero, new GridCoord3D(12, 2, 8))], fixedAnchors: [sz]);
        var rules = new Grid2DRuleset();
        var optimizer = new PlotProfitOptimizer();

        // 1. Execucao normal registra log passo a passo
        using (var run = new OptimizationRunControl())
        using (OptimizationRunContext.Enter(run))
        {
            var report = optimizer.OptimizeForMaxProfit(catalog, new PlotProfitRequest(), space, rules);
            Assert.True(report.IsFeasible);
            var lines = run.SnapshotLines();
            Assert.Contains(lines, l => l.Contains("PROFIT_START"));
            Assert.Contains(lines, l => l.Contains("PLACE_START"));
            Assert.Contains(lines, l => l.Contains("ROUTE_START"));
            Assert.Contains(lines, l => l.Contains("OK ["));
        }

        // 2. Cancelamento interrompe imediatamente preservando log parcial
        using (var cancelledRun = new OptimizationRunControl())
        using (OptimizationRunContext.Enter(cancelledRun))
        {
            cancelledRun.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                optimizer.OptimizeForMaxProfit(catalog, new PlotProfitRequest(), space, rules));
            Assert.Contains(cancelledRun.SnapshotLines(), l => l.Contains("CANCEL_REQUESTED"));
        }
    }
}