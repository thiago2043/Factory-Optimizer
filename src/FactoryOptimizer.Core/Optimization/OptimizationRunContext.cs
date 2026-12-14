using System.Diagnostics;
using System.Threading;

namespace FactoryOptimizer.Core.Optimization;

public enum CpuScheduleMode
{
    Auto = 0,
    Eco = 1,
    Balanced = 2,
    Max = 3
}

public sealed class OptimizationRunControl : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _sync = new();
    private readonly List<string> _lines = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private string _phase = "Iniciando…";
    private int _version;

    private CpuScheduleMode _cpuMode = CpuScheduleMode.Auto;
    private int _maxWorkerThreads = System.Math.Clamp(Environment.ProcessorCount, 1, 16);
    private long _maxMemoryBytes = 0; // 0 = sem limite manual de RAM
    private bool _appHasFocus = true;
    private int _activeWorkers;
    private long _lastGcTicks;
    private static long _cachedMemBytes;
    private static long _cachedMemTicks;

    public CancellationToken Token => _cts.Token;
    public bool IsCancellationRequested => _cts.IsCancellationRequested;
    public TimeSpan Elapsed => _stopwatch.Elapsed;
    public int ProcessorCount => System.Math.Max(1, Environment.ProcessorCount);

    public string CurrentPhase
    {
        get { lock (_sync) return _phase; }
    }

    public int Version
    {
        get { lock (_sync) return _version; }
    }

    public int ActiveWorkers
    {
        get { lock (_sync) return _activeWorkers; }
    }

    public void ConfigureResources(CpuScheduleMode mode, int requestedThreads, long maxMemoryBytes, bool appHasFocus)
    {
        int clampedThreads = System.Math.Clamp(requestedThreads, 1, ProcessorCount);
        long clampedMem = System.Math.Max(0L, maxMemoryBytes);
        bool changed = false;

        lock (_sync)
        {
            if (_cpuMode != mode || _maxWorkerThreads != clampedThreads || _maxMemoryBytes != clampedMem || _appHasFocus != appHasFocus)
            {
                _cpuMode = mode;
                _maxWorkerThreads = clampedThreads;
                _maxMemoryBytes = clampedMem;
                _appHasFocus = appHasFocus;
                changed = true;
            }
        }

        if (changed)
            Log($"RES_CONFIG mode={mode} threads={clampedThreads}/{ProcessorCount} ramCap={(clampedMem > 0 ? $"{clampedMem / (1024 * 1024)}MB" : "inf")} focus={appHasFocus}");
    }

    public int GetEffectiveWorkerTarget()
    {
        int baseThreads;
        CpuScheduleMode mode;
        bool focused;
        long memCap;

        lock (_sync)
        {
            baseThreads = _maxWorkerThreads;
            mode = _cpuMode;
            focused = _appHasFocus;
            memCap = _maxMemoryBytes;
        }

        int target = mode switch
        {
            CpuScheduleMode.Eco => 1,
            CpuScheduleMode.Balanced => System.Math.Max(1, baseThreads / 2),
            CpuScheduleMode.Max => baseThreads,
            _ => focused
                ? System.Math.Max(1, (baseThreads * 3) / 4)
                : System.Math.Max(1, baseThreads / 3)
        };

        if (memCap > 0 && GetCurrentMemoryBytes() >= memCap)
            target = 1;

        return System.Math.Clamp(target, 1, ProcessorCount);
    }

    public ThreadPriority GetTargetThreadPriority()
    {
        lock (_sync)
        {
            return _cpuMode switch
            {
                CpuScheduleMode.Max => ThreadPriority.Normal,
                CpuScheduleMode.Balanced => ThreadPriority.BelowNormal,
                CpuScheduleMode.Eco => ThreadPriority.Lowest,
                _ => _appHasFocus ? ThreadPriority.BelowNormal : ThreadPriority.Lowest
            };
        }
    }

    public static long GetCurrentMemoryBytes(bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _cachedMemTicks);
        if (!forceRefresh && last > 0 && now - last < 250)
            return Interlocked.Read(ref _cachedMemBytes);

        long gcMem = GC.GetTotalMemory(forceFullCollection: false);
        long measured = gcMem;
        try
        {
            using var proc = Process.GetCurrentProcess();
            measured = System.Math.Max(gcMem, proc.WorkingSet64);
        }
        catch
        {
            measured = gcMem;
        }

        Interlocked.Exchange(ref _cachedMemBytes, measured);
        Interlocked.Exchange(ref _cachedMemTicks, now);
        return measured;
    }

    public void EnforceResourceGuard(bool allowGc = true)
    {
        Token.ThrowIfCancellationRequested();

        var desiredPrio = GetTargetThreadPriority();
        if (Thread.CurrentThread.Priority != desiredPrio)
        {
            try { Thread.CurrentThread.Priority = desiredPrio; } catch { /* ignorado em ambientes restritos */ }
        }

        long memCap;
        CpuScheduleMode mode;
        bool focused;
        lock (_sync)
        {
            memCap = _maxMemoryBytes;
            mode = _cpuMode;
            focused = _appHasFocus;
        }

        if (memCap > 0 && GetCurrentMemoryBytes() > memCap)
        {
            if (allowGc)
            {
                long now = Environment.TickCount64;
                long lastGc = Interlocked.Read(ref _lastGcTicks);
                if (now - lastGc > 2500 && Interlocked.CompareExchange(ref _lastGcTicks, now, lastGc) == lastGc)
                {
                    Log($"RAM_GUARD trimming above {memCap / (1024 * 1024)}MB");
                    GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GetCurrentMemoryBytes(forceRefresh: true);
                }
            }
            Thread.Sleep(5);
        }

        bool throttle = mode == CpuScheduleMode.Eco || (mode == CpuScheduleMode.Auto && !focused);
        if (throttle)
            Thread.Sleep(1);
    }

    public void EnterWorkerSlot()
    {
        while (true)
        {
            Token.ThrowIfCancellationRequested();
            int allowed = GetEffectiveWorkerTarget();
            lock (_sync)
            {
                if (_activeWorkers < allowed)
                {
                    _activeWorkers++;
                    return;
                }
            }
            Thread.Sleep(15);
        }
    }

    public void ExitWorkerSlot()
    {
        lock (_sync)
        {
            if (_activeWorkers > 0) _activeWorkers--;
        }
    }

    /// <summary>Contabiliza a thread principal quando executa trabalho sequencial (evita exibir 0/N no HUD).</summary>
    public IDisposable TrackActiveWork()
    {
        lock (_sync) { _activeWorkers++; }
        return new ActiveWorkLease(this, 1);
    }

    /// <summary>Reserva slots extras livres sem bloquear (evita deadlock em paralelismo aninhado).</summary>
    public int AcquireExtraWorkerSlots(int maxDesired)
    {
        if (maxDesired <= 0) return 0;
        int allowed = GetEffectiveWorkerTarget();
        lock (_sync)
        {
            int free = System.Math.Max(0, allowed - _activeWorkers);
            int granted = System.Math.Min(maxDesired, free);
            _activeWorkers += granted;
            return granted;
        }
    }

    public void ReleaseExtraWorkerSlots(int count)
    {
        if (count <= 0) return;
        lock (_sync)
        {
            _activeWorkers = System.Math.Max(0, _activeWorkers - count);
        }
    }

    private sealed class ActiveWorkLease(OptimizationRunControl owner, int count) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseExtraWorkerSlots(count);
        }
    }

    public void Cancel()
    {
        if (!_cts.IsCancellationRequested)
        {
            Log("CANCEL_REQUESTED pelo usuário.");
            SetPhase("Cancelando cálculo…");
            _cts.Cancel();
        }
    }

    public void StopClock() => _stopwatch.Stop();

    public void SetPhase(string phase)
    {
        lock (_sync)
        {
            _phase = phase;
        }
    }

    public void Log(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var el = _stopwatch.Elapsed;
        string ts = $"{(int)el.TotalMinutes:00}:{el.Seconds:00}.{el.Milliseconds / 100}";
        lock (_sync)
        {
            _lines.Add($"[{ts}] {message}");
            _version++;
        }
    }

    public string BuildLogText(int? maxTailLines = null)
    {
        lock (_sync)
        {
            if (_lines.Count == 0) return string.Empty;
            if (maxTailLines is int cap && _lines.Count > cap)
                return string.Join(Environment.NewLine, _lines.Skip(_lines.Count - cap));
            return string.Join(Environment.NewLine, _lines);
        }
    }

    public IReadOnlyList<string> SnapshotLines()
    {
        lock (_sync) return _lines.ToArray();
    }

    public void Dispose()
    {
        _stopwatch.Stop();
        _cts.Dispose();
    }
}

public static class OptimizationRunContext
{
    private static readonly AsyncLocal<OptimizationRunControl?> CurrentStore = new();

    public static OptimizationRunControl? Current => CurrentStore.Value;

    public static IDisposable Enter(OptimizationRunControl control)
    {
        var previous = CurrentStore.Value;
        CurrentStore.Value = control;
        return new Scope(previous);
    }

    public static void ThrowIfCancellationRequested() =>
        CurrentStore.Value?.Token.ThrowIfCancellationRequested();

    public static void EnforceResourceGuard(bool allowGc = true) =>
        CurrentStore.Value?.EnforceResourceGuard(allowGc);

    public static void SetPhase(string phase) =>
        CurrentStore.Value?.SetPhase(phase);

    public static void Log(string message) =>
        CurrentStore.Value?.Log(message);

    private sealed class Scope(OptimizationRunControl? previous) : IDisposable
    {
        public void Dispose() => CurrentStore.Value = previous;
    }
}