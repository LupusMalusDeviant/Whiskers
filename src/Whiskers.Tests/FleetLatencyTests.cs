using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Whiskers.Configuration;
using Whiskers.Models;
using Whiskers.Services.Docker.Budget;
using Whiskers.Services.Docker.Operations;
using Whiskers.Services.Observability;

namespace Whiskers.Tests;

/// <summary>
/// The three slow paths found on Badwolf after the deploy of 2026-12-01: a fleet listing that waited 2 min 14 s for
/// one dead host although every server had 8 s (Docker.DotNet's TCP connect does not listen to its token), stats calls
/// that took a second each and filled the local host's budget, and the local host then shown as unreachable because
/// its system-info probe ran out of time in Whiskers' own queue.
/// </summary>
public class FleetLatencyTests
{
    // ---- 1. A deadline ends the wait even for an operation that ignores its token ----

    private static ServerBudget Budget(int background = 8, int interactive = 4) =>
        new(new StaticOptionsMonitor<ServerBudgetSettings>(new ServerBudgetSettings
        {
            BackgroundConcurrency = background, InteractiveConcurrency = interactive,
        }), NullLogger<ServerBudget>.Instance);

    [Fact]
    public async Task A_deadline_ends_the_wait_for_an_operation_deaf_to_its_token_and_the_slot_stays_taken_until_it_ends()
    {
        var budget = Budget(interactive: 1);
        var deaf = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var started = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            budget.RunAsync("dead-host", () => deaf.Task, deadline: deadline.Token));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"waited {started.Elapsed} for a deaf operation");

        // The abandoned request still runs: its slot is not handed to the next caller.
        Assert.Equal(1, budget.Snapshot("dead-host").InteractiveInFlight);
        using var second = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<BudgetSaturatedException>(() =>
            budget.RunAsync("dead-host", () => Task.FromResult(1), deadline: second.Token));

        // Once it ends, the slot is free again.
        deaf.SetException(new System.Net.Sockets.SocketException(110));
        await WaitUntil(() => budget.Snapshot("dead-host").InteractiveInFlight == 0);
        Assert.Equal(2, await budget.RunAsync("dead-host", () => Task.FromResult(2)));
    }

    [Fact]
    public async Task Without_a_deadline_the_budget_still_waits_for_the_operation()
    {
        var budget = Budget();
        var op = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = budget.RunAsync("host", () => op.Task);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        op.SetResult(7);
        Assert.Equal(7, await run);
        Assert.Equal(0, budget.Snapshot("host").InteractiveInFlight);
    }

    private static readonly ServerConfig HostA = new()
    {
        Id = "host-a", Name = "Host-A", IsDefault = true, Enabled = true, ConnectionType = ConnectionType.Local,
    };

    [Fact]
    public async Task A_fleet_listing_returns_after_the_per_server_timeout_when_the_connect_ignores_its_token()
    {
        // The request is "sent" and never answers, and it does not listen to the deadline either — what Docker.DotNet's
        // connect does against a host that drops packets.
        var never = new TaskCompletionSource();
        var servers = new FakeServerConfig(HostA);
        var settings = new StaticOptionsMonitor<ServerBudgetSettings>(new ServerBudgetSettings());
        var budget = new ServerBudget(settings, NullLogger<ServerBudget>.Instance);
        var circuit = new ServerCircuitBreaker(settings, new ServiceCollection().BuildServiceProvider(),
            NullLogger<ServerCircuitBreaker>.Instance);
        var suspension = new LoopSuspensionService(new FakeNotifications(), servers,
            NullLogger<LoopSuspensionService>.Instance, new NoOutcomes());
        var docker = new Whiskers.Services.Docker.DockerConnectionManager(servers, sshTunnelManager: null!, budget, circuit,
            suspension, NullLogger<Whiskers.Services.Docker.DockerConnectionManager>.Instance)
        {
            ClientSourceForTests = _ => Task.FromResult<Docker.DotNet.DockerClient>(null!),
            SentRequestForTests = _ => never.Task,   // deaf to the deadline it is handed
        };
        var operations = new ContainerOperations(docker, servers, NullLogger<Whiskers.Services.Docker.DockerService>.Instance,
            new MemoryCache(new MemoryCacheOptions()), new Whiskers.Services.Observability.SelfMetrics.SelfMetrics())
        {
            PerServerTimeout = TimeSpan.FromMilliseconds(300),
        };

        var listing = operations.ListAllContainersDetailedAsync(all: true, CancellationToken.None);
        var finished = await Task.WhenAny(listing, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(listing, finished);
        var failure = Assert.Single((await listing).FailedServers);
        Assert.Equal("host-a", failure.ServerId);
        Assert.False(failure.NotAsked);   // it was sent: the deadline at the host counts against it
        never.SetResult();
    }

    // ---- 2. Stats: one reading at once, the CPU share between Whiskers' own readings ----

    [Fact]
    public void The_stats_call_asks_for_one_reading_at_once()
    {
        // Without one-shot the daemon waits a second per container for a second sample (1.016 s against 0.010 s).
        Assert.False(ContainerOperations.StatsParameters.Stream);
        Assert.True(ContainerOperations.StatsParameters.OneShot);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void The_cpu_share_is_taken_between_two_readings_and_unknown_without_a_previous_one()
    {
        var clock = new ManualClock();
        var sampler = new ContainerCpuSampler(clock);

        Assert.Null(sampler.Percent("local:c1", containerUsage: 1_000, systemUsage: 10_000, onlineCpus: 4));
        clock.Now += TimeSpan.FromSeconds(5);
        // 500 of 2,000 system ticks on 4 CPUs = one CPU busy.
        Assert.Equal(100.0, sampler.Percent("local:c1", 1_500, 12_000, 4)!.Value, precision: 6);
        // Another container has its own baseline.
        Assert.Null(sampler.Percent("local:c2", 1_500, 12_000, 4));
    }

    [Fact]
    public void A_restarted_container_or_an_old_baseline_gives_no_share_until_the_next_reading()
    {
        var clock = new ManualClock();
        var sampler = new ContainerCpuSampler(clock);
        sampler.Percent("k", 5_000, 50_000, 2);

        clock.Now += TimeSpan.FromSeconds(5);
        Assert.Null(sampler.Percent("k", 100, 51_000, 2));          // counters went backwards: restarted
        clock.Now += TimeSpan.FromSeconds(5);
        Assert.Equal(10.0, sampler.Percent("k", 200, 53_000, 2)!.Value, precision: 6);

        clock.Now += ContainerCpuSampler.MaxBaselineAge + TimeSpan.FromSeconds(1);
        Assert.Null(sampler.Percent("k", 300, 60_000, 2));          // baseline too old
    }

    [Fact]
    public void Old_baselines_are_dropped()
    {
        var clock = new ManualClock();
        var sampler = new ContainerCpuSampler(clock);
        for (var i = 0; i < 100; i++) sampler.Percent($"gone-{i}", 1, 1, 1);
        clock.Now += ContainerCpuSampler.MaxBaselineAge + TimeSpan.FromSeconds(1);
        for (var i = 0; i < 256; i++) sampler.Percent("alive", i, i + 1, 1);
        Assert.Equal(1, sampler.Count);
    }

    // ---- 3. A probe lost in Whiskers' own queue is no verdict on the server ----

    [Fact]
    public void A_saturated_budget_is_recognised_as_lost_in_the_own_queue_and_a_real_failure_is_not()
    {
        var saturated = new BudgetSaturatedException("local", TimeSpan.FromSeconds(5), TimeSpan.Zero,
            new OperationCanceledException());
        Assert.True(SystemInfoOperations.IsLostInOwnQueue(saturated));
        Assert.True(SystemInfoOperations.IsLostInOwnQueue(new InvalidOperationException("wrapped", saturated)));
        Assert.True(SystemInfoOperations.IsLostInOwnQueue(
            new BudgetSaturatedException("local", TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(1), new TimeoutException())));
        Assert.False(SystemInfoOperations.IsLostInOwnQueue(new System.Net.Sockets.SocketException(110)));
        Assert.False(SystemInfoOperations.IsLostInOwnQueue(new OperationCanceledException()));
    }

    private static ServerSystemInfo Reachable(string id, string os = "Ubuntu") =>
        new() { ServerId = id, IsReachable = true, OperatingSystem = os };

    private static ServerSystemInfo Lost(string id) =>
        new() { ServerId = id, IsReachable = false, LostInOwnQueue = true, Error = "queue ran out the clock" };

    private static ServerSystemInfo Down(string id) =>
        new() { ServerId = id, IsReachable = false, Error = "Connection timed out" };

    [Theory]
    [InlineData(true)]    // the page shows a reading already
    [InlineData(false)]   // the page shows nothing yet
    public void A_server_lost_in_the_own_queue_keeps_the_fleet_cache_reading_with_its_current_age(bool shownBefore)
    {
        var ages = new Dictionary<string, TimeSpan>();
        var shown = new Dictionary<string, ServerSystemInfo>();
        if (shownBefore) shown["local"] = Reachable("local", "shown");
        var cached = new CachedServerInfo(Reachable("local", "cached"), DateTime.UtcNow, TimeSpan.FromSeconds(42));

        var merged = ServerInfoView.Merge(new Dictionary<string, ServerSystemInfo> { ["local"] = Lost("local") },
            shown, id => id == "local" ? cached : null, ages);

        Assert.True(merged["local"].IsReachable);
        Assert.Equal("cached", merged["local"].OperatingSystem);
        Assert.Equal(TimeSpan.FromSeconds(42), ages["local"]);   // the age is disclosed, not frozen at "fresh"
    }

    [Fact]
    public void An_observed_outage_is_not_turned_back_into_reachable_by_a_lost_probe()
    {
        // Codex review: success (cached) → failure (shown) → a probe lost in the queue restored the older success.
        var ages = new Dictionary<string, TimeSpan>();
        var shown = new Dictionary<string, ServerSystemInfo> { ["host"] = Down("host") };
        var cached = new CachedServerInfo(Reachable("host", "older success"), DateTime.UtcNow, TimeSpan.FromMinutes(2));

        var merged = ServerInfoView.Merge(new Dictionary<string, ServerSystemInfo> { ["host"] = Lost("host") },
            shown, _ => cached, ages);

        Assert.False(merged["host"].IsReachable);
        Assert.Equal("Connection timed out", merged["host"].Error);
        Assert.False(ages.ContainsKey("host"));
    }

    [Fact]
    public void A_reading_kept_past_the_fleet_cache_expiry_is_not_shown_as_current()
    {
        // The page showed a success, the cache has dropped it (older than ten minutes): no reading is kept alive.
        var ages = new Dictionary<string, TimeSpan> { ["local"] = TimeSpan.FromSeconds(5) };
        var shown = new Dictionary<string, ServerSystemInfo> { ["local"] = Reachable("local", "stale") };

        var merged = ServerInfoView.Merge(new Dictionary<string, ServerSystemInfo> { ["local"] = Lost("local") },
            shown, _ => null, ages);

        Assert.False(merged["local"].IsReachable);
        Assert.True(merged["local"].LostInOwnQueue);
        Assert.False(ages.ContainsKey("local"));
    }

    // ---- Codex review round 1: abandoned results, the daemon's own share for a first reading ----

    private sealed class Owned : IDisposable, IAsyncDisposable
    {
        public int Disposed;
        public void Dispose() => Disposed++;
        public ValueTask DisposeAsync() { Disposed++; return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task A_result_that_arrives_after_its_caller_gave_up_is_disposed_and_its_slot_freed_once()
    {
        var budget = Budget(interactive: 2);
        var late = new TaskCompletionSource<Owned>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            budget.RunAsync("host", () => late.Task, deadline: deadline.Token));
        var stream = new Owned();
        late.SetResult(stream);

        await WaitUntil(() => budget.Snapshot("host").InteractiveInFlight == 0);
        Assert.Equal(1, stream.Disposed);
        // Exactly one release: both slots are free, a third call would not fit.
        Assert.Equal(1, await budget.RunAsync("host", () => Task.FromResult(1)));
        Assert.Equal(0, budget.Snapshot("host").InteractiveInFlight);
    }

    [Fact]
    public void An_abandoned_operation_is_observed_whatever_it_ended_with()
    {
        var failed = Task.FromException<int>(new System.Net.Sockets.SocketException(110));
        ServerBudget.Abandon(failed);   // does not throw, observes
        Assert.True(failed.IsFaulted);

        var owned = new Owned();
        ServerBudget.Abandon(Task.FromResult(owned));
        Assert.Equal(1, owned.Disposed);

        ServerBudget.Abandon(Task.FromCanceled<Owned>(new CancellationToken(canceled: true)));
        ServerBudget.Abandon(Task.FromResult<object?>(null));
    }

    [Fact]
    public void The_daemons_own_share_is_read_from_its_two_samples_and_a_one_shot_reading_has_none()
    {
        var twoSamples = new DockerStatsResponse
        {
            CpuStats = new CpuStatsDto { CpuUsage = new CpuUsageDto { TotalUsage = 1_500 }, SystemCpuUsage = 12_000, OnlineCpus = 4 },
            PrecpuStats = new CpuStatsDto { CpuUsage = new CpuUsageDto { TotalUsage = 1_000 }, SystemCpuUsage = 10_000, OnlineCpus = 4 },
        };
        Assert.Equal(100.0, ContainerOperations.DaemonCpuPercent(twoSamples)!.Value, precision: 6);

        var oneShot = new DockerStatsResponse
        {
            CpuStats = twoSamples.CpuStats,
            PrecpuStats = new CpuStatsDto { CpuUsage = new CpuUsageDto(), SystemCpuUsage = 0 },
        };
        Assert.Null(ContainerOperations.DaemonCpuPercent(oneShot));
        Assert.False(ContainerOperations.TwoSampleStatsParameters.OneShot);
        Assert.False(ContainerOperations.TwoSampleStatsParameters.Stream);
    }

    [Fact]
    public void A_real_failure_and_a_fresh_reading_replace_what_was_shown()
    {
        var ages = new Dictionary<string, TimeSpan> { ["a"] = TimeSpan.FromSeconds(5), ["b"] = TimeSpan.FromSeconds(5) };
        var shown = new Dictionary<string, ServerSystemInfo> { ["a"] = Reachable("a"), ["b"] = Reachable("b", "old") };

        var merged = ServerInfoView.Merge(new Dictionary<string, ServerSystemInfo>
        {
            ["a"] = Down("a"), ["b"] = Reachable("b", "new"), ["c"] = Lost("c"),
        }, shown, _ => null, ages);

        Assert.False(merged["a"].IsReachable);           // a host that does not answer is still shown as such
        Assert.Equal("new", merged["b"].OperatingSystem);
        Assert.False(merged["c"].IsReachable);           // nothing known: no reading to keep
        Assert.Empty(ages);                              // fresh readings disclose no age
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }
}
