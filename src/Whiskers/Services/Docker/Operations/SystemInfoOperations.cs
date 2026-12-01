using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Caching.Memory;
using Whiskers.Models;
using Whiskers.Services.ServerConfig;
using Whiskers.Services.Metrics;

namespace Whiskers.Services.Docker.Operations;

/// <summary>
/// Server system info and host resource usage (reachability, CPU/memory, Docker counts) for the
/// <see cref="DockerService"/> facade.
/// </summary>
internal sealed class SystemInfoOperations
{
    private readonly IDockerConnectionManager _connectionManager;
    private readonly IServerConfigService _serverConfigService;
    private readonly IPrometheusMetricsSource _prometheusMetrics;
    private readonly ContainerOperations _containerOperations;
    private readonly ILogger<DockerService> _logger;
    private readonly MemoryCache _statsCache;
    private readonly Observability.IFleetSnapshotCache _snapshots;

    public SystemInfoOperations(
        IDockerConnectionManager connectionManager,
        IServerConfigService serverConfigService,
        IPrometheusMetricsSource prometheusMetrics,
        ContainerOperations containerOperations,
        ILogger<DockerService> logger,
        MemoryCache statsCache,
        Observability.IFleetSnapshotCache snapshots)
    {
        _connectionManager = connectionManager;
        _serverConfigService = serverConfigService;
        _prometheusMetrics = prometheusMetrics;
        _containerOperations = containerOperations;
        _logger = logger;
        _statsCache = statsCache;
        _snapshots = snapshots;
    }

    public Task<ServerSystemInfo> GetServerSystemInfoAsync(string? serverId = null, CancellationToken ct = default) =>
        GetServerSystemInfoAsync(serverId, callerToken: ct, deadline: CancellationToken.None);

    /// <summary>R1-41 / INV-40: <paramref name="callerToken"/> is the caller stopping (a closed chat, a stopped trigger) —
    /// never held against the server, answered with its cancellation; <paramref name="deadline"/> is our own bound on
    /// the server (the fleet sweep's per-server timeout) — it expiring at the host counts against it, as R1-41 says.
    /// Both end the request.</summary>
    internal async Task<ServerSystemInfo> GetServerSystemInfoAsync(string? serverId, CancellationToken callerToken,
        CancellationToken deadline)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(callerToken, deadline);
        var ct = either.Token;
        var server = serverId != null
            ? _serverConfigService.GetServer(serverId)
            : _serverConfigService.GetDefaultServer();

        var info = new ServerSystemInfo
        {
            ServerId = server?.Id ?? "local",
            ServerName = server?.Name ?? "Local"
        };

