using Microsoft.Extensions.Caching.Memory;
using Whiskers.Models;
using Whiskers.Services.Docker.Operations;
using Whiskers.Services.Metrics;
using Whiskers.Services.ServerConfig;

namespace Whiskers.Services.Docker;

/// <summary>
/// The main Docker operations surface, implemented as a thin facade that delegates to internal
/// collaborator classes in <c>Operations/</c> (containers, lifecycle/rollback, images, networks,
/// host shell, system info).
/// </summary>
public class DockerService : IDockerService
{
    private readonly ContainerOperations _containers;
    private readonly ContainerLifecycleOperations _lifecycle;
    private readonly ImageOperations _images;
    private readonly NetworkOperations _networks;
    private readonly HostShellOperations _hostShell;
    private readonly SystemInfoOperations _systemInfo;

    public DockerService(
        IDockerConnectionManager connectionManager,
        IServerConfigService serverConfigService,
        IPrometheusMetricsSource prometheusMetrics,
        Whiskers.Services.Observability.IFleetSnapshotCache snapshots,
        ILogger<DockerService> logger,
        // F8: optional last param (test seams unchanged) — registry credentials for authenticated
        // pulls of UI-managed private registries.
        Whiskers.Services.Registries.IRegistryConfigService? registryConfig = null,
        // Plan-0004 WP4: the API-latency probe. Optional and last, so the existing test seams that build
        // this facade by hand stay untouched; a null just means nothing is measured.
        Whiskers.Services.Observability.SelfMetrics.ISelfMetrics? selfMetrics = null)
    {
        // One shared cache across the collaborators (stats, host-shell sweep/image markers, host
        // resource usage) — same single MemoryCache instance the pre-split class used; the key
        // prefixes ("stats:", "hostshellsweep:", "hostshellimg:", "hostres:") keep entries apart.
        var statsCache = new MemoryCache(new MemoryCacheOptions());

        _containers = new ContainerOperations(connectionManager, serverConfigService, logger, statsCache,
            selfMetrics ?? new Whiskers.Services.Observability.SelfMetrics.SelfMetrics());
        _images = new ImageOperations(connectionManager, logger, registryConfig);
        _lifecycle = new ContainerLifecycleOperations(connectionManager, _images, logger);
        _networks = new NetworkOperations(connectionManager, serverConfigService);
        _hostShell = new HostShellOperations(connectionManager, statsCache, logger);
        _systemInfo = new SystemInfoOperations(connectionManager, serverConfigService, prometheusMetrics, _containers, logger, statsCache, snapshots);
    }

    // === Containers ===

    public Task<IList<ContainerInfo>> ListContainersAsync(bool all = true, string? serverId = null, CancellationToken ct = default)
        => _containers.ListContainersAsync(all, serverId, ct);

    public Task<IList<ContainerInfo>> ListAllContainersAsync(bool all = true)
        => _containers.ListAllContainersAsync(all);

    public Task<FleetContainerListing> ListAllContainersDetailedAsync(bool all = true)
        => _containers.ListAllContainersDetailedAsync(all);

    public Task<IList<ContainerInfo>> ListAllContainersAsync(bool all, CancellationToken ct)
        => _containers.ListAllContainersAsync(all, ct);

    public Task<FleetContainerListing> ListAllContainersDetailedAsync(bool all, CancellationToken ct)
        => _containers.ListAllContainersDetailedAsync(all, ct);

    public Task<(string State, int ExitCode, bool OomKilled)> InspectContainerStateAsync(string containerId, string? serverId, CancellationToken ct)
        => _containers.InspectContainerStateAsync(containerId, serverId, ct);

    public Task<string?> GetConfiguredImageAsync(string containerId, string? serverId, CancellationToken ct)
        => _containers.GetConfiguredImageAsync(containerId, serverId, ct);

    public Task<string?> GetImageDigestAsync(string imageRef, string? serverId, CancellationToken ct)
        => _images.GetImageDigestAsync(imageRef, serverId, ct);

    public Task<ImageUpdate.ImageContract?> GetImageContractAsync(string imageRef, string? serverId, CancellationToken ct)
        => _images.GetImageContractAsync(imageRef, serverId, ct);

    public Task<ContainerInfo?> GetContainerAsync(string id, string? serverId = null)
        => _containers.GetContainerAsync(id, serverId);

    public Task<ContainerStats?> GetContainerStatsAsync(string containerId, string? serverId = null)
        => _containers.GetContainerStatsAsync(containerId, serverId);

    public Task StartContainerAsync(string containerId, string? serverId = null)
        => _containers.StartContainerAsync(containerId, serverId);

    public Task StopContainerAsync(string containerId, string? serverId = null)
        => _containers.StopContainerAsync(containerId, serverId);

    public Task DisableRestartAsync(string containerId, string? serverId = null)
        => _containers.DisableRestartAsync(containerId, serverId);

    public Task RestartContainerAsync(string containerId, string? serverId = null)
        => _containers.RestartContainerAsync(containerId, serverId);

