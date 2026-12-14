namespace VoltCurve.Core;

/// <summary>ETW provider that observed a frame present event.</summary>
public enum PresentSource
{
    Dxgi = 0,
    D3d9 = 1,
    DxgKrnl = 2,
}

/// <summary>
/// Computes real-time per-process FPS from frame-present timestamps while avoiding double counting across
/// overlapping graphics ETW providers (DXGI/D3D9 vs. DxgKrnl). Thread-safe.
/// </summary>
public sealed class FpsTracker
{
    private const double WindowSeconds = 1.0;
    private const double StaleProcessSeconds = 1.2;
    private const double EvictProcessSeconds = 10.0;
    private const int MaxSamplesPerSource = 512;

    private readonly Lock gate = new();
    private readonly Dictionary<uint, ProcessHistory> processes = [];
    private long lastCleanupTicks;

    /// <summary>Records one frame-present timestamp (QPC ticks) for <paramref name="processId"/>.</summary>
    public void RecordPresent(uint processId, PresentSource source, long timestampTicks, long frequency)
    {
        if (processId == 0 || frequency <= 0 || timestampTicks <= 0) return;

        lock (gate)
        {
            if (!processes.TryGetValue(processId, out var history))
            {
                history = new ProcessHistory();
                processes[processId] = history;
            }

            var queue = history.GetQueue(source);
            if (queue.Count >= MaxSamplesPerSource) queue.Dequeue();
            queue.Enqueue(timestampTicks);
            history.LastSeenTicks = Math.Max(history.LastSeenTicks, timestampTicks);

            if (timestampTicks - lastCleanupTicks > frequency * 5)
            {
                EvictStale(timestampTicks, frequency);
                lastCleanupTicks = timestampTicks;
            }
        }
    }

    /// <summary>
    /// Returns the measured FPS for <paramref name="processId"/> over the trailing 1 s window, or null when
    /// the process is idle (fewer than 2 presents in the window or no recent presents).
    /// </summary>
    public double? GetFps(uint processId, long nowTicks, long frequency)
    {
        if (processId == 0 || frequency <= 0) return null;

        lock (gate)
        {
            if (!processes.TryGetValue(processId, out var history)) return null;

            var windowTicks = (long)(WindowSeconds * frequency);
            var staleTicks = (long)(StaleProcessSeconds * frequency);
            var cutoff = nowTicks - windowTicks;

            // Prefer user-mode swapchain providers over DxgKrnl so DX9/DX11/DX12 frames are never counted twice;
            // Vulkan/OpenGL games that bypass DXGI/D3D9 automatically fall back to DxgKrnl.
            foreach (var source in PriorityOrder)
            {
                var queue = history.GetQueue(source);
                PruneOld(queue, cutoff);
                if (queue.Count < 2) continue;

                var first = queue.Peek();
                var last = LastOf(queue);
                if (nowTicks - last > staleTicks) continue;

                var spanTicks = last - first;
                if (spanTicks <= 0) continue;
                var fps = (queue.Count - 1) * (double)frequency / spanTicks;
                return Math.Clamp(fps, 1.0, 2000.0);
            }

            return null;
        }
    }

    /// <summary>Clears all recorded frame histories.</summary>
    public void Clear()
    {
        lock (gate)
        {
            processes.Clear();
        }
    }

    private static readonly PresentSource[] PriorityOrder = [PresentSource.Dxgi, PresentSource.D3d9, PresentSource.DxgKrnl];

    private static void PruneOld(Queue<long> queue, long cutoff)
    {
        while (queue.Count > 0 && queue.Peek() < cutoff) queue.Dequeue();
    }

    private static long LastOf(Queue<long> queue)
    {
        long last = 0;
        foreach (var item in queue) last = item;
        return last;
    }

    private void EvictStale(long nowTicks, long frequency)
    {
        var evictTicks = (long)(EvictProcessSeconds * frequency);
        List<uint>? toRemove = null;
        foreach (var (pid, history) in processes)
        {
            if (nowTicks - history.LastSeenTicks > evictTicks)
            {
                toRemove ??= [];
                toRemove.Add(pid);
            }
        }

        if (toRemove is null) return;
        foreach (var pid in toRemove) processes.Remove(pid);
    }

    private sealed class ProcessHistory
    {
        public Queue<long> Dxgi { get; } = new(64);
        public Queue<long> D3d9 { get; } = new(64);
        public Queue<long> DxgKrnl { get; } = new(64);
        public long LastSeenTicks { get; set; }

        public Queue<long> GetQueue(PresentSource source) => source switch
        {
            PresentSource.Dxgi => Dxgi,
            PresentSource.D3d9 => D3d9,
            _ => DxgKrnl,
        };
    }
}