        try
        {
            // Probe reachability through the retrying executor so a tunnel that died between polls
            // is rebuilt on this very call instead of reporting the server as unreachable.
            var (sysInfo, version) = await _connectionManager.ExecuteAsync(serverId, async c =>
                (await c.System.GetSystemInfoAsync(ct), await c.System.GetVersionAsync(ct)), callerToken: callerToken, deadline: deadline);

            info.OperatingSystem = sysInfo.OperatingSystem ?? "";
            info.OsVersion = sysInfo.OSVersion ?? "";
            info.KernelVersion = sysInfo.KernelVersion ?? "";
            info.Architecture = sysInfo.Architecture ?? "";
            info.CpuCount = (int)sysInfo.NCPU;
            info.MemoryTotalBytes = sysInfo.MemTotal;
            info.DockerVersion = version.Version ?? "";
            info.ContainersRunning = (int)sysInfo.ContainersRunning;
            info.ContainersStopped = (int)sysInfo.ContainersStopped;
            info.ContainersTotal = (int)sysInfo.Containers;
            info.ImagesCount = (int)sysInfo.Images;
            info.IsReachable = true;

            // Host CPU/memory usage. For Prometheus-configured servers, read from the TSDB
            // (node_exporter) so we don't spawn an SSH /proc-exec — OS/version/counts above still
            // come from the Docker API. Other servers use the Docker exec, with a container-stats
            // aggregate as fallback.
            if (server?.MetricsSource == MetricsSourceKind.Prometheus)
            {
                var p = await _prometheusMetrics.GetServerSystemInfoAsync(server.Id);
                if (p is { IsReachable: true })
                {
                    info.CpuUsagePercent = p.CpuUsagePercent;
                    info.MemoryUsedBytes = p.MemoryUsedBytes;
                }
                // If the TSDB has no data yet, the load is unknown rather than falling back to an SSH exec — that
                // fallback would defeat the purpose of moving off SSH. Unknown, not 0: nobody measured a 0.
                else
                    info.HostLoadKnown = false;
            }
            else
            {
                try
                {
                    // Plan-0001 WP6.3: under the budget. This runs once per server on every metrics cycle,
                    // so it is exactly the kind of steady background traffic the cap exists for — and it was
                    // taking a bare client, invisible to both the cap and the circuit breaker.
                    var (hostCpu, hostMem) = await _connectionManager.ExecuteGuardedAsync(
                        serverId, c => GetHostResourceUsageAsync(c, serverId),
                        singleFlightKey: $"hostres:{serverId}", callerToken: callerToken, deadline: deadline);
                    info.CpuUsagePercent = hostCpu;
                    info.MemoryUsedBytes = hostMem;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !(callerToken.IsCancellationRequested || deadline.IsCancellationRequested))
                {
                    // Fallback: aggregate from running containers (cached stats)
                    var containers = await _connectionManager.ExecuteGuardedAsync(
                        serverId,
                        c => c.Containers.ListContainersAsync(new ContainersListParameters { All = false }),
                        singleFlightKey: $"sysinfo-list:{serverId}", callerToken: callerToken, deadline: deadline);
                    // The server's deadline reaches every stats read, so this fallback cannot outlast it.
                    var readings = await Task.WhenAll(containers.Select(c =>
                        _containerOperations.GetContainerStatsAsync(c.ID, serverId, deadline)));
                    ApplyContainerSum(info, readings);
                }
            }

            // IP address from Docker info
            if (server?.ConnectionType == ConnectionType.SSH)
                info.IpAddress = server.SshHost ?? "";
            else if (server?.ConnectionType == ConnectionType.TCP)
                info.IpAddress = server.TcpHost ?? "";
            else
                info.IpAddress = sysInfo.Name ?? "localhost";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !(callerToken.IsCancellationRequested || deadline.IsCancellationRequested))
        {
            // A caller that stopped is not an unreachable server (INV-40): its cancellation goes back to it.
            info.IsReachable = false;
            info.Error = ex.Message;
            info.LostInOwnQueue = IsLostInOwnQueue(ex);
            if (info.LostInOwnQueue)
                _logger.LogWarning("System info for server {ServerId} ran out of time in Whiskers' own queue — no reading " +
                                   "this time, the server is not judged ({Reason})", serverId, ex.Message);
            else
                _logger.LogWarning(ex, "Failed to get system info for server {ServerId}", serverId);
        }

