using Whiskers.Services.Mutations;
using Whiskers.Models;

namespace Whiskers.Services.Docker;

/// <summary>Docker on the registered servers. An omitted <c>serverId</c> means the registry's configured default server: the
/// connection manager routes there (<c>DockerConnectionManager.GetClientAsync</c>), and the scope guard resolves it the same way.</summary>
[OmittedServer]
public interface IDockerService
{
    [Whiskers.Services.Mutations.InventoryLookup]
    Task<IList<ContainerInfo>> ListContainersAsync(bool all = true, string? serverId = null, CancellationToken ct = default);
    [Whiskers.Services.Mutations.InventoryLookup]
    Task<IList<ContainerInfo>> ListAllContainersAsync(bool all = true);

    /// <summary>R1-41: the fleet-wide list for a caller with a deadline or a stop of its own (the AutoPatch planning, the
    /// advisor chat): its cancellation reaches the per-server requests. The default only stops waiting.</summary>
    Task<IList<ContainerInfo>> ListAllContainersAsync(bool all, CancellationToken ct) => ListAllContainersAsync(all).WaitAsync(ct);

    /// <summary>Fleet-wide list PLUS which servers answered. Callers that keep per-server state across
    /// cycles need that distinction — an unreachable host and an empty host look identical in the plain
    /// list. See <see cref="FleetContainerListing"/>.</summary>
    Task<FleetContainerListing> ListAllContainersDetailedAsync(bool all = true);

    /// <summary>R1-41: <see cref="ListAllContainersDetailedAsync(bool)"/> for a loop that is stopped by the host: the
    /// cancellation reaches every per-server request and the waits for a client and a budget slot, a cancelled caller gets
    /// an <see cref="OperationCanceledException"/> (never a listing in which the stop looks like silent servers), and its
    /// cancellation is not held against a server. The default implementation only stops waiting; <c>DockerService</c>
    /// cancels the work itself.</summary>
    Task<FleetContainerListing> ListAllContainersDetailedAsync(bool all, CancellationToken ct)
        => ListAllContainersDetailedAsync(all).WaitAsync(ct);
    [Whiskers.Services.Mutations.InventoryLookup]
    Task<ContainerInfo?> GetContainerAsync(string id, string? serverId = null);
    Task<ContainerStats?> GetContainerStatsAsync(string containerId, string? serverId = null);

    /// <summary>INV-40: <see cref="GetContainerStatsAsync(string, string?)"/> for a caller that can be stopped (a read
    /// tool). The default only stops waiting; the stats request itself is bounded by its own five-second timeout.</summary>
    Task<ContainerStats?> GetContainerStatsAsync(string containerId, string? serverId, CancellationToken ct)
        => GetContainerStatsAsync(containerId, serverId).WaitAsync(ct);
    [MutatingOperation("container.start")]
    Task StartContainerAsync([MutationTarget] string containerId, string? serverId = null);
    [MutatingOperation("container.stop")]
    Task StopContainerAsync([MutationTarget] string containerId, string? serverId = null);
    [MutatingOperation("container.restart")]
    Task RestartContainerAsync([MutationTarget] string containerId, string? serverId = null);

    // Contract 0023 (batches): the gateway action's token. Each of these is one Docker API call, so the token is
    // observed once before it (the safe point) and the call then runs to its end: a start, stop or restart cancelled
    // half-way leaves the container in a state nobody chose.
    [MutatingOperation("container.start")]
    Task StartContainerAsync([MutationTarget] string containerId, string? serverId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return StartContainerAsync(containerId, serverId); }
    [MutatingOperation("container.stop")]
    Task StopContainerAsync([MutationTarget] string containerId, string? serverId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return StopContainerAsync(containerId, serverId); }
    [MutatingOperation("container.restart")]
    Task RestartContainerAsync([MutationTarget] string containerId, string? serverId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return RestartContainerAsync(containerId, serverId); }

