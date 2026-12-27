namespace Whiskers.Models;

public class ServerSystemInfo
{
    public string ServerId { get; set; } = "local";
    public string ServerName { get; set; } = "Local";

    // OS Info
    public string OperatingSystem { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public string KernelVersion { get; set; } = "";
    public string Architecture { get; set; } = "";

    // Resources
    public int CpuCount { get; set; }
    public long MemoryTotalBytes { get; set; }
    public long MemoryUsedBytes { get; set; }
    public double MemoryUsedPercent => MemoryTotalBytes > 0 ? (double)MemoryUsedBytes / MemoryTotalBytes * 100 : 0;
    public double CpuUsagePercent { get; set; }

    /// <summary>Whether <see cref="CpuUsagePercent"/> and <see cref="MemoryUsedBytes"/> were measured. False when the
    /// host-load source had no complete answer (a container-stats sum with containers missing, a TSDB without data):
    /// both then read 0 and must be shown as unknown, never recorded or judged.</summary>
    public bool HostLoadKnown { get; set; } = true;

    // Docker Info
    public string DockerVersion { get; set; } = "";
    public int ContainersRunning { get; set; }
    public int ContainersStopped { get; set; }
    public int ContainersTotal { get; set; }
    public int ImagesCount { get; set; }

    // Network
    public string IpAddress { get; set; } = "";
    public List<string> ListeningPorts { get; set; } = new();

    // Status
    public bool IsReachable { get; set; }
    public string? Error { get; set; }

    /// <summary>The probe ran out of time in Whiskers' own queue (mostly waiting for a slot, not at the server). Not
    /// reachable as far as this reading goes (nothing was read), but no evidence about the server either — a view
    /// keeps what it last knew instead of calling the server unreachable. On a production host on 2026-12-01 the stats calls of
    /// twenty containers filled the queue, and the local host was shown as unreachable while Docker answered in 10 ms.</summary>
    public bool LostInOwnQueue { get; set; }
}
