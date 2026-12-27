namespace Whiskers.Models.Cve;

/// <summary>Aggregated counts for one target (server-OS or a single container).</summary>
public class CveSummary
{
    public string ServerId { get; set; } = "local";
    public CveSource Source { get; set; }
    public string? ContainerId { get; set; }
    public string? ContainerName { get; set; }

    /// <summary>Targets (host OS and containers) with a stored scan result. Zero means nothing was ever scanned, so a
    /// <see cref="TotalCount"/> of zero then says nothing about the server.</summary>
    public int TargetCount { get; set; }

    /// <summary>Targets whose last scan failed. Their missing findings mean "unknown", not "clean".</summary>
    public int FailedTargetCount { get; set; }

    public int TotalCount { get; set; }
    public int CriticalCount { get; set; }
    public int HighCount { get; set; }
    public int MediumCount { get; set; }
    public int LowCount { get; set; }

    public DateTime LastScannedAt { get; set; }
    public string? Error { get; set; }
}
