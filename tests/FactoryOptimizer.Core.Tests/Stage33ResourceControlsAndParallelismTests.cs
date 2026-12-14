using FactoryOptimizer.Core.Optimization;
using Xunit;

namespace FactoryOptimizer.Core.Tests;

public sealed class Stage33ResourceControlsAndParallelismTests
{
    [Fact]
    public void ResourceControl_DynamicallyAdjustsWorkerTargetAndMemoryCap()
    {
        using var ctrl = new OptimizationRunControl();
        ctrl.ConfigureResources(CpuScheduleMode.Max, requestedThreads: 4, maxMemoryBytes: 0, appHasFocus: true);
        int maxWorkers = ctrl.GetEffectiveWorkerTarget();
        Assert.InRange(maxWorkers, 1, 4);

        ctrl.ConfigureResources(CpuScheduleMode.Eco, requestedThreads: 4, maxMemoryBytes: 0, appHasFocus: true);
        Assert.Equal(1, ctrl.GetEffectiveWorkerTarget());

        // Limite artificial de 1 byte ativa contencao de RAM e reduz workers para 1
        ctrl.ConfigureResources(CpuScheduleMode.Max, requestedThreads: 4, maxMemoryBytes: 1L, appHasFocus: true);
        Assert.Equal(1, ctrl.GetEffectiveWorkerTarget());
    }
}