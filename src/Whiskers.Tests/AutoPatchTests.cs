using Whiskers.Services.Mutations;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Whiskers.Configuration;
using Whiskers.Models;
using Whiskers.Models.Cve;
using Whiskers.Services.AutoPatch;
using Whiskers.Services.Cve;
using Whiskers.Services.ImageUpdate;

namespace Whiskers.Tests;

/// <summary>
/// Security auto-patching (2026-10-25). The rules that decide what an unattended night may touch, the
/// reading of the host script's verdict, and the blind spot in the update checker that made 305 fixable
/// CVEs invisible.
/// </summary>
public class AutoPatchTests
{
    // ---------------------------------------------------------------- update checker: what runs vs. the tag

    [Theory]
    [InlineData("e9e1a1e18e8e", true)]
    [InlineData("sha256:e9e1a1e18e8e127c1b7602063cc6a13db0a12b62dfd770d83936c089751d498d", true)]
    [InlineData("caddy:2-alpine", false)]
    [InlineData("ghcr.io/music-assistant/server:latest", false)]
    [InlineData("deadbeef", false)]           // too short for an ID — could be a local image name
    public void A_bare_image_id_is_recognised(string image, bool expected)
        => Assert.Equal(expected, ImageUpdateChecker.LooksLikeImageId(image));

    [Fact]
    public void A_stale_container_is_checked_by_its_configured_name_and_its_running_image()
    {
        // The case that hid kira-music for a week: the tag had moved on, so the listing showed the old ID.
        var (image, localRef) = ImageUpdateChecker.ResolveCheckRefs(
            "e9e1a1e18e8e", "ghcr.io/music-assistant/server:latest", "sha256:e9e1a1e18e8e00");

        Assert.Equal("ghcr.io/music-assistant/server:latest", image);
        Assert.Equal("sha256:e9e1a1e18e8e00", localRef);
    }

    [Fact]
    public void The_local_digest_comes_from_the_running_image_not_the_tag()
    {
        // Even with the name still listed, the tag may point at a newer pull than the container runs.
        var (image, localRef) = ImageUpdateChecker.ResolveCheckRefs("postgres:16-alpine", null, "sha256:old");

        Assert.Equal("postgres:16-alpine", image);
        Assert.Equal("sha256:old", localRef);
    }

    [Fact]
    public void Without_a_running_image_id_the_tag_is_the_fallback()
    {
        var (image, localRef) = ImageUpdateChecker.ResolveCheckRefs("nginx:alpine", null, "");
        Assert.Equal(("nginx:alpine", "nginx:alpine"), (image, localRef));
    }

    // ---------------------------------------------------------------- planner

    internal static ContainerInfo Compose(string name, string image = "caddy:2-alpine", string server = "local",
        string state = "running", Dictionary<string, string>? extra = null)
    {
        var labels = new Dictionary<string, string>
        {
            ["com.docker.compose.project"] = "p",
            ["com.docker.compose.service"] = name,
            ["com.docker.compose.project.working_dir"] = "/opt/p",
        };
        foreach (var kv in extra ?? new()) labels[kv.Key] = kv.Value;
        return new ContainerInfo { Id = name + "-id", Name = name, Image = image, ServerId = server, State = state, Labels = labels };
    }

    internal static CveScanResult Scan(string name, string server = "local", params (CveSeverity Sev, string? Fix)[] findings)
        => new()
        {
            ServerId = server,
            Source = CveSource.Container,
            ContainerId = name + "-before-recreate",   // deliberately NOT the live id
            ContainerName = name,
            Findings = findings.Select((f, i) => new CveFinding
            {
                CveId = $"CVE-2026-{i:0000}", Severity = f.Sev, FixedVersion = f.Fix, Package = "p",
            }).ToList(),
        };

    [Fact]
    public void Only_fixable_findings_at_or_above_the_threshold_make_a_candidate()
    {
        var plan = AutoPatchPlanner.Plan(
            [Compose("fixable"), Compose("unfixable"), Compose("low-only")],
            [
                Scan("fixable", "local", (CveSeverity.High, "1.2.3")),
                Scan("unfixable", "local", (CveSeverity.Critical, null), (CveSeverity.High, "")),
                Scan("low-only", "local", (CveSeverity.Medium, "1.0")),
            ],
            new AutoPatchSettings());

        Assert.Equal(["fixable"], plan.Candidates.Select(c => c.Container.Name));
        Assert.Empty(plan.Skipped);   // nothing to fix is not a skip — it is not worth a line
    }

