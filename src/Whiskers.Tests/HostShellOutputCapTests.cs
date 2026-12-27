using System.Buffers.Binary;
using System.Text;
using Docker.DotNet;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Whiskers.Models;
using Whiskers.Services.Docker.Operations;
using Whiskers.Services.Server;

namespace Whiskers.Tests;

/// <summary>The mTLS transport keeps a host command's output under the same cap as the local and the SSH one. It used to
/// collect the helper container's whole log in memory before anything looked at its size, so one talkative command could
/// end the process.</summary>
public sealed class HostShellOutputCapTests
{
    private const byte Stdout = 1;
    private const byte Stderr = 2;

    /// <summary>One frame of Docker's multiplexed log stream: the stream's number, three zero bytes, the length, the data.</summary>
    private static byte[] Frame(byte stream, byte[] payload)
    {
        var frame = new byte[8 + payload.Length];
        frame[0] = stream;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    private static byte[] Frame(byte stream, string text) => Frame(stream, Encoding.UTF8.GetBytes(text));

    private static Task<HostShellLogs> Read(Stream log, int cap) =>
        DockerClientHostShell.ReadCappedAsync(new MultiplexedStream(log, multiplexed: true), cap, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));

    private static Task<HostShellLogs> Read(int cap, params byte[][] frames) =>
        Read(new MemoryStream(frames.SelectMany(f => f).ToArray()), cap);

    [Fact]
    public async Task Output_within_the_cap_comes_back_whole_and_split_by_stream()
    {
        var logs = await Read(1_000, Frame(Stdout, "one\n"), Frame(Stderr, "warning\n"), Frame(Stdout, "two\n"));

        Assert.Equal(new HostShellLogs("one\ntwo\n", "warning\n", OutputTruncated: false), logs);
    }

    [Fact]
    public async Task A_character_split_over_two_frames_stays_one_character()
    {
        var bytes = Encoding.UTF8.GetBytes("Größe ✓\n");

        var logs = await Read(1_000, Frame(Stdout, bytes[..3]), Frame(Stdout, bytes[3..11]), Frame(Stdout, bytes[11..]));

        Assert.Equal("Größe ✓\n", logs.Output);
    }

    [Fact]
    public async Task Output_beyond_the_cap_is_cut_at_a_line_and_reported_as_cut()
    {
        var logs = await Read(10, Frame(Stdout, "first\nsecond\nthird\n"), Frame(Stderr, "warning\n"));

        Assert.True(logs.OutputTruncated);
        Assert.StartsWith("first\n", logs.Output);
        Assert.DoesNotContain("second", logs.Output);
        Assert.Equal("warning\n", logs.Error);   // what follows the cut output is still read
    }

    [Fact]
    public async Task A_huge_log_is_read_without_being_collected()
    {
        // 256 MB in 16 KB frames, made as they are read. The old reader held all of it (and its text) at once.
        const int cap = 100_000;
        var log = new RepeatedFrames(Frame(Stdout, string.Concat(Enumerable.Repeat(new string('x', 63) + "\n", 256))), 16 * 1024);

        var logs = await Read(log, cap);

        Assert.True(logs.OutputTruncated);
        Assert.InRange(logs.Output.Length, cap - 100, cap + 100);
        Assert.Equal(log.Length, log.Position);   // read to its end: standard error may still follow
    }

    [Fact]
    public async Task Standard_error_has_the_default_cap_whatever_the_caller_asked_for()
    {
        var line = new string('e', 1023) + "\n";
        var frames = Enumerable.Repeat(Frame(Stderr, string.Concat(Enumerable.Repeat(line, 64))), 40).ToArray();   // 2.5 MB

        var logs = await Read(10 * 1024 * 1024, [Frame(Stdout, "report\n"), .. frames]);

        Assert.InRange(logs.Error.Length, HostCommandExecutor.MaxOutputChars - 2_000, HostCommandExecutor.MaxOutputChars + 100);
        Assert.Equal("report\n", logs.Output);
        Assert.False(logs.OutputTruncated);   // the flag is about the output a caller parses
    }

    [Fact]
    public async Task A_download_that_breaks_off_is_an_error_not_a_short_output()
    {
        var log = new RepeatedFrames(Frame(Stdout, "half a document\n"), 3) { FailAtEnd = true };

        await Assert.ThrowsAsync<IOException>(() => Read(log, 1_000));
    }

    [Theory]
    [InlineData(null, HostCommandExecutor.MaxOutputChars)]
    [InlineData(0, HostCommandExecutor.MaxOutputChars)]
    [InlineData(5_000_000, 5_000_000)]
    public async Task The_host_shell_reads_the_logs_with_the_cap_of_the_call(int? asked, int used)
    {
        var docker = new RecordingShellDocker();
        var shell = new HostShellOperations(_ => Task.FromResult<IHostShellDocker>(docker), new MemoryCache(new MemoryCacheOptions()));

        var result = await shell.RunHostShellAsync("journalctl", "edge", TimeSpan.FromSeconds(30), maxOutputChars: asked);

        Assert.Equal(used, docker.Cap);
        Assert.Equal(("cut", "", 0, true), result);
    }

    [Fact]
    public async Task The_executor_passes_the_cap_on_and_reports_a_cut_output()
    {
        var server = new ServerConfig { Id = "edge", Name = "edge", ConnectionType = ConnectionType.TCP };
        var docker = new FakeDocker { HostShell = (_, _, _, _) => Task.FromResult(("cut", "", 0, true)) };
        var executor = new HostCommandExecutor(new FakeServerConfig(server), docker, NullLogger<HostCommandExecutor>.Instance);

        var raised = await executor.ExecuteAsync("edge", "trivy", maxOutputChars: 5_000_000);
        var normal = await executor.ExecuteAsync("edge", "journalctl");

        Assert.Equal([5_000_000, null], docker.HostShellCaps);
        Assert.True(raised.OutputTruncated);
        Assert.True(normal.OutputTruncated);
        Assert.Equal((0, "cut"), (raised.ExitCode, raised.Output));
    }

    /// <summary>The same frame <paramref name="count"/> times, without holding them.</summary>
    private sealed class RepeatedFrames(byte[] frame, int count) : Stream
    {
        private long _position;
        public bool FailAtEnd { get; init; }

        public override int Read(Span<byte> buffer)
        {
            if (_position == Length) return FailAtEnd ? throw new IOException("connection reset") : 0;
            var at = (int)(_position % frame.Length);
            var n = Math.Min(buffer.Length, frame.Length - at);
            frame.AsSpan(at, n).CopyTo(buffer);
            _position += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => (long)frame.Length * count;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingShellDocker : IHostShellDocker
    {
        public int Cap { get; private set; }

        public Task<bool> HasImageAsync(string image, CancellationToken ct) => Task.FromResult(true);
        public Task PullImageAsync(string repository, string tag, CancellationToken ct) => Task.CompletedTask;
        public Task<string> CreateAsync(global::Docker.DotNet.Models.CreateContainerParameters parameters, CancellationToken ct) => Task.FromResult("helper");
        public Task StartAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public Task<long> WaitAsync(string id, CancellationToken ct) => Task.FromResult(0L);
        public Task<HostShellLogs> ReadLogsAsync(string id, int maxOutputChars, CancellationToken ct)
        {
            Cap = maxOutputChars;
            return Task.FromResult(new HostShellLogs("cut", "", OutputTruncated: true));
        }
        public Task KillAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public Task RemoveAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<HostShellHelper>> ListHelpersAsync(string label, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<HostShellHelper>>([]);
    }
}
