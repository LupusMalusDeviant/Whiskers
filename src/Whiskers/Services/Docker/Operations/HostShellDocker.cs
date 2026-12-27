using System.IO.Pipelines;
using Docker.DotNet;
using Docker.DotNet.Models;
using Whiskers.Services.Server;

namespace Whiskers.Services.Docker.Operations;

/// <summary>The Docker calls the SSH-free host shell makes, one per step (R1-57). <see cref="HostShellOperations"/> puts
/// each under the run's deadline; this seam keeps the deadline logic independent of the Docker client library and lets
/// tests stall any single step.</summary>
internal interface IHostShellDocker
{
    /// <summary>Whether <paramref name="image"/> is present on the host.</summary>
    Task<bool> HasImageAsync(string image, CancellationToken ct);
    Task PullImageAsync(string repository, string tag, CancellationToken ct);
    /// <summary>Creates the helper; returns its id.</summary>
    Task<string> CreateAsync(CreateContainerParameters parameters, CancellationToken ct);
    Task StartAsync(string id, CancellationToken ct);
    /// <summary>Waits for the helper to exit; returns its exit code.</summary>
    Task<long> WaitAsync(string id, CancellationToken ct);
    /// <summary>The helper's output, at most <paramref name="maxOutputChars"/> characters of standard output and the
    /// default cap of standard error in memory, however much the command wrote.</summary>
    Task<HostShellLogs> ReadLogsAsync(string id, int maxOutputChars, CancellationToken ct);
    Task KillAsync(string id, CancellationToken ct);
    /// <summary>Force-removes the helper (killing it if it runs). A helper that is already gone counts as removed.</summary>
    Task RemoveAsync(string id, CancellationToken ct);
    /// <summary>Every helper carrying <paramref name="label"/>=1, running or not.</summary>
    Task<IReadOnlyList<HostShellHelper>> ListHelpersAsync(string label, CancellationToken ct);
}

/// <summary>What the helper wrote. <paramref name="OutputTruncated"/>: standard output went past the cap and was cut.</summary>
internal sealed record HostShellLogs(string Output, string Error, bool OutputTruncated = false);

/// <summary>A helper container as the sweep sees it: when it was created, whether it still runs, and its labels.</summary>
internal sealed record HostShellHelper(string Id, DateTime Created, bool Running, IReadOnlyDictionary<string, string> Labels);

/// <summary>The production <see cref="IHostShellDocker"/>: a <see cref="DockerClient"/> from the connection manager.</summary>
internal sealed class DockerClientHostShell(DockerClient client) : IHostShellDocker
{
    public async Task<bool> HasImageAsync(string image, CancellationToken ct)
    {
        try
        {
            await client.Images.InspectImageAsync(image, ct);
            return true;
        }
        catch (DockerImageNotFoundException)
        {
            return false;
        }
    }

    public Task PullImageAsync(string repository, string tag, CancellationToken ct) =>
        client.Images.CreateImageAsync(new ImagesCreateParameters { FromImage = repository, Tag = tag },
            null, new Progress<JSONMessage>(), ct);

    public async Task<string> CreateAsync(CreateContainerParameters parameters, CancellationToken ct) =>
        (await client.Containers.CreateContainerAsync(parameters, ct)).ID;

    public Task StartAsync(string id, CancellationToken ct) =>
        client.Containers.StartContainerAsync(id, new ContainerStartParameters(), ct);

    public async Task<long> WaitAsync(string id, CancellationToken ct) =>
        (await client.Containers.WaitContainerAsync(id, ct)).StatusCode;

    public async Task<HostShellLogs> ReadLogsAsync(string id, int maxOutputChars, CancellationToken ct)
    {
        using var mux = await client.Containers.GetContainerLogsAsync(id, false,
            new ContainerLogsParameters { ShowStdout = true, ShowStderr = true }, ct);
        return await ReadCappedAsync(mux, maxOutputChars, ct);
    }

    /// <summary>Splits the log stream into its two outputs and reads both through the same capped reader as the local and
    /// the SSH transport (<see cref="HostCommandExecutor.ReadCappedAsync"/>). The pipes hold a few buffers each and make
    /// the download wait for the reader, so what is beyond the cap is dropped as it arrives, never collected.</summary>
    internal static async Task<HostShellLogs> ReadCappedAsync(MultiplexedStream mux, int maxOutputChars, CancellationToken ct)
    {
        var stdout = new Pipe();
        var stderr = new Pipe();
        var copy = CopyAsync();
        var output = ReadAsync(stdout.Reader, maxOutputChars);
        var error = ReadAsync(stderr.Reader, HostCommandExecutor.MaxOutputChars);
        await Task.WhenAll(copy, output, error);
        return new HostShellLogs((await output).Text, (await error).Text, (await output).Truncated);

        async Task CopyAsync()
        {
            Exception? failure = null;
            try
            {
                await mux.CopyOutputToAsync(Stream.Null, stdout.Writer.AsStream(leaveOpen: true),
                    stderr.Writer.AsStream(leaveOpen: true), ct);
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            finally
            {
                // A broken download reaches the readers as its error, never as the end of the output.
                await stdout.Writer.CompleteAsync(failure);
                await stderr.Writer.CompleteAsync(failure);
            }
        }

        async Task<(string Text, bool Truncated)> ReadAsync(PipeReader pipe, int cap)
        {
            using var reader = new StreamReader(pipe.AsStream());
            return await HostCommandExecutor.ReadCappedAsync(reader, cap, ct);
        }
    }

    public Task KillAsync(string id, CancellationToken ct) =>
        client.Containers.KillContainerAsync(id, new ContainerKillParameters(), ct);

    public async Task RemoveAsync(string id, CancellationToken ct)
    {
        try
        {
            await client.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true }, ct);
        }
        catch (DockerContainerNotFoundException)
        {
            // Already gone (an earlier attempt or the sweep got there first): that is what removing it was for.
        }
    }

    public async Task<IReadOnlyList<HostShellHelper>> ListHelpersAsync(string label, CancellationToken ct)
    {
        var list = await client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [$"{label}=1"] = true },
            }
        }, ct);
        return list.Select(c => new HostShellHelper(c.ID, c.Created,
                string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase),
                c.Labels is null ? new Dictionary<string, string>() : new Dictionary<string, string>(c.Labels)))
            .ToList();
    }
}
