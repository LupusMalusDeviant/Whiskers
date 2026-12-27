using System.Diagnostics;
using Whiskers.Models;
using Whiskers.Services.Docker;
using Whiskers.Services.ServerConfig;
using Whiskers.Utils;

namespace Whiskers.Services.Server;

public class HostCommandExecutor : IHostCommandExecutor
{
    private readonly IServerConfigService _serverConfigService;
    private readonly IDockerService _docker;
    private readonly ILogger<HostCommandExecutor> _logger;
    // Contract 0015 (D2): the stored key is sealed; ssh gets a lease in a memory-backed directory until it exits.
    private readonly ISshKeyLeases? _keyLeases;

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>R1-57: how long a stopped local or SSH command's output streams are awaited after the kill.</summary>
    private static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);

    /// <summary>Seconds as the messages show them: invariant ("0.5", never "0,5").</summary>
    private static string Seconds(TimeSpan timeout) =>
        timeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>R1-38 (INV-40): a command stopped by its caller may already have changed something.</summary>
    internal const string CancelledMessage = "Command cancelled — its effect is unknown";

    // Cap how much we buffer per stream so a runaway command (e.g. `cat` on a huge file) can't OOM
    // the process. Output beyond this is drained but discarded, with a marker appended.
    // Callers that read a DOCUMENT rather than a log (a scanner report, an inventory) can raise this per
    // call; see IHostCommandExecutor.ExecuteAsync. Silently cutting a document in half is worse than
    // refusing it, so a raised cap that is still hit is reported via CommandResult.OutputTruncated.
    // Internal: the mTLS transport (HostShellOperations) keeps to the same default.
    internal const int MaxOutputChars = 1024 * 1024; // ~1 MB per stream
    private const string TruncationMarker = "… (Ausgabe gekürzt)";

    // Directory holding SSH connection-multiplexing control sockets. Reusing a master connection
    // across calls avoids a fresh TCP+auth handshake on every command (hundreds of ms each).
    private static readonly string ControlDir =
        Path.Combine(Path.GetTempPath(), "whiskers-ssh");

    public HostCommandExecutor(IServerConfigService serverConfigService, IDockerService docker, ILogger<HostCommandExecutor> logger,
        ISshKeyLeases? keyLeases = null)
    {
        _serverConfigService = serverConfigService;
        _docker = docker;
        _keyLeases = keyLeases;
        _logger = logger;
    }

    public async Task<CommandResult> ExecuteAsync(string serverId, string command, TimeSpan? timeout = null,
        CancellationToken ct = default, int? maxOutputChars = null)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            throw new ArgumentException("serverId cannot be null or empty", nameof(serverId));
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("command cannot be null or empty", nameof(command));

        var server = _serverConfigService.GetServer(serverId);
        if (server == null)
            return new CommandResult { ExitCode = -1, Error = $"Server '{serverId}' not found" };

        var effectiveTimeout = timeout ?? DefaultTimeout;
        // R1-57, fail closed on every transport: without a finite, positive timeout a command has no deadline (an
        // infinite one) or would be started before the deadline is refused (one CancelAfter rejects). Refused before
        // anything starts.
        if (!Whiskers.Utils.ExecutionTimeout.IsUsable(effectiveTimeout))
            throw new ArgumentOutOfRangeException(nameof(timeout), effectiveTimeout,
                "A host command needs a finite, positive timeout.");

        // Shell transport, chosen independently of the Docker connection:
        //   Local → nsenter into the host directly.
        //   TCP   → SSH-free: run the command in a one-shot privileged nsenter container over the
        //           mTLS Docker connection (no SSH key involved).
        //   else  → SSH, if an SSH host is configured (legacy / bootstrap).
        return server.ConnectionType switch
        {
            // CodeQL #23–#26: the secrets a command names (HostCommandSecrets) travel beside it, never in its text — the
            // local and the SSH transport deliver them here, the mTLS helper container gets them as its environment.
            ConnectionType.Local => await ExecuteLocalAsync(command, effectiveTimeout, ct, maxOutputChars),
            // Its output comes back through the Docker API, under the same cap.
            ConnectionType.TCP => await ExecuteViaDockerAsync(server.Id, command, effectiveTimeout, ct, maxOutputChars),
            _ when !string.IsNullOrWhiteSpace(server.SshHost)
                => await ExecuteSshAsync(server, command, effectiveTimeout, ct, maxOutputChars),
            _ => new CommandResult { ExitCode = -1, Error = $"No shell transport for server (ConnectionType={server.ConnectionType}, no SSH host configured)" }
        };
    }

    private async Task<CommandResult> ExecuteLocalAsync(string command, TimeSpan timeout, CancellationToken ct,
        int? maxOutputChars = null)
    {
        // Break out of the container's namespaces into the host, then hand the command verbatim to a
        // shell as a single argument. Passing it as one argv element (not a concatenated string) means
        // .NET does no word-splitting and the shell sees exactly what the caller wrote — pipes,
        // quotes, $vars and && all behave as intended.
        var args = LocalShellArguments(command);

        _logger.LogDebug("Executing local command via nsenter: {Command}", SecretRedactor.Redact(command));

        // nsenter and the host shell inherit the environment: a secret the command names reaches it there, not in argv.
        return await RunProcessAsync("nsenter", args, timeout, ct, environment: HostCommandSecrets.Current,
            maxOutputChars: maxOutputChars);
    }

    /// <summary>The <c>nsenter</c> arguments of a local host command: PID 1's namespaces, then <c>sh -c</c> with the
    /// command as one argv element. Shared with the image-level deploy test (R1-52), which runs exactly this
    /// in the built image.</summary>
    internal static string[] LocalShellArguments(string command) =>
        ["-t", "1", "-m", "-u", "-i", "-n", "-p", "--", "sh", "-c", command];

    // SSH-free shell for TCP+mTLS servers: drive a one-shot privileged nsenter container over the
    // mTLS Docker connection. Same host-namespace effect as ExecuteLocalAsync, but remote and
    // without any SSH key.
    private async Task<CommandResult> ExecuteViaDockerAsync(string serverId, string command, TimeSpan timeout,
        CancellationToken ct, int? maxOutputChars = null)
    {
        _logger.LogDebug("Executing host command on {ServerId} via mTLS Docker (nsenter container): {Command}", serverId, SecretRedactor.Redact(command));
        try
        {
            // R1-38: the caller's token reaches the helper container, which is killed when it fires. R1-57: the timeout
            // covers every Docker step (setup, run, output) and the clean-up has a short budget of its own after it.
            var (output, error, exitCode, truncated) = await _docker.RunHostShellAsync(command, serverId, timeout, ct, maxOutputChars);
            if (truncated)
                _logger.LogWarning(
                    "Output of a host command on {ServerId} exceeded {Cap} characters and was cut. A caller parsing this " +
                    "sees a malformed document, not a short one.", serverId, maxOutputChars is > 0 ? maxOutputChars.Value : MaxOutputChars);
            return new CommandResult { ExitCode = exitCode, Output = output, Error = error, OutputTruncated = truncated };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Defensive: RunHostShellAsync answers a caller's cancellation with a result, not an exception. Kept so an
            // implementation of IDockerService that throws instead is still reported as "effect unknown".
            _logger.LogWarning("Host command via Docker cancelled on {ServerId}", serverId);
            return new CommandResult { ExitCode = -1, Error = CancelledMessage };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Host command via Docker failed on {ServerId}", serverId);
            return new CommandResult { ExitCode = -1, Error = ex.Message };
        }
    }

    private async Task<CommandResult> ExecuteSshAsync(Models.ServerConfig server, string command, TimeSpan timeout,
        CancellationToken ct, int? maxOutputChars = null)
    {
        if (string.IsNullOrWhiteSpace(server.SshHost))
            return new CommandResult { ExitCode = -1, Error = "SSH host is not configured" };
        if (string.IsNullOrWhiteSpace(server.SshUser))
            return new CommandResult { ExitCode = -1, Error = "SSH user is not configured" };
        // Bootstrap auth: a transient root/SSH password (one-time onboarding) takes precedence;
        // otherwise the stored key. Password is fed to sshpass via the SSHPASS env var below.
        var usePassword = !string.IsNullOrEmpty(server.SshPassword);
        string? keyPath = null;
        if (!usePassword)
        {
            keyPath = _serverConfigService.GetSshKeyPath(server);
            if (string.IsNullOrWhiteSpace(keyPath))
                return new CommandResult { ExitCode = -1, Error = "SSH key not found for server" };
        }

        // R1-42 (INV-41, E-02): user, host and port become ssh operands. A user like "-oProxyCommand=…" would make the
        // destination token an option that runs a command on the Whiskers host, so they are checked before any process.
        try { _ = BuildSshArguments(server, keyPath, command); }
        catch (UnsafeOperandException ex) { return new CommandResult { ExitCode = -1, Error = ex.Message }; }

        if (usePassword) return await RunSshAsync(server, null, command, usePassword, timeout, ct, maxOutputChars);

        // Contract 0015 (D2): the key is sealed at rest; ssh reads it from a lease that is removed once ssh exited (with
        // ControlMaster, the master has authenticated by then). A key that cannot be opened is a reason, not a fallback.
        if (_keyLeases is null)
            return new CommandResult { ExitCode = -1, Error = "SSH keys are sealed at rest and no key lease service is configured." };
        SshKeyLease? lease;
        try { lease = await _keyLeases.AcquireAsync(server, ct); }
        catch (Whiskers.Services.Vault.SealedKeyException ex) { return new CommandResult { ExitCode = -1, Error = ex.Message }; }
        if (lease is null) return new CommandResult { ExitCode = -1, Error = "SSH key not found for server" };
        await using (lease)
            return await RunSshAsync(server, lease.Path, command, usePassword, timeout, ct, maxOutputChars);
    }

    private async Task<CommandResult> RunSshAsync(Models.ServerConfig server, string? keyPath, string command, bool usePassword,
        TimeSpan timeout, CancellationToken ct, int? maxOutputChars)
    {
        // The remote shell reads each secret the command names from standard input before it runs it (ssh forwards
        // no environment by default): the command text carries the names only.
        var secrets = HostCommandSecrets.Current;
        if (secrets.Count > 0) command = HostCommandSecrets.SshPrefix(secrets) + command;
        var input = secrets.Count > 0 ? HostCommandSecrets.StandardInput(secrets) : null;
        var args = BuildSshArguments(server, keyPath, command);

        try { Directory.CreateDirectory(ControlDir); } catch { /* best effort; ssh falls back to no mux */ }

        _logger.LogDebug("Executing SSH command on {Host} ({Auth}): {Command}",
            server.SshHost, usePassword ? "password" : "key", SecretRedactor.Redact(command));

        if (usePassword)
            // sshpass -e reads the password from SSHPASS — never on the command line / process list.
            return await RunProcessAsync("sshpass", new[] { "-e", "ssh" }.Concat(args), timeout, ct,
                environment: [new("SSHPASS", server.SshPassword!)], standardInput: input, maxOutputChars: maxOutputChars);

        return await RunProcessAsync("ssh", args, timeout, ct, standardInput: input, maxOutputChars: maxOutputChars);
    }

    /// <summary>The ssh argument list for one command (R1-42): every option first, then <c>--</c>, then the checked
    /// <c>user@host</c> destination and the command as one argv element. <paramref name="keyPath"/> null means password
    /// auth (the password itself never appears here). Throws <see cref="UnsafeOperandException"/> for a user, host or
    /// port that <see cref="CommandOperands"/> refuses.</summary>
    internal static List<string> BuildSshArguments(Models.ServerConfig server, string? keyPath, string command)
    {
        var destination = CommandOperands.SshDestination(server.SshUser, server.SshHost, server.SshPort);

        // TOFU host-key verification (HOCH-11 / ADR-0002) — shared policy with tunnel + terminal.
        var args = new List<string>(SshHostKeyPolicy.Options())
        {
            "-o", "ConnectTimeout=10",
            // Connection multiplexing: the first call opens a master, subsequent calls within
            // ControlPersist reuse it. %C is a safe hash of host/port/user, so no escaping concerns.
            "-o", "ControlMaster=auto",
            "-o", "ControlPersist=60s",
            "-o", $"ControlPath={Path.Combine(ControlDir, "cm-%C")}",
            "-p", server.SshPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (keyPath is null)
        {
            args.AddRange(new[] { "-o", "PreferredAuthentications=password", "-o", "PubkeyAuthentication=no", "-o", "NumberOfPasswordPrompts=1" });
        }
        else
        {
            args.Add("-i");
            args.Add(keyPath);
        }
        // "--" ends ssh's options: the destination and the command are operands whatever they contain.
        args.Add("--");
        args.Add(destination);
        // The command is a single argv element: ssh forwards it verbatim to the remote login shell,
        // so a full shell command string (pipes, redirects, &&) works as written.
        args.Add(command);
        return args;
    }

    private static void ObserveFaults(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>Test seam: what the standard output is read through (the stream itself in production).
    /// <c>HostShellDeadlineTests</c> makes a read fault after the start with it.</summary>
    internal Func<TextReader, TextReader> OutputReader { get; init; } = static reader => reader;

    /// <summary>Runs a process and collects its output under <paramref name="timeout"/> (internal for
    /// <c>HostShellDeadlineTests</c>, which drives it with a real process).</summary>
    internal async Task<CommandResult> RunProcessAsync(string fileName, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken ct,
        IReadOnlyList<KeyValuePair<string, string>>? environment = null, int? maxOutputChars = null,
        string? standardInput = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = standardInput is not null,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        Whiskers.Utils.SecretEnvironment.Scrub(psi);   // R1-43: no VPN key in a child's environment
        foreach (var (key, value) in environment ?? [])
            psi.Environment[key] = value;

        // R1-57: the deadline is set up before the process starts, so a timeout it refuses never leaves a started
        // process behind that is reported as "failed to start".
        if (!Whiskers.Utils.ExecutionTimeout.IsUsable(timeout))
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "A host command needs a finite, positive timeout.");
        if (ct.IsCancellationRequested)
            return new CommandResult { ExitCode = -1, Error = "Command cancelled before it started" };

        using var process = new Process { StartInfo = psi };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        var started = false;
        Task<(string Text, bool Truncated)>? stdoutTask = null, stderrTask = null;
        try
        {
            process.Start();
            started = true;
            if (standardInput is not null)
            {
                // A few lines (the secrets a command names, HostCommandSecrets): far below a pipe's buffer, so the write
                // does not wait for the command to read. Closed at once, so a read beyond them ends instead of waiting.
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), cts.Token);
                process.StandardInput.Close();
            }

            var cap = maxOutputChars is > 0 ? maxOutputChars.Value : MaxOutputChars;
            stdoutTask = ReadCappedAsync(OutputReader(process.StandardOutput), cap, cts.Token);
            // stderr keeps the default cap regardless: a raised cap is granted for the document a caller
            // wants to read, not for whatever the command decides to complain about.
            stderrTask = ReadCappedAsync(process.StandardError, MaxOutputChars, cts.Token);

            var exited = false;
            try
            {
                await process.WaitForExitAsync(cts.Token);
                exited = true;
                // R1-57: the reads are awaited against the deadline as well. They take the token, but a pipe read need
                // not honour it (Windows), and a process the command left running in the background can hold the pipe
                // open long after the command itself exited.
                var stdout = await stdoutTask.WaitAsync(cts.Token);
                var stderr = await stderrTask.WaitAsync(cts.Token);

                if (stdout.Truncated)
                    _logger.LogWarning(
                        "Output of {FileName} exceeded {Cap} characters and was cut. A caller parsing this " +
                        "sees a malformed document, not a short one.", fileName, cap);

                return new CommandResult
                {
                    ExitCode = process.ExitCode,
                    Output = stdout.Text,
                    Error = stderr.Text,
                    OutputTruncated = stdout.Truncated
                };
            }
            catch (OperationCanceledException)
            {
                // Cancelled — by our timeout (CancelAfter) OR by the caller's token. Either way kill the
                // whole process tree so an aborted `ufw disable` / `systemctl stop` can't keep running,
                // and observe the read tasks so they don't fault unobserved.
                var timedOut = !ct.IsCancellationRequested;
                if (!exited)
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                    // R1-57: with the command killed the pipes close, but a process it started outside its tree can keep
                    // them open — the reads are awaited for the drain budget at most.
                    try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(DrainBudget); } catch { /* best effort */ }
                }
                // Reads given up on fault once the process (and its streams) is disposed: observed, never unobserved.
                ObserveFaults(stdoutTask);
                ObserveFaults(stderrTask);

                if (exited)
                {
                    // The command itself finished; something it left running kept its output open. Its exit code is
                    // known, its output is not — reported as such, not as a timeout of the command.
                    // The arguments are not logged: they may carry what the command was given (an SSH destination,
                    // the command text), and the exit code and program name are enough to find the run.
                    _logger.LogWarning("Output of {FileName} stayed open after it exited with code {ExitCode}",
                        fileName, process.ExitCode);
                    return new CommandResult
                    {
                        ExitCode = -1,
                        Error = timedOut
                            ? $"Command exited with code {process.ExitCode}, but a process it left running kept its output open past {Seconds(timeout)}s; the output was not read"
                            : $"Command exited with code {process.ExitCode}, but reading its output was cancelled"
                    };
                }

                if (timedOut)
                {
                    _logger.LogWarning("Command timed out after {Timeout}: {FileName} {Arguments}",
                        timeout, fileName, SecretRedactor.Redact(string.Join(' ', psi.ArgumentList)));
                    return new CommandResult { ExitCode = -1, Error = $"Command timed out after {Seconds(timeout)}s — its effect is unknown" };
                }

                _logger.LogWarning("Command cancelled: {FileName}", fileName);
                return new CommandResult { ExitCode = -1, Error = CancelledMessage };
            }
        }
        catch (Exception ex) when (!started)
        {
            _logger.LogError(ex, "Failed to start process {FileName}", fileName);
            return new CommandResult { ExitCode = -1, Error = ex.Message };
        }
        catch (Exception ex)
        {
            // R1-57: an error after the start (a read faulted) — the command ran, or still runs. It is stopped and
            // reported as such, never as "failed to start".
            var exited = false;
            try
            {
                exited = process.HasExited;
                if (!exited) process.Kill(entireProcessTree: true);
            }
            catch { /* best effort */ }
            // The other read is cancelled (a process outside the killed tree may hold its pipe open) and, like the one
            // that failed, observed — never unobserved.
            try { cts.Cancel(); } catch { /* best effort */ }
            if (stdoutTask is not null) ObserveFaults(stdoutTask);
            if (stderrTask is not null) ObserveFaults(stderrTask);
            _logger.LogError(ex, "Process {FileName} failed after it started", fileName);
            var cause = SecretRedactor.Redact($"{ex.GetType().Name}: {ex.Message}");
            return new CommandResult
            {
                ExitCode = -1,
                Error = exited
                    ? $"Command finished with exit code {process.ExitCode}, but its output could not be read ({cause})"
                    : $"Command failed after it was started — its effect is unknown ({cause})"
            };
        }
    }

    // Reads a stream but buffers at most `cap` characters; any further output is read and discarded (so the
    // child process never blocks on a full pipe) and a marker is appended. Applies to every caller of
    // RunProcessAsync (local nsenter + SSH) and to the logs of the mTLS helper container (DockerClientHostShell),
    // so firewall/nginx/systemd/etc. are all capped.
    //
    // Returns WHETHER it cut anything, and that return value is the point: the marker alone is a human
    // courtesy that a parser reads as garbage. The Trivy scanner reported the marker's first byte as a JSON
    // syntax error for months, which pointed at the parser instead of at the limit.
    // Takes a TextReader rather than the StreamReader the process hands it: nothing here needs a stream, and
    // the wider type lets the cap be exercised directly instead of through a process that cannot run in a test.
    internal static async Task<(string Text, bool Truncated)> ReadCappedAsync(TextReader reader, int cap,
        CancellationToken ct)
    {
        var buffer = new char[8192];
        var sb = new System.Text.StringBuilder();
        var truncated = false;
        var cutBeforeWhitespace = false;

        int read;
        while ((read = await reader.ReadAsync(buffer, ct)) > 0)
        {
            if (!truncated)
            {
                var remaining = cap - sb.Length;
                if (read <= remaining)
                {
                    sb.Append(buffer, 0, read);
                }
                else
                {
                    if (remaining > 0)
                        sb.Append(buffer, 0, remaining);
                    // The first character beyond the cap: whitespace there means the kept text ends on a complete token.
                    cutBeforeWhitespace = char.IsWhiteSpace(buffer[Math.Max(remaining, 0)]);
                    truncated = true;
                }
            }
            // Once truncated, keep draining the stream to unblock the writer but store nothing.
        }

        if (truncated)
        {
            // The cut falls anywhere — also inside a credential (https://user:secr…), where no redaction pattern can
            // recognise what is left (R1-24). The incomplete last line goes (or the incomplete last word, for one
            // long line); text without any boundary (a minified document) is dropped whole — fail closed, the
            // caller sees OutputTruncated.
            var kept = cutBeforeWhitespace ? sb.ToString() : Whiskers.Utils.ShellUtils.DropIncompleteTail(sb.ToString());
            sb.Clear().Append(kept).Append('\n').Append(TruncationMarker);
        }

        return (sb.ToString(), truncated);
    }
}