    [Theory]
    [InlineData("serverwatch")]
    [InlineData("ghostunnel")]
    [InlineData("socket-proxy")]
    [InlineData("nginx-proxy-manager")]
    public void Containers_carrying_whiskers_own_connection_are_never_touched(string name)
    {
        var plan = AutoPatchPlanner.Plan([Compose(name)], [Scan(name, "local", (CveSeverity.Critical, "1"))],
            new AutoPatchSettings());

        Assert.Empty(plan.Candidates);
        Assert.Contains("own connection", Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public void Exclusions_opt_outs_non_compose_stopped_and_pinned_containers_are_skipped_with_a_reason()
    {
        var standalone = new ContainerInfo { Id = "s", Name = "standalone", Image = "x:1", ServerId = "local", State = "running" };
        var plan = AutoPatchPlanner.Plan(
            [
                Compose("excluded"),
                Compose("opted-out", extra: new() { [AutoPatchPlanner.OptOutLabel] = "false" }),
                standalone,
                Compose("stopped", state: "exited"),
                Compose("pinned", image: "caddy@sha256:abc"),
            ],
            new[] { "excluded", "opted-out", "standalone", "stopped", "pinned" }
                .Select(n => Scan(n, "local", (CveSeverity.High, "1"))),
            new AutoPatchSettings { ExcludeContainers = ["EXCLUDED"] });

        Assert.Empty(plan.Candidates);
        var reasons = plan.Skipped.ToDictionary(s => s.ContainerName, s => s.Reason);
        Assert.Contains("settings", reasons["excluded"]);
        Assert.Contains("opted out", reasons["opted-out"]);
        Assert.Contains("compose", reasons["standalone"]);
        Assert.Contains("not running", reasons["stopped"]);
        Assert.Contains("digest", reasons["pinned"]);
    }

    [Fact]
    public void Findings_are_matched_by_server_and_name_not_by_container_id()
    {
        // A scan from before last night's recreate carries the OLD id; the name is what survives.
        var plan = AutoPatchPlanner.Plan(
            [Compose("caddy", server: "host-d"), Compose("caddy", server: "host-e")],
            [Scan("CADDY", "host-d", (CveSeverity.High, "1"))],
            new AutoPatchSettings());

        var c = Assert.Single(plan.Candidates);
        Assert.Equal("host-d", c.Container.ServerId);
    }

    [Fact]
    public void Stateless_services_go_before_databases_and_the_nightly_limit_holds()
    {
        var plan = AutoPatchPlanner.Plan(
            [Compose("db", image: "postgres:16-alpine"), Compose("proxy"), Compose("web", image: "nginx:alpine")],
            [
                Scan("db", "local", (CveSeverity.Critical, "1"), (CveSeverity.Critical, "1"), (CveSeverity.Critical, "1")),
                Scan("proxy", "local", (CveSeverity.High, "1")),
                Scan("web", "local", (CveSeverity.High, "1"), (CveSeverity.High, "1")),
            ],
            new AutoPatchSettings { MaxPerCycle = 2 });

        Assert.Equal(["web", "proxy"], plan.Candidates.Select(c => c.Container.Name));
        Assert.Contains("limit", Assert.Single(plan.Skipped, s => s.ContainerName == "db").Reason);
    }

    [Fact]
    public void A_container_already_on_the_newest_image_of_its_tag_does_not_take_a_slot()
    {
        // The first dry run: eight of ten slots went to containers whose findings sit in the upstream image.
        var plan = AutoPatchPlanner.Plan(
            [Compose("current"), Compose("stale"), Compose("unknown")],
            new[] { "current", "stale", "unknown" }.Select(n => Scan(n, "local", (CveSeverity.High, "1"))),
            new AutoPatchSettings(),
            c => c.Name switch { "current" => false, "stale" => true, _ => null });

        Assert.Equal(["stale", "unknown"], plan.Candidates.Select(c => c.Container.Name));
        Assert.Contains("upstream", Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public void An_image_compose_built_on_the_host_does_not_take_a_slot()
    {
        // The second dry run: nine of ten slots went to self-built images, where a pull can only say "no change".
        var plan = AutoPatchPlanner.Plan(
            [Compose("site-web", image: "site-web"), Compose("caddy")],
            [Scan("site-web", "local", (CveSeverity.High, "1")), Scan("caddy", "local", (CveSeverity.High, "1"))],
            new AutoPatchSettings(),
            isLocalBuild: c => c.Name == "site-web");

        Assert.Equal(["caddy"], plan.Candidates.Select(c => c.Container.Name));
        Assert.Contains("rebuild with --pull", Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public void Compose_built_is_read_from_the_image_label_not_from_the_registry_digest()
    {
        // Under the containerd image store a local build carries a RepoDigest too, so only the label decides.
        static ImageContract With(Dictionary<string, string>? labels)
            => ImageContract.Empty with { Labels = labels };

        Assert.True(With(new() { ["com.docker.compose.project"] = "site", ["com.docker.compose.service"] = "web" }).IsComposeBuilt);
        Assert.False(With(new() { ["org.opencontainers.image.version"] = "2.11.7" }).IsComposeBuilt);
        Assert.False(With(null).IsComposeBuilt);
    }

    [Fact]
    public void A_known_update_goes_before_one_the_check_has_no_answer_for()
    {
        var plan = AutoPatchPlanner.Plan(
            [Compose("unknown-many"), Compose("known-few")],
            [
                Scan("unknown-many", "local", (CveSeverity.High, "1"), (CveSeverity.High, "1"), (CveSeverity.High, "1")),
                Scan("known-few", "local", (CveSeverity.High, "1")),
            ],
            new AutoPatchSettings(),
            c => c.Name == "known-few" ? true : null);

        Assert.Equal(["known-few", "unknown-many"], plan.Candidates.Select(c => c.Container.Name));
    }

    // ---------------------------------------------------------------- the script's verdict

    [Theory]
    [InlineData("UPD-OK v2.11.4 -> v2.11.7", AutoPatchResultKind.Updated, "v2.11.4 -> v2.11.7")]
    [InlineData("UPD-NOCHANGE", AutoPatchResultKind.NoChange, "")]
    [InlineData("UPD-WOULD-UPDATE 16.14 -> 16.15", AutoPatchResultKind.WouldUpdate, "16.14 -> 16.15")]
    [InlineData("UPD-SKIP-MAJOR 2.11 -> 3.0", AutoPatchResultKind.SkippedMajor, "2.11 -> 3.0")]
    [InlineData("UPD-SKIP-UNKNOWN-MAJOR tag=latest", AutoPatchResultKind.SkippedUnknownMajor, "tag=latest")]
    [InlineData("UPD-SKIP-LOCAL-BUILD project=site", AutoPatchResultKind.SkippedLocalBuild, "project=site")]
    [InlineData("UPD-ABORT compose-drift run=a file=b", AutoPatchResultKind.Aborted, "compose-drift run=a file=b")]
    [InlineData("UPD-FAILED-ROLLBACK-VERIFIED", AutoPatchResultKind.RolledBack, "")]
    [InlineData("UPD-FAILED-ROLLBACK-NOT-VERIFIED", AutoPatchResultKind.RollbackNotVerified, "")]
    public void Every_result_line_of_the_script_is_understood(string line, AutoPatchResultKind kind, string detail)
    {
        var log = $"container=x project=p\r\nbackup_tag=x:pre-upd\r\n{line}\r\nx:1 running healthy sha256:abc\r\n";
        Assert.Equal(new AutoPatchOutcome(kind, detail), AutoPatchOutcome.Parse(log));
    }

    [Fact]
    public void The_last_result_line_wins()
    {
        // Defensive: should a log ever carry two verdicts, the later one is what happened.
        var outcome = AutoPatchOutcome.Parse("UPD-OK 1 -> 2\n--- logs\nUPD-FAILED-ROLLBACK-VERIFIED\n");
        Assert.Equal(AutoPatchResultKind.RolledBack, outcome.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ssh: connect to host … timed out")]
    public void No_result_line_is_unknown_and_needs_attention(string? log)
    {
        var outcome = AutoPatchOutcome.Parse(log);
        Assert.Equal(AutoPatchResultKind.Unknown, outcome.Kind);
        Assert.True(outcome.NeedsAttention);
    }

    [Fact]
    public void A_dry_run_or_a_skip_is_not_an_attempt()
    {
        Assert.False(new AutoPatchOutcome(AutoPatchResultKind.WouldUpdate, "").Attempted);
        Assert.False(new AutoPatchOutcome(AutoPatchResultKind.SkippedMajor, "").Attempted);
        Assert.True(new AutoPatchOutcome(AutoPatchResultKind.RolledBack, "").Attempted);
        Assert.True(new AutoPatchOutcome(AutoPatchResultKind.Aborted, "db-dump-unverified size=0").NeedsAttention);
        Assert.False(new AutoPatchOutcome(AutoPatchResultKind.Aborted, "compose-drift").NeedsAttention);
    }

    // ---------------------------------------------------------------- the script as shipped

    [Fact]
    public void The_script_is_embedded_with_lf_line_endings()
    {
        var (b64, sha) = ScriptAutoPatchRunner.LoadScript();
        var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));

        Assert.DoesNotContain('\r', text);
        Assert.StartsWith("#!/bin/bash", text);
        Assert.Contains("UPD-WOULD-UPDATE", text);
        // 2026-10-25: the config-hash label never matches `config --hash` for env_file services, so drift is
        // asked of compose itself; the hash comparison must not come back.
        Assert.Contains("--dry-run up -d --no-deps", text);
        Assert.DoesNotContain("dc config --hash", text);
        // The host-side second line for self-built images, read from the image label.
        Assert.Contains("UPD-SKIP-LOCAL-BUILD", text);
        // 2026-10-25: a date-only backup tag let idp's postgres overwrite pack-postgres' on the same host.
        Assert.Contains("BK=\"$REPO:pre-upd-${TS:0:8}-$C\"", text);
        Assert.Matches("^[0-9a-f]{64}$", sha);
    }

    [Fact]
    public void The_command_installs_verifies_and_only_then_runs()
    {
        var cmd = ScriptAutoPatchRunner.BuildCommand("host-d-caddy", dryRun: true, "QUJD", new string('a', 64));

        var install = cmd.IndexOf("base64 -d", StringComparison.Ordinal);
        var verify = cmd.IndexOf("script-integrity", StringComparison.Ordinal);
        var run = cmd.IndexOf("DRY_RUN=1 /bin/bash", StringComparison.Ordinal);
        Assert.True(install >= 0 && install < verify && verify < run, cmd);
        Assert.EndsWith("tail -c 6000 /var/log/img-update-host-d-caddy.log", cmd);
        Assert.DoesNotContain("DRY_RUN", ScriptAutoPatchRunner.BuildCommand("x", dryRun: false, "QUJD", "a"));
    }

    [Theory]
    [InlineData("caddy; rm -rf /")]
    [InlineData("$(id)")]
    [InlineData("-rf")]
    [InlineData("")]
    public async Task A_name_that_docker_could_not_have_produced_never_reaches_the_shell(string name)
    {
        var runner = new ScriptAutoPatchRunner(new ThrowingExecutor(), NullLogger<ScriptAutoPatchRunner>.Instance);
        await Assert.ThrowsAnyAsync<ArgumentException>(() => runner.PatchAsync("local", name, dryRun: true));
    }

    [Fact]
    public void The_script_parses_and_its_major_guard_reads_versions_right()
    {
        // Runs where bash exists (CI, Git-Bash). The guard is the line between "patch" and "new major version",
        // so it is executed, not just read: the functions are cut out of the shipped script and called.
        var bash = FindBash();
        if (bash is null) return;

        var (b64, _) = ScriptAutoPatchRunner.LoadScript();
        var dir = Directory.CreateTempSubdirectory("autopatch-").FullName;
        var script = Path.Combine(dir, "img-update.sh");
        var probe = Path.Combine(dir, "probe.sh");
        File.WriteAllBytes(script, Convert.FromBase64String(b64));
        File.WriteAllText(probe,
            "eval \"$(sed -n '/^major()/p' img-update.sh)\"\n" +
            "for v in v2.11.7 16.15 8.4.13-1.el9 b11718 latest ''; do printf '%s=%s;' \"$v\" \"$(major \"$v\")\"; done\n");
        try
        {
            Assert.Equal(0, Run(bash, "-n img-update.sh", dir).Exit);

            var (exit, output) = Run(bash, "probe.sh", dir);
            Assert.Equal(0, exit);
            Assert.Equal("v2.11.7=2;16.15=16;8.4.13-1.el9=8;b11718=;latest=;=;", output.Trim());
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string? FindBash()
    {
        foreach (var candidate in new[] { "/bin/bash", "/usr/bin/bash", @"C:\Program Files\Git\bin\bash.exe" })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    private static (int Exit, string Output) Run(string file, string args, string workingDir)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            WorkingDirectory = workingDir,
        })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, output);
    }

    // ---------------------------------------------------------------- old backup tags (review 1.0.0, Data)

    [Fact]
    public void The_script_tags_the_previous_image_only_for_an_update_it_really_applies()
    {
        var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(ScriptAutoPatchRunner.LoadScript().Base64));
        var tag = text.IndexOf("docker tag \"$OLD_ID\" \"$BK\"", StringComparison.Ordinal);

        Assert.True(tag > 0);
        // After every exit that changes nothing (no change, major skips, dry run, unverified dump) …
        foreach (var exit in new[] { "UPD-NOCHANGE", "UPD-SKIP-MAJOR", "UPD-SKIP-UNKNOWN-MAJOR", "UPD-WOULD-UPDATE", "db-dump-unverified" })
            Assert.True(text.IndexOf(exit, StringComparison.Ordinal) < tag, exit);
        // … and right before the recreate.
        Assert.True(tag < text.IndexOf("dc up -d --no-deps --no-build --pull never \"$SVC\"\nif check", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_verified_update_prunes_only_the_old_backup_tags_the_cleanup_policy_lets_go()
    {
        const string old = "sha256:aaaa", inUse = "sha256:bbbb", newest = "sha256:cccc", recent = "sha256:dddd";
        var executor = new ScriptedExecutor(command => command switch
        {
            _ when command.Contains("/bin/bash /root/.whiskers/img-update.sh web", StringComparison.Ordinal) =>
                "backup_tag=nginx:pre-upd-20261116-web\nUPD-OK 1.27.1 -> 1.27.2\n",
            _ when command.StartsWith("docker image ls", StringComparison.Ordinal) => string.Join('\n',
                "1.27 sha256:eeee",
                $"pre-upd-20261116-web {newest}",          // the update just made: the way back, always kept
                $"pre-upd-20261115-web {recent}",          // inside the grace period (counted from the end of its day)
                $"pre-upd-20261101-web {old}",             // old and unused: goes
                $"pre-upd-20261102-web {inUse}",           // a container still uses it: stays
                "pre-upd-20261101-other sha256:ffff",      // another container's backup: not this run's to decide
                "--in-use--", "sha256:eeee", inUse),
            _ => "",
        });
        var runner = new ScriptAutoPatchRunner(executor, NullLogger<ScriptAutoPatchRunner>.Instance)
        {
            UtcNow = () => new DateTime(2026, 11, 16, 3, 20, 0, DateTimeKind.Utc),
        };

        var (outcome, _) = await runner.PatchAsync("local", "web", dryRun: false);

        Assert.Equal(AutoPatchResultKind.Updated, outcome.Kind);
        Assert.Equal(["docker image rm 'nginx:pre-upd-20261101-web'"],
            executor.Commands.Where(c => c.StartsWith("docker image rm", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true, "UPD-WOULD-UPDATE 1 -> 2")]
    [InlineData(false, "UPD-FAILED-ROLLBACK-VERIFIED")]
    [InlineData(false, "UPD-OK 1 -> 2")]                         // no backup tag in the log: nothing to prune
    public async Task Only_a_verified_update_with_a_backup_tag_prunes_anything(bool dryRun, string result)
    {
        var log = result.StartsWith("UPD-OK", StringComparison.Ordinal) ? result : "backup_tag=nginx:pre-upd-20261116-web\n" + result;
        var executor = new ScriptedExecutor(command => command.Contains("img-update.sh web", StringComparison.Ordinal) ? log : "");
        var runner = new ScriptAutoPatchRunner(executor, NullLogger<ScriptAutoPatchRunner>.Instance);

        await runner.PatchAsync("local", "web", dryRun);

        Assert.Single(executor.Commands);                          // the patch itself, no listing, no removal
    }

    [Fact]
    public async Task A_database_keeps_all_its_old_backup_tags()
    {
        var executor = new ScriptedExecutor(command => command switch
        {
            _ when command.Contains("img-update.sh db", StringComparison.Ordinal) =>
                "backup_tag=postgres:pre-upd-20261116-db\nUPD-OK 16.1 -> 16.2\n",
            _ when command.StartsWith("docker image ls", StringComparison.Ordinal) =>
                "pre-upd-20261116-db sha256:1\npre-upd-20260101-db sha256:2\n--in-use--\nsha256:1\n",
            _ => "",
        });
        var runner = new ScriptAutoPatchRunner(executor, NullLogger<ScriptAutoPatchRunner>.Instance)
        {
            UtcNow = () => new DateTime(2026, 11, 16, 3, 20, 0, DateTimeKind.Utc),
        };

        await runner.PatchAsync("local", "db", dryRun: false);

        Assert.DoesNotContain(executor.Commands, c => c.StartsWith("docker image rm", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_cancellation_during_the_cleanup_still_returns_the_successful_update()
    {
        using var stop = new CancellationTokenSource();
        var executor = new ListingExecutor("web", "backup_tag=nginx:pre-upd-20261116-web\nUPD-OK 1 -> 2\n",
            listing: () =>
            {
                stop.Cancel();                                       // the host stops while the cleanup lists the tags
                throw new OperationCanceledException(stop.Token);
            });
        var runner = new ScriptAutoPatchRunner(executor, NullLogger<ScriptAutoPatchRunner>.Instance);

        var (outcome, _) = await runner.PatchAsync("local", "web", dryRun: false, stop.Token);

        Assert.Equal(AutoPatchResultKind.Updated, outcome.Kind);     // the update happened; its outcome is kept
        Assert.True(outcome.Attempted);                              // so the cycle records its history row
    }

    [Theory]
    [InlineData(1, "pre-upd-20261116-web sha256:new\npre-upd-20261101-web sha256:old\n--in-use--\n")]   // docker ps failed
    [InlineData(0, "pre-upd-20261116-web sha256:new\npre-upd-20261101-web sha256:old\n--in-use--\n")]   // nothing listed in use
    [InlineData(0, "pre-upd-20261116-web sha256:new\npre-upd-20261101-web sha256:old\n")]                // the in-use half is missing
    [InlineData(0, "pre-upd-20261116-web sha256:new\npre-upd-20261101-web sha256:old\n--in-use--\nsha256:new\n", true)]   // cut after the first
    public async Task A_failed_or_empty_in_use_listing_prunes_nothing(int exit, string output, bool cut = false)
    {
        var executor = new ListingExecutor("web", "backup_tag=nginx:pre-upd-20261116-web\nUPD-OK 1 -> 2\n",
            listing: () => new Whiskers.Services.Server.CommandResult { ExitCode = exit, Output = output, OutputTruncated = cut });
        var runner = new ScriptAutoPatchRunner(executor, NullLogger<ScriptAutoPatchRunner>.Instance)
        {
            UtcNow = () => new DateTime(2026, 11, 16, 3, 20, 0, DateTimeKind.Utc),
        };

        var (outcome, _) = await runner.PatchAsync("local", "web", dryRun: false);

        Assert.Equal(AutoPatchResultKind.Updated, outcome.Kind);
        Assert.DoesNotContain(executor.Commands, c => c.StartsWith("docker image rm", StringComparison.Ordinal));
    }

    /// <summary>Answers the patch with <paramref name="patchLog"/> and the tag listing with <paramref name="listing"/>.</summary>
    private sealed class ListingExecutor(string container, string patchLog,
        Func<Whiskers.Services.Server.CommandResult> listing) : Whiskers.Services.Server.IHostCommandExecutor
    {
        public List<string> Commands { get; } = [];

        public Task<Whiskers.Services.Server.CommandResult> ExecuteAsync(string serverId, string command,
            TimeSpan? timeout = null, CancellationToken ct = default, int? maxOutputChars = null)
        {
            Commands.Add(command);
            if (command.Contains($"img-update.sh {container}", StringComparison.Ordinal))
                return Task.FromResult(new Whiskers.Services.Server.CommandResult { Output = patchLog });
            if (command.StartsWith("docker image ls", StringComparison.Ordinal))
                return Task.FromResult(listing());
            return Task.FromResult(new Whiskers.Services.Server.CommandResult());
        }
    }

    /// <summary>Answers each command with the given output (exit 0) and records the commands in order.</summary>
    private sealed class ScriptedExecutor(Func<string, string> answer) : Whiskers.Services.Server.IHostCommandExecutor
    {
        public List<string> Commands { get; } = [];

        public Task<Whiskers.Services.Server.CommandResult> ExecuteAsync(string serverId, string command,
            TimeSpan? timeout = null, CancellationToken ct = default, int? maxOutputChars = null)
        {
            Commands.Add(command);
            return Task.FromResult(new Whiskers.Services.Server.CommandResult { ExitCode = 0, Output = answer(command) });
        }
    }

    private sealed class ThrowingExecutor : Whiskers.Services.Server.IHostCommandExecutor
    {
        public Task<Whiskers.Services.Server.CommandResult> ExecuteAsync(string serverId, string command,
            TimeSpan? timeout = null, CancellationToken ct = default, int? maxOutputChars = null)
            => throw new InvalidOperationException("must not be reached");
    }

    // ---------------------------------------------------------------- the nightly loop

    [Fact]
    public void The_cycle_runs_once_inside_the_window_and_only_when_enabled()
    {
        var on = new AutoPatchSettings { Enabled = true, RunAtHourUtc = 3 };
        var at3 = new DateTime(2026, 10, 26, 3, 10, 0, DateTimeKind.Utc);

        Assert.True(AutoPatchService.IsDue(on, at3, lastRun: null));
        Assert.False(AutoPatchService.IsDue(on, at3, lastRun: DateOnly.FromDateTime(at3)));
        Assert.False(AutoPatchService.IsDue(on, at3.AddHours(1), lastRun: null));
        Assert.False(AutoPatchService.IsDue(new AutoPatchSettings { RunAtHourUtc = 3 }, at3, lastRun: null));
    }

    [Fact]
    public async Task Without_a_completed_scan_nothing_is_patched()
    {
        var runner = new RecordingRunner();
        var service = NewService(runner, new CveFindingsStore(persistPath: TempPath()), Compose("caddy"));

        Assert.True(await service.RunCycleAsync(forceDryRun: false, "admin@example.com"));
        Assert.Empty(runner.Calls);
        Assert.Contains("No CVE scan", service.LastCycle!.Error);
    }

    [Fact]
    public async Task A_rollback_that_could_not_be_verified_stops_the_night()
    {
        var store = new CveFindingsStore(persistPath: TempPath()) { LastScanAt = DateTime.UtcNow };
        store.Set(Scan("a", "local", (CveSeverity.High, "1"), (CveSeverity.High, "1")));
        store.Set(Scan("b", "local", (CveSeverity.High, "1")));
        var runner = new RecordingRunner { Verdicts = { ["a"] = AutoPatchResultKind.RollbackNotVerified } };
        var notifications = new FakeNotifications();
        var service = NewService(runner, store, notifications, Compose("a"), Compose("b"));

        await service.RunCycleAsync(forceDryRun: false, "admin@example.com");

        Assert.Equal(["a"], runner.Calls.Select(c => c.Name));        // b is never reached
        Assert.Contains("rollback not verified", service.LastCycle!.Error);
        Assert.Single(notifications.Events);
    }

    [Fact]
    public async Task A_forced_dry_run_stays_a_dry_run_even_with_apply_configured()
    {
        var store = new CveFindingsStore(persistPath: TempPath()) { LastScanAt = DateTime.UtcNow };
        store.Set(Scan("a", "local", (CveSeverity.Critical, "1")));
        var runner = new RecordingRunner();
        var service = NewService(runner, store, new FakeNotifications(), new AutoPatchSettings { Enabled = true, DryRun = false },
            Compose("a"));

        await service.RunCycleAsync(forceDryRun: true, "admin@example.com");

        Assert.True(Assert.Single(runner.Calls).DryRun);
        Assert.True(service.LastCycle!.DryRun);
    }

    [Fact]
    public async Task The_nightly_cycle_does_not_run_until_an_admin_has_taken_AutoPatch_over()
    {
        var automation = new RecordingAutomation();
        var owners = new MemoryAutomationOwners();
        var service = NewService(new RecordingRunner(), new CveFindingsStore(persistPath: TempPath()), automation, owners);

        await service.RunNightlyAsync(CancellationToken.None);
        Assert.Empty(automation.Actors);

        await owners.SetAsync(IAutomationOwnerStore.AutoPatch, "user:admin@example.com");
        await service.RunNightlyAsync(CancellationToken.None);

        var (actor, capability) = Assert.Single(automation.Actors);
        Assert.Equal("autopatch.run", capability);
        Assert.Equal("user:admin@example.com", actor.OwnerId);
    }

    [Fact]
    public async Task The_nightly_cycle_does_not_run_while_the_owner_file_is_unreadable()
    {
        var automation = new RecordingAutomation();
        var owners = new MemoryAutomationOwners();
        await owners.SetAsync(IAutomationOwnerStore.AutoPatch, "user:admin@example.com");
        owners.Blocked.Add(IAutomationOwnerStore.AutoPatch);
        var service = NewService(new RecordingRunner(), new CveFindingsStore(persistPath: TempPath()), automation, owners);

        await service.RunNightlyAsync(CancellationToken.None);

        Assert.Empty(automation.Actors);
    }

    [Fact]
    public async Task An_owned_night_decides_every_container_on_its_own()
    {
        var store = new CveFindingsStore(persistPath: TempPath()) { LastScanAt = DateTime.UtcNow };
        store.Set(Scan("a", "local", (CveSeverity.Critical, "1")));
        store.Set(Scan("b", "local", (CveSeverity.Critical, "1")));
        var automation = new RecordingAutomation { Refuse = { "b" } };
        var owners = new MemoryAutomationOwners();
        await owners.SetAsync(IAutomationOwnerStore.AutoPatch, "user:admin@example.com");
        var runner = new RecordingRunner();
        var service = NewService(runner, store, automation, owners, new AutoPatchSettings { Enabled = true, DryRun = false },
            Compose("a"), Compose("b"));

        await service.RunNightlyAsync(CancellationToken.None);

        Assert.Equal(["autopatch.run", "container.update", "container.update"], automation.Actors.Select(a => a.Capability));
        Assert.Equal(["a"], runner.Calls.Select(c => c.Name));        // b was refused before its patch ran
        Assert.Contains(service.LastCycle!.Entries, e => e.ContainerName == "b" && e.Kind == AutoPatchResultKind.Aborted);
    }

    [Fact]
    public async Task A_nightly_dry_run_decides_every_container_too()
    {
        var store = new CveFindingsStore(persistPath: TempPath()) { LastScanAt = DateTime.UtcNow };
        store.Set(Scan("a", "local", (CveSeverity.Critical, "1")));
        store.Set(Scan("b", "local", (CveSeverity.Critical, "1")));
        var automation = new RecordingAutomation { Refuse = { "b" } };
        var owners = new MemoryAutomationOwners();
        await owners.SetAsync(IAutomationOwnerStore.AutoPatch, "user:admin@example.com");
        var runner = new RecordingRunner();
        var service = NewService(runner, store, automation, owners, new AutoPatchSettings { Enabled = true, DryRun = true },
            Compose("a"), Compose("b"));

        await service.RunNightlyAsync(CancellationToken.None);

        // The script re-tags and pulls even in a dry run: a protected container is never handed to it.
        Assert.Equal(["autopatch.run", "container.update", "container.update"], automation.Actors.Select(a => a.Capability));
        Assert.Equal([("local", "a", true)], runner.Calls);
    }

    [Fact]
    public async Task A_patch_that_rolled_back_is_recorded_as_failed()
    {
        var store = new CveFindingsStore(persistPath: TempPath()) { LastScanAt = DateTime.UtcNow };
        store.Set(Scan("a", "local", (CveSeverity.Critical, "1")));
        var automation = new RecordingAutomation();
        var owners = new MemoryAutomationOwners();
        await owners.SetAsync(IAutomationOwnerStore.AutoPatch, "user:admin@example.com");
        var runner = new RecordingRunner { Verdicts = { ["a"] = AutoPatchResultKind.RolledBack } };
        var service = NewService(runner, store, automation, owners, new AutoPatchSettings { Enabled = true, DryRun = false },
            Compose("a"));

        await service.RunNightlyAsync(CancellationToken.None);

        // Both the container's decision and the night's: neither may read "executed" in the audit.
        Assert.Equal([MutationStatus.Failed, MutationStatus.Failed], automation.Statuses);
        Assert.Contains(service.LastCycle!.Entries, e => e.ContainerName == "a" && e.Kind == AutoPatchResultKind.RolledBack);
    }

    [Fact]
    public async Task A_preview_decides_every_candidate_on_the_callers_authority()
    {
        var store = new CveFindingsStore(persistPath: TempPath()) { LastScanAt = DateTime.UtcNow };
        store.Set(Scan("a", "local", (CveSeverity.Critical, "1")));
        store.Set(Scan("b", "local", (CveSeverity.Critical, "1")));
        // b stands for a protected container, or one the key may no longer touch by the time the cycle reaches it.
        var automation = new RecordingAutomation { Refuse = { "b" } };
        var runner = new RecordingRunner();
        var service = NewService(runner, store, automation, new MemoryAutomationOwners(),
            new AutoPatchSettings { Enabled = true, DryRun = false }, Compose("a"), Compose("b"));

        await service.RunCycleAsync(forceDryRun: true, "key:k1");

        Assert.All(automation.Actors, a => Assert.Equal("key:k1", a.Actor.OwnerId));
        Assert.Equal(["container.update", "container.update"], automation.Actors.Select(a => a.Capability));
        Assert.Equal([("local", "a", true)], runner.Calls);
        Assert.Contains(service.LastCycle!.Entries, e => e.ContainerName == "b" && e.Kind == AutoPatchResultKind.Aborted);
    }

    private static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store,
        IAutomationMutationRunner automation, IAutomationOwnerStore owners)
        => NewService(runner, store, automation, owners, new AutoPatchSettings { Enabled = true });

    internal static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store,
        IAutomationMutationRunner automation, IAutomationOwnerStore owners, AutoPatchSettings settings,
        params ContainerInfo[] containers)
        => NewService(runner, store, automation, owners, settings, new FakeNotifications(), containers);

    internal static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store,
        IAutomationMutationRunner automation, IAutomationOwnerStore owners, AutoPatchSettings settings,
        FakeNotifications notifications, params ContainerInfo[] containers)
        => new(new StaticOptionsMonitor<AutoPatchSettings>(settings), new FakeDocker(containers), store,
            new NoopImageUpdateStore(), runner,
            notifications, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            automation, owners, NullLogger<AutoPatchService>.Instance);

    /// <summary>Records who each decision runs as and runs the action in a scope like the gateway's, except for a
    /// container whose name is in <see cref="Refuse"/>. <see cref="Statuses"/> holds what the gateway would audit.</summary>
    private sealed class RecordingAutomation : IAutomationMutationRunner
    {
        public Task<MutationOutcome<T>> RunAsync<TTarget, T>(AutomationActor actor, string capabilityId, object arguments,
            Func<TTarget, CancellationToken, Task<T>> action, CancellationToken ct = default) where TTarget : ResolvedTarget =>
            RunAsync(actor, capabilityId, arguments, token => action(TestTargets.Of<TTarget>(capabilityId, arguments), token), ct);

        public Task<MutationOutcome<bool>> RunAsync<TTarget>(AutomationActor actor, string capabilityId, object arguments,
            Func<TTarget, CancellationToken, Task> action, CancellationToken ct = default) where TTarget : ResolvedTarget =>
            RunAsync(actor, capabilityId, arguments, token => action(TestTargets.Of<TTarget>(capabilityId, arguments), token), ct);

        public List<(AutomationActor Actor, string Capability)> Actors { get; } = new();
        public HashSet<string> Refuse { get; } = new();
        public List<MutationStatus> Statuses { get; } = new();

        public async Task<MutationOutcome<T>> RunAsync<T>(AutomationActor actor, string capabilityId, object arguments,
            Func<CancellationToken, Task<T>> action, CancellationToken ct = default)
        {
            Actors.Add((actor, capabilityId));
            var name = arguments.GetType().GetProperty("name")?.GetValue(arguments) as string;
            if (name is not null && Refuse.Contains(name))
                return new MutationOutcome<T>("op", MutationStatus.Denied, default, "protected", VerificationStatus.NotRun);
            using var scope = MutationScope.Begin(capabilityId, "op");
            var value = await action(ct);
            var status = scope.FailureReason is null ? MutationStatus.Executed : MutationStatus.Failed;
            Statuses.Add(status);
            return new MutationOutcome<T>("op", status, value, scope.FailureReason, VerificationStatus.NotRun);
        }

        public Task<MutationOutcome<bool>> RunAsync(AutomationActor actor, string capabilityId, object arguments,
            Func<CancellationToken, Task> action, CancellationToken ct = default) =>
            RunAsync<bool>(actor, capabilityId, arguments, _ => Task.FromResult(true), ct);
    }

    internal static string TempPath() => Path.Combine(Path.GetTempPath(), $"cve-{Guid.NewGuid():N}.json");

    /// <summary>R1-39: with a clock, the nightly state store and the shutdown drain.</summary>
    internal static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store, AutoPatchSettings settings,
        IAutomationOwnerStore owners, Func<DateTime> utcNow, IAutoPatchNightlyStore nightly, IShutdownDrain drain,
        params ContainerInfo[] containers)
        => new(new StaticOptionsMonitor<AutoPatchSettings>(settings), new FakeDocker(containers), store,
            new NoopImageUpdateStore(), runner, new FakeNotifications(),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new RecordingAutomation(), owners, NullLogger<AutoPatchService>.Instance, utcNow, nightly, drain);

    private static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store, params ContainerInfo[] containers)
        => NewService(runner, store, new FakeNotifications(), new AutoPatchSettings(), containers);

    private static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store,
        FakeNotifications notifications, params ContainerInfo[] containers)
        => NewService(runner, store, notifications, new AutoPatchSettings(), containers);

    private static AutoPatchService NewService(IAutoPatchRunner runner, ICveFindingsStore store,
        FakeNotifications notifications, AutoPatchSettings settings, params ContainerInfo[] containers)
        => new(new StaticOptionsMonitor<AutoPatchSettings>(settings), new FakeDocker(containers), store,
            new NoopImageUpdateStore(), runner,
            notifications, new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new RecordingAutomation(), new MemoryAutomationOwners(), NullLogger<AutoPatchService>.Instance);

    internal sealed class RecordingRunner : IAutoPatchRunner
    {
        public List<(string Server, string Name, bool DryRun)> Calls { get; } = new();
        public Dictionary<string, AutoPatchResultKind> Verdicts { get; } = new();
        /// <summary>Runs after each patch, e.g. to revoke the owner half-way through a cycle.</summary>
        public Action<string>? AfterPatch { get; set; }

        public Task<(AutoPatchOutcome Outcome, string LogTail)> PatchAsync(string serverId, string containerName,
            bool dryRun, CancellationToken ct = default)
        {
            Calls.Add((serverId, containerName, dryRun));
            var kind = Verdicts.GetValueOrDefault(containerName, dryRun ? AutoPatchResultKind.WouldUpdate : AutoPatchResultKind.Updated);
            AfterPatch?.Invoke(containerName);
            return Task.FromResult((new AutoPatchOutcome(kind, ""), ""));
        }
    }
}