        return info;
    }

    /// <summary>The host load as the sum of its running containers' readings. A sum with a container missing (no reading)
    /// is no host load — it is unknown (<see cref="ServerSystemInfo.HostLoadKnown"/>), not the smaller number.</summary>
    internal static void ApplyContainerSum(ServerSystemInfo info, IReadOnlyCollection<ContainerStats?> readings)
    {
        if (readings.Any(r => r is null))
        {
            info.HostLoadKnown = false;
            info.CpuUsagePercent = 0;
            info.MemoryUsedBytes = 0;
            return;
        }
        info.MemoryUsedBytes = readings.Sum(r => r!.MemoryUsageBytes);
        info.CpuUsagePercent = Math.Round(readings.Sum(r => r!.CpuPercent), 2);
    }

    /// <summary>True when the failure is a call whose deadline ran out mostly in Whiskers' own budget queue (the
    /// budget's <see cref="Budget.BudgetSaturatedException"/>: "the queue ran out the clock, not the server").</summary>
    internal static bool IsLostInOwnQueue(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is Budget.BudgetSaturatedException) return true;
        return false;
    }

    public async Task<Dictionary<string, ServerSystemInfo>> GetAllServerSystemInfoAsync()
    {
        // Kubernetes servers are handled by the workload seam, not the Docker system-info probe.
        var servers = _serverConfigService.GetEnabledServers()
            .Where(s => s.ConnectionType != ConnectionType.Kubernetes).ToList();
        // Bound each server's reachability probe so one dead host (whose retrying executor can take up
        // to ~60s) can't stall the whole dashboard load — it's marked unreachable after 8s instead.
        var perServerTimeout = TimeSpan.FromSeconds(8);

        // Every probe feeds the cache, whichever loop or page asked for it. The background loops sweep the
        // fleet every 30 seconds anyway, so by the time somebody opens a page the answer is already here —
        // the dashboard used to ask again from scratch and show two seconds of "nicht erreichbar" while it
        // waited for what the building already knew.
        void Remember(string id, ServerSystemInfo info)
        {
            if (info.IsReachable) _snapshots.Put(id, info);
        }

        var tasks = servers.Select(async s =>
        {
            // Cancel rather than abandon — see ContainerOperations.ListAllContainersDetailedAsync.
            using var timeout = new CancellationTokenSource(perServerTimeout);
            try
            {
                // Our own bound on the server, not a caller stopping: it counts against a host that hangs (R1-41).
                var probed = await GetServerSystemInfoAsync(s.Id, callerToken: CancellationToken.None, deadline: timeout.Token);
                Remember(s.Id, probed);
                return (s.Id, info: probed);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                _logger.LogWarning("System info for server {ServerName} aborted after {Timeout}s — marking unreachable (degraded view).",
                    s.Name, perServerTimeout.TotalSeconds);
                return (s.Id, info: new ServerSystemInfo
                {
                    ServerId = s.Id,
                    ServerName = s.Name,
                    IsReachable = false,
                    Error = $"Timed out after {perServerTimeout.TotalSeconds:0}s"
                });
            }
        });

        var results = await Task.WhenAll(tasks);
        return results.ToDictionary(r => r.Id, r => r.info);
    }

    /// <summary>
    /// Read real host CPU and memory usage via a short-lived alpine container
    /// that reads /proc/stat and /proc/meminfo from the host PID namespace.
    /// For local: reads directly from host /proc mounted into the container.
    /// </summary>
    private async Task<(double cpuPercent, long memUsedBytes)> GetHostResourceUsageAsync(
        DockerClient client, string? serverId)
    {
        var cacheKey = $"hostres:{serverId ?? "local"}";
        if (_statsCache.TryGetValue(cacheKey, out (double cpu, long mem) cachedRes))
            return cachedRes;

        // Try to exec into the Whiskers container itself (which has /proc/1/root access)
        // Simpler approach: read from the host /proc mount
        try
        {
            // For local server, the host's /proc is at /host_proc (we'll mount it)
            // For remote servers, we need a different approach
            var containers = await client.Containers.ListContainersAsync(
                new ContainersListParameters { All = false, Limit = 1 });

            if (!containers.Any())
                throw new InvalidOperationException("No running containers");

            var containerId = containers.First().ID;
            var execParams = new ContainerExecCreateParameters
            {
                Cmd = new[] { "sh", "-c",
                    "head -1 /proc/stat && head -3 /proc/meminfo && sleep 0.3 && head -1 /proc/stat" },
                AttachStdout = true,
                AttachStderr = true
            };

            var exec = await client.Exec.ExecCreateContainerAsync(containerId, execParams);
            using var stream = await client.Exec.StartAndAttachContainerExecAsync(exec.ID, false);
            var (stdout, stderr) = await stream.ReadOutputToEndAsync(CancellationToken.None);

            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 4)
                throw new InvalidOperationException("Unexpected /proc output");

            // Parse CPU: "cpu  user nice system idle iowait irq softirq steal"
            var cpu1 = ParseCpuLine(lines[0]);
            var cpu2 = ParseCpuLine(lines[^1]); // last line = second sample

            var totalDelta = cpu2.total - cpu1.total;
            var idleDelta = cpu2.idle - cpu1.idle;
            var cpuPercent = totalDelta > 0 ? Math.Round((1.0 - (double)idleDelta / totalDelta) * 100, 1) : 0;

            // Parse Memory: MemTotal, MemFree, MemAvailable
            long memTotal = 0, memAvailable = 0;
            foreach (var line in lines.Skip(1).Take(3))
            {
                if (line.StartsWith("MemTotal:"))
                    memTotal = ParseMemLine(line);
                else if (line.StartsWith("MemAvailable:"))
                    memAvailable = ParseMemLine(line);
            }
            var memUsed = memTotal - memAvailable;

            var result = (cpuPercent, memUsed);
            _statsCache.Set(cacheKey, result, TimeSpan.FromSeconds(5));
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read host /proc, falling back to container stats");
            throw;
        }
    }

    private static (long total, long idle) ParseCpuLine(string line)
    {
        // "cpu  3357 0 4313 1362393 ..."
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "cpu")
            return (0, 0);

        var values = parts.Skip(1).Select(long.Parse).ToArray();
        var total = values.Sum();
        var idle = values.Length > 3 ? values[3] : 0; // idle is 4th field
        if (values.Length > 4) idle += values[4]; // add iowait
        return (total, idle);
    }

    private static long ParseMemLine(string line)
    {
        // "MemTotal:       64345678 kB"
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
            return kb * 1024; // convert kB to bytes
        return 0;
    }
}