    /// <summary>Contract 0006: <c>docker update --restart=no</c> — the first half of stopping a container whose exposure
    /// was not decided; composed only by the compose paths that may stop what their run created.</summary>
    [MutatingOperation("container.disable_restart")]
    Task DisableRestartAsync([MutationTarget] string containerId, string? serverId = null);
    [MutatingOperation("container.remove")]
    Task RemoveContainerAsync([MutationTarget] string containerId, bool force = false, string? serverId = null);
    /// <summary>Contract 0023: the remove with the action's token, observed once before the call (one Docker API call,
    /// run to its end).</summary>
    [MutatingOperation("container.remove")]
    Task RemoveContainerAsync([MutationTarget] string containerId, bool force, string? serverId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return RemoveContainerAsync(containerId, force, serverId); }
    Task<string> GetContainerLogsAsync(string containerId, int tailLines = 100, string? serverId = null, DateTime? since = null, CancellationToken ct = default);

    /// <summary>R1-41: the log read with a server <paramref name="deadline"/> (bounds the request and the waits for a client
    /// and a budget slot; an expiry at the host counts against the server) and the caller's own
    /// <paramref name="callerToken"/> (a loop's stop: ends the same waits, never held against the server). The default
    /// links both into the plain read's token; <c>DockerService</c> keeps them apart.</summary>
    async Task<string> GetContainerLogsAsync(string containerId, int tailLines, string? serverId, DateTime? since,
        CancellationToken deadline, CancellationToken callerToken)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(deadline, callerToken);
        return await GetContainerLogsAsync(containerId, tailLines, serverId, since, either.Token);
    }
    [MutatingOperation("image.pull")]
    Task PullImageAsync(string imageName, IProgress<string>? progress = null, string? serverId = null, CancellationToken ct = default);
    Task<(string State, int ExitCode, bool OomKilled)> InspectContainerStateAsync(string containerId, string? serverId = null);

    /// <summary>R1-41: <see cref="InspectContainerStateAsync(string, string?)"/> whose cancellation reaches the inspect
    /// and the wait for a budget slot and is not held against the server (the default only stops waiting).</summary>
    Task<(string State, int ExitCode, bool OomKilled)> InspectContainerStateAsync(string containerId, string? serverId, CancellationToken ct)
        => InspectContainerStateAsync(containerId, serverId).WaitAsync(ct);
    Task<ServerSystemInfo> GetServerSystemInfoAsync(string? serverId = null, CancellationToken ct = default);
    Task<Dictionary<string, ServerSystemInfo>> GetAllServerSystemInfoAsync();

    /// <summary>INV-40: the fleet-wide system info for a caller that can be stopped (a read tool): the caller is released
    /// at its cancellation. The fan-out keeps its own per-server bounds (the default only stops waiting).</summary>
    Task<Dictionary<string, ServerSystemInfo>> GetAllServerSystemInfoAsync(CancellationToken ct)
        => GetAllServerSystemInfoAsync().WaitAsync(ct);
    Task<string?> GetImageDigestAsync(string imageRef, string? serverId = null);

    /// <summary>R1-41: <see cref="GetImageDigestAsync(string, string?)"/> whose cancellation reaches the inspect and the
    /// wait for a budget slot; a cancelled caller gets the cancellation, not a null that reads as "no digest" (the default
    /// only stops waiting).</summary>
    Task<string?> GetImageDigestAsync(string imageRef, string? serverId, CancellationToken ct)
        => GetImageDigestAsync(imageRef, serverId).WaitAsync(ct);

    /// <summary>The image reference a container was created from (its <c>Config.Image</c>), or null when it
    /// cannot be inspected. Needed because a listing shows a bare image ID once the tag has moved on.</summary>
    Task<string?> GetConfiguredImageAsync(string containerId, string? serverId = null);

    /// <summary>R1-41: <see cref="GetConfiguredImageAsync(string, string?)"/> whose cancellation reaches the inspect; a
    /// cancelled caller gets the cancellation, not a null (the default only stops waiting).</summary>
    Task<string?> GetConfiguredImageAsync(string containerId, string? serverId, CancellationToken ct)
        => GetConfiguredImageAsync(containerId, serverId).WaitAsync(ct);

    /// <summary>What an image declares about how it runs — for measuring update risk before recreating
    /// anything (GAP-6). Null when the image cannot be inspected.</summary>
    Task<ImageUpdate.ImageContract?> GetImageContractAsync(string imageRef, string? serverId = null);

    /// <summary>R1-41: <see cref="GetImageContractAsync(string, string?)"/> for a caller that can be cancelled: the
    /// cancellation reaches the inspect and the wait for a budget slot, and is not held against the server (the default
    /// implementation only stops waiting). The inspect is not shared: a background caller whose identical inspect is already running gets <c>null</c> (the budget's
    /// single-flight drops the duplicate), an interactive caller runs its own.</summary>
    Task<ImageUpdate.ImageContract?> GetImageContractAsync(string imageRef, string? serverId, CancellationToken ct)
        => GetImageContractAsync(imageRef, serverId).WaitAsync(ct);
    [MutatingOperation("container.update")]
    /// <remarks>Cancellation (the caller, or the gateway's deadline) is honoured until the old container is stopped; from
    /// there the update completes or rolls back (1.0 review).</remarks>
    Task<string> RecreateContainerAsync([MutationTarget] string containerId, string? serverId = null, IProgress<string>? progress = null,
        CancellationToken ct = default);
    /// <summary>The container's log-driver configuration and log file path, or null when Docker reports
    /// none. Used by the log-hygiene inventory (Plan-0007 WP3).</summary>
    Task<ContainerLogConfiguration?> GetLogConfigurationAsync(string containerId, string? serverId = null);

    Task<List<KeyValuePair<string, string>>> GetContainerEnvAsync(string containerId, string? serverId = null);

    /// <summary>INV-40: <see cref="GetContainerEnvAsync(string, string?)"/> whose cancellation reaches the inspect (the
    /// default only stops waiting; <c>DockerService</c> cancels the request).</summary>
    Task<List<KeyValuePair<string, string>>> GetContainerEnvAsync(string containerId, string? serverId, CancellationToken ct)
        => GetContainerEnvAsync(containerId, serverId).WaitAsync(ct);

    // C12 update-rollback: capture the pre-update snapshot (old image ID + full container config as JSON) so a
    // failed update can be undone; RollbackContainerAsync recreates the container from that snapshot's old image.
    Task<(string ImageId, string ConfigJson)> CaptureRollbackSnapshotAsync(string containerId, string? serverId = null);
    [MutatingOperation("container.rollback")]
    Task<string> RollbackContainerAsync([MutationTarget] string containerName, string imageId, string configJson, string? serverId = null, IProgress<string>? progress = null);

    // Networks
    [Whiskers.Services.Mutations.InventoryLookup]
    Task<IList<NetworkInfo>> ListNetworksAsync(string? serverId = null);

    /// <summary>INV-40: <see cref="ListNetworksAsync(string?)"/> whose cancellation reaches the request (the default
    /// only stops waiting; <c>DockerService</c> cancels the request).</summary>
    Task<IList<NetworkInfo>> ListNetworksAsync(string? serverId, CancellationToken ct)
        => ListNetworksAsync(serverId).WaitAsync(ct);
    [MutatingOperation("network.create")]
    Task<string> CreateNetworkAsync(string name, string driver = "bridge", string? serverId = null);
    [MutatingOperation("network.remove")]
    Task RemoveNetworkAsync([MutationTarget] string networkId, string? serverId = null);
    // Contract 0023: the network create and remove with the action's token, observed once before the one Docker API
    // call, which then runs to its end.
    [MutatingOperation("network.create")]
    Task<string> CreateNetworkAsync(string name, string driver, string? serverId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return CreateNetworkAsync(name, driver, serverId); }
    [MutatingOperation("network.remove")]
    Task RemoveNetworkAsync([MutationTarget] string networkId, string? serverId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return RemoveNetworkAsync(networkId, serverId); }
    [MutatingOperation("network.connect")]
    Task ConnectContainerToNetworkAsync([MutationTarget] string networkId, string containerId, string? serverId = null);
    [MutatingOperation("network.disconnect")]
    Task DisconnectContainerFromNetworkAsync([MutationTarget] string networkId, string containerId, string? serverId = null);

    // Run a shell command on the HOST via a short-lived privileged nsenter container over the Docker
    // API. This is the SSH-free shell plane for TCP+mTLS servers — same effect as nsenter -t 1 locally,
    // but driven through the mTLS Docker connection instead of SSH. Standard output is kept up to maxOutputChars
    // characters (null: the executor's default cap); OutputTruncated says that it was cut.
    Task<(string Output, string Error, int ExitCode, bool OutputTruncated)> RunHostShellAsync(string command, string? serverId = null,
        TimeSpan? timeout = null, CancellationToken ct = default, int? maxOutputChars = null);
}
