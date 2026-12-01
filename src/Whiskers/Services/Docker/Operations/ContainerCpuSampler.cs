using System.Collections.Concurrent;

namespace Whiskers.Services.Docker.Operations;

/// <summary>
/// The CPU share of a container between two of Whiskers' own readings. Docker computes it itself only when asked
/// without <c>one-shot</c>, and then waits a full second per container to take its second sample (measured on
/// Badwolf on 2026-12-01: 1.016 s against 0.010 s with <c>one-shot</c>). With twenty containers on one host that
/// second filled the host's whole budget, and the host's own system-info probe queued behind it until it was shown
/// as unreachable. So the stats call is a one-shot reading, and the share is taken between this reading and the
/// previous one Whiskers made of the same container.
/// </summary>
internal sealed class ContainerCpuSampler
{
    /// <summary>Readings older than this are no baseline: the share over hours says little about the container now,
    /// and a container not asked about for that long is likely gone.</summary>
    internal static readonly TimeSpan MaxBaselineAge = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Reading> _last = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private int _calls;

    public ContainerCpuSampler(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    private readonly record struct Reading(long ContainerUsage, long SystemUsage, DateTimeOffset At);

    /// <summary>The CPU share in percent of all online CPUs' worth (100 = one CPU busy), or <c>null</c> when there is
    /// no usable previous reading: the first one, one older than <see cref="MaxBaselineAge"/>, or counters that went
    /// backwards (the container restarted). The reading always becomes the baseline for the next call.</summary>
    public double? Percent(string key, long containerUsage, long systemUsage, int onlineCpus)
    {
        var now = _time.GetUtcNow();
        var current = new Reading(containerUsage, systemUsage, now);
        double? share = null;
        if (_last.TryGetValue(key, out var previous) && now - previous.At <= MaxBaselineAge)
        {
            var containerDelta = containerUsage - previous.ContainerUsage;
            var systemDelta = systemUsage - previous.SystemUsage;
            if (containerDelta >= 0 && systemDelta > 0)
                share = (double)containerDelta / systemDelta * Math.Max(onlineCpus, 1) * 100.0;
        }
        _last[key] = current;
        if (Interlocked.Increment(ref _calls) % 256 == 0) Prune(now);
        return share;
    }

    /// <summary>How many baselines are kept (tests).</summary>
    internal int Count => _last.Count;

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, reading) in _last)
            if (now - reading.At > MaxBaselineAge)
                _last.TryRemove(new KeyValuePair<string, Reading>(key, reading));
    }
}
