using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whiskers.Configuration;
using Whiskers.Services.Cve;
using Whiskers.Services.Server;

namespace Whiskers.Tests;

public class OsCveScannerLocaleTests
{
    private sealed class CapturingExecutor : IHostCommandExecutor
    {
        public readonly List<string> Commands = new();
        public CommandResult Answer { get; init; } = new() { ExitCode = 0, Output = "", Error = "" };
        public Task<CommandResult> ExecuteAsync(string serverId, string command, TimeSpan? timeout = null,
            CancellationToken ct = default, int? maxOutputChars = null)
        {
            Commands.Add(command);
            return Task.FromResult(Answer);
        }
    }

    private sealed class StubMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [Fact]
    public async Task AptCommands_ForceCLocale()
    {
        var exec = new CapturingExecutor();
        var scanner = new OsCveScanner(exec, new StubMonitor<CveMonitorSettings>(new CveMonitorSettings()),
            NullLogger<OsCveScanner>.Instance);

        await scanner.ScanAsync("local");

        // Every issued apt command must force the C locale, else the upgradable regex silently misses
        // on non-English hosts (the German "[aktualisierbar von: …]" bug → 0 findings).
        Assert.NotEmpty(exec.Commands);
        Assert.All(exec.Commands, c => Assert.StartsWith("LC_ALL=C.UTF-8 ", c));
    }

    [Fact]
    public async Task A_cut_package_list_is_a_failed_scan_not_a_shorter_one()
    {
        var exec = new CapturingExecutor
        {
            Answer = new CommandResult
            {
                Output = $"{OsCveScanner.AptPresentMarker}\ncurl/noble-security 8.5.0-2ubuntu10.10 amd64 [upgradable from: 8.5.0-2ubuntu10.9]\n",
                OutputTruncated = true,
            },
        };
        var scanner = new OsCveScanner(exec, new StubMonitor<CveMonitorSettings>(new CveMonitorSettings()),
            NullLogger<OsCveScanner>.Instance);

        var result = await scanner.ScanAsync("local");

        Assert.Contains("cut", result.Error);
        Assert.Empty(result.Findings);
    }
}
