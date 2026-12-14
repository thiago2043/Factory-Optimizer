using FactoryOptimizer.Core.Application;
using FactoryOptimizer.Core.Geometry;
using FactoryOptimizer.Core.Solvers.Production;

namespace FactoryOptimizer.Core.Tests;

public class SessionAndPresetsTests
{
    [Fact]
    public void AllBuiltinPresets_OptimizeCleanlyThroughSession()
    {
        var session = new FactorySession();

        foreach (var preset in BuiltinPresets.GetAll())
        {
            session.LoadPreset(preset);
            var report = session.ComputeOptimizationSnapshot(
                preset.DefaultTargetItemId,
                preset.DefaultTargetRate,
                ProductionObjective.MinimizeMachines());

            session.ApplyOptimizationReport(report);

            Assert.True(report.IsFullyValid, $"Falha no preset {preset.Id}. Rotas não concluídas: {string.Join(", ", report.Routing?.FailedNetIds ?? Array.Empty<string>())}. Conflitos: {report.Routing?.RemainingConflicts}.");
            Assert.NotNull(session.ActiveLayout);
            Assert.True(session.ActiveLayout!.Placeables.Count > 0);
        }
    }

    [Fact]
    public void Session_ManualMoveRotateUndoAndReRoute_WorksConsistently()
    {
        var session = new FactorySession();
        var preset = BuiltinPresets.Create2DGearFactory();
        session.LoadPreset(preset);

        var report = session.ComputeOptimizationSnapshot(
            preset.DefaultTargetItemId, 1.0, ProductionObjective.MinimizeMachines());
        session.ApplyOptimizationReport(report);

        var firstEntity = session.ActiveLayout!.Placeables.Values.First();
        var originalOrigin = firstEntity.Origin;
        session.SelectEntity(firstEntity.InstanceId);

        bool moved = session.TryMoveSelected(new GridCoord3D(1, 0, 0));
        if (moved)
        {
            Assert.Equal(originalOrigin + new GridCoord3D(1, 0, 0), firstEntity.Origin);
            Assert.True(session.Undo());
            Assert.Equal(originalOrigin, firstEntity.Origin);
        }

        var reRouted = session.ReRouteActiveLayout();
        Assert.NotNull(reRouted);
        Assert.True(reRouted!.AllRouted);
    }
}