    public Task RemoveContainerAsync(string containerId, bool force = false, string? serverId = null)
        => _containers.RemoveContainerAsync(containerId, force, serverId);

    public Task<string> GetContainerLogsAsync(string containerId, int tailLines = 100, string? serverId = null, DateTime? since = null, CancellationToken ct = default)
        => _containers.GetContainerLogsAsync(containerId, tailLines, serverId, since, ct);

    public Task<string> GetContainerLogsAsync(string containerId, int tailLines, string? serverId, DateTime? since,
        CancellationToken deadline, CancellationToken callerToken)
        => _containers.GetContainerLogsAsync(containerId, tailLines, serverId, since, deadline, callerToken);

    public Task<(string State, int ExitCode, bool OomKilled)> InspectContainerStateAsync(string containerId, string? serverId = null)
        => _containers.InspectContainerStateAsync(containerId, serverId);

    public Task<ContainerLogConfiguration?> GetLogConfigurationAsync(string containerId, string? serverId = null)
        => _containers.GetLogConfigurationAsync(containerId, serverId);

    public Task<string?> GetConfiguredImageAsync(string containerId, string? serverId = null)
        => _containers.GetConfiguredImageAsync(containerId, serverId);

    public Task<List<KeyValuePair<string, string>>> GetContainerEnvAsync(string containerId, string? serverId = null)
        => _containers.GetContainerEnvAsync(containerId, serverId);

    public Task<List<KeyValuePair<string, string>>> GetContainerEnvAsync(string containerId, string? serverId, CancellationToken ct)
        => _containers.GetContainerEnvAsync(containerId, serverId, ct);

    // === Lifecycle (recreate + C12 update-rollback) ===

    public Task<string> RecreateContainerAsync(string containerId, string? serverId = null, IProgress<string>? progress = null, CancellationToken ct = default)
        => _lifecycle.RecreateContainerAsync(containerId, serverId, progress, ct);

    public Task<(string ImageId, string ConfigJson)> CaptureRollbackSnapshotAsync(string containerId, string? serverId = null)
        => _lifecycle.CaptureRollbackSnapshotAsync(containerId, serverId);

    public Task<string> RollbackContainerAsync(string containerName, string imageId, string configJson, string? serverId = null, IProgress<string>? progress = null)
        => _lifecycle.RollbackContainerAsync(containerName, imageId, configJson, serverId, progress);

    // === Images ===

    public Task PullImageAsync(string imageName, IProgress<string>? progress = null, string? serverId = null, CancellationToken ct = default)
        => _images.PullImageAsync(imageName, progress, serverId, ct);

    public Task<string?> GetImageDigestAsync(string imageRef, string? serverId = null)
        => _images.GetImageDigestAsync(imageRef, serverId);

    public Task<ImageUpdate.ImageContract?> GetImageContractAsync(string imageRef, string? serverId = null)
        => _images.GetImageContractAsync(imageRef, serverId);

    // === Networks ===

    public Task<IList<NetworkInfo>> ListNetworksAsync(string? serverId = null)
        => _networks.ListNetworksAsync(serverId);

    public Task<IList<NetworkInfo>> ListNetworksAsync(string? serverId, CancellationToken ct)
        => _networks.ListNetworksAsync(serverId, ct);

    public Task<string> CreateNetworkAsync(string name, string driver = "bridge", string? serverId = null)
    {
        // Contract 0021: a LAN driver creates exactly the network the open decision decided (name and driver), else
        // the call is refused before Docker is asked. Docker gets the driver as it was judged, trimmed.
        driver = Whiskers.Services.Mutations.LanDrivers.Normalize(driver);
        Whiskers.Services.Mutations.LanDrivers.EnsureLanDecided(serverId, name, driver);
        return _networks.CreateNetworkAsync(name, driver, serverId);
    }

    public Task RemoveNetworkAsync(string networkId, string? serverId = null)
        => _networks.RemoveNetworkAsync(networkId, serverId);

    public Task ConnectContainerToNetworkAsync(string networkId, string containerId, string? serverId = null)
        => _networks.ConnectContainerToNetworkAsync(networkId, containerId, serverId);

    public Task DisconnectContainerFromNetworkAsync(string networkId, string containerId, string? serverId = null)
        => _networks.DisconnectContainerFromNetworkAsync(networkId, containerId, serverId);

    // === Host shell ===

    public Task<(string Output, string Error, int ExitCode, bool OutputTruncated)> RunHostShellAsync(string command, string? serverId = null,
        TimeSpan? timeout = null, CancellationToken ct = default, int? maxOutputChars = null)
        => _hostShell.RunHostShellAsync(command, serverId, timeout, ct, maxOutputChars);

    // === System info ===

    public Task<ServerSystemInfo> GetServerSystemInfoAsync(string? serverId = null, CancellationToken ct = default)
        => _systemInfo.GetServerSystemInfoAsync(serverId, ct);

    public Task<Dictionary<string, ServerSystemInfo>> GetAllServerSystemInfoAsync()
        => _systemInfo.GetAllServerSystemInfoAsync();
}
