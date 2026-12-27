using Bunit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using Whiskers.Components.Pages;
using Whiskers.Configuration;
using Whiskers.Mcp.Tools;
using Whiskers.Models;
using Whiskers.Models.Cve;
using Whiskers.Services.Auth;
using Whiskers.Services.Cve;
using Whiskers.Services.Mutations;
using Whiskers.Services.ServerConfig;

namespace Whiskers.Tests.ComponentTests;

/// <summary>
/// "No findings" is a verdict and needs a scan that worked. The server card on /cves and <c>get_cve_summary</c> looked
/// only at the number of findings, so a server whose every scan had failed, and one that was never scanned, both read
/// like a clean one. The error stood in the log alone.
/// </summary>
public class CveFailedScanCardTests : BunitContext, IAsyncLifetime
{
    private const string NoFindings = "No findings";
    private const string NoResults = "No scan results";

    private static readonly ServerConfig Edge = new() { Id = "edge", Name = "Edge", Enabled = true };

    private readonly string _file = Path.Combine(Path.GetTempPath(), "whiskers-cve-card-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly CveFindingsStore _store;

    public CveFailedScanCardTests()
    {
        _store = new CveFindingsStore(persistPath: _file);
        Services.AddLogging();
        Services.AddMudServices();
        Services.AddSingleton<IStringLocalizer<SharedResource>>(ReadinessTexts.English);
        Services.AddSingleton<ICurrentUserService>(new ServersPauseResumeRoleTests.MutableUser(AppRole.Viewer));
        Services.AddSingleton<ICveMonitorService>(new NoopCveMonitorService());
        Services.AddSingleton<ICveFindingsStore>(_store);
        Services.AddSingleton<ICveAgeStore>(new NoopCveAgeStore());
        Services.AddSingleton<IServerConfigService>(new FakeServerConfig(Edge));
        Services.AddSingleton<IOptionsMonitor<CveMonitorSettings>>(new StaticOptionsMonitor<CveMonitorSettings>(new CveMonitorSettings { Enabled = true }));
        Services.AddSingleton(CveListingFailureTests.ScriptedProxy<Whiskers.Modules.IModuleRegistry>.Create(new() { ["IsEnabled"] = _ => true }));
        Services.AddSingleton(NullProxy<IUiMutationRunner>.Create());
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    // MudBlazor services dispose only asynchronously; dispose the container that way.
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    private void Scanned(string container, int findings = 0, string? error = null) => _store.Set(new CveScanResult
    {
        ServerId = Edge.Id,
        Source = CveSource.Container,
        ContainerId = container,
        ContainerName = container,
        Error = error,
        Findings = Enumerable.Range(1, findings).Select(i => new CveFinding
        {
            CveId = $"CVE-2026-{i:0000}", Severity = CveSeverity.High, ServerId = Edge.Id, ContainerId = container, ContainerName = container,
        }).ToList(),
    });

    private string Card()
    {
        var page = Render<Cves>();
        return page.FindAll(".mud-paper").First(p => p.TextContent.Contains(Edge.Name)).TextContent;
    }

    /// <summary>The line of the server in the MCP answer.</summary>
    private string McpLine()
    {
        var context = new DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                Array.Empty<System.Security.Claims.Claim>(), AuthConstants.AuthDisabledScheme))
        };
        return CveTools.GetCveSummary(new HttpContextAccessor { HttpContext = context }, null!, _store, new FakeServerConfig(Edge),
                new StaticOptionsMonitor<CveMonitorSettings>(new CveMonitorSettings()))
            .Split('\n').Single(l => l.Contains("(edge):")).Trim();
    }

    [Fact]
    public void A_server_whose_every_scan_failed_does_not_read_as_clean()
    {
        Scanned("web", error: "trivy exit 2");
        Scanned("api", error: "trivy exit 2");

        var card = Card();
        Assert.DoesNotContain(NoFindings, card);
        Assert.Contains("Scan failed: 2 of 2 targets", card);
        Assert.Equal("- Edge (edge): unknown — the last scan of all 2 target(s) failed", McpLine());
    }

    [Fact]
    public void A_server_that_was_never_scanned_does_not_read_as_clean()
    {
        var card = Card();
        Assert.DoesNotContain(NoFindings, card);
        Assert.Contains(NoResults, card);
        Assert.Equal("- Edge (edge): unknown — no scan results", McpLine());
    }

    [Fact]
    public void A_partly_failed_scan_without_findings_is_not_a_clean_server()
    {
        Scanned("web");
        Scanned("api", error: "trivy exit 2");

        var card = Card();
        Assert.DoesNotContain(NoFindings, card);
        Assert.Contains("Scan failed: 1 of 2 targets", card);
        Assert.Equal("- Edge (edge): unknown — the last scan of 1 of 2 target(s) failed, nothing found in the others", McpLine());
    }

    [Fact]
    public void Findings_do_not_hide_a_failed_scan()
    {
        Scanned("web", findings: 3);
        Scanned("api", error: "trivy exit 2");

        var card = Card();
        Assert.Contains("H: 3", card);
        Assert.Contains("Scan failed: 1 of 2 targets", card);
    }

    [Fact]
    public void A_clean_scan_still_reads_as_clean()
    {
        Scanned("web");

        var card = Card();
        Assert.Contains(NoFindings, card);
        Assert.DoesNotContain("Scan failed", card);
        Assert.Equal("- Edge (edge): no findings", McpLine());
    }
}
