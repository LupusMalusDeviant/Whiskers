using ModelContextProtocol.Server;
using Whiskers.Models;
using System.ComponentModel;
using Microsoft.AspNetCore.Http;
using Whiskers.Models.Cve;
using Whiskers.Services.Cve;
using Whiskers.Services.Mcp;
using Whiskers.Services.ServerConfig;

namespace Whiskers.Mcp.Tools;

[McpServerToolType]
public class CveTools
{
    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("Get a CVE summary across all servers: per-server counts of CVE findings (OS + all containers) broken down by severity.")]
    public static string GetCveSummary(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ICveFindingsStore store,
        IServerConfigService serverConfig,
        Microsoft.Extensions.Options.IOptionsMonitor<Whiskers.Configuration.CveMonitorSettings> settings)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "get_cve_summary");
        if (denied != null) return denied;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("CVE summary (latest scan results):");
        if (store.LastScanAt is null)
            sb.AppendLine("  (no scan completed yet — the CVE monitor may be disabled or still warming up)");
        else
            sb.AppendLine($"  Last scan: {store.LastScanAt:yyyy-MM-dd HH:mm:ss} UTC | scanning now: {store.IsScanning}");

        foreach (var s in serverConfig.GetServers())
        {
            var sum = store.SummarizeServer(s.Id);
            if (sum.TotalCount == 0)
            {
                // Zero findings is only good news when every target was scanned.
                var verdict = sum switch
                {
                    { TargetCount: 0 } => "unknown — no scan results",
                    { FailedTargetCount: 0 } => "no findings",
                    _ when sum.FailedTargetCount == sum.TargetCount =>
                        $"unknown — the last scan of all {sum.TargetCount} target(s) failed",
                    _ => $"unknown — the last scan of {sum.FailedTargetCount} of {sum.TargetCount} target(s) failed, nothing found in the others"
                };
                sb.AppendLine($"  - {s.Name} ({s.Id}): {verdict}");
                continue;
            }
            sb.AppendLine(
                $"  - {s.Name} ({s.Id}): total {sum.TotalCount} " +
                $"(C:{sum.CriticalCount} H:{sum.HighCount} M:{sum.MediumCount} L:{sum.LowCount})");
        }

        // Which targets are running on old data, by name. The /metrics series deliberately counts stale
        // targets per server without a container label — a container label across a large fleet multiplies the
        // series into the thousands — so the number there says THAT something is stale and this says WHAT.
        // Without this half, an operator sees a count above zero and has nowhere to go with it.
        var stale = Whiskers.Services.Cve.CveMetrics.StaleTargets(
            // R1-41: the interval the CVE loop keeps, not the raw (possibly invalid, reloaded) value.
            store.GetAll(), Whiskers.Configuration.IntervalValidation.CveCheckInterval(
                httpContextAccessor.HttpContext?.RequestServices, settings.CurrentValue),
            DateTime.UtcNow);
        if (stale.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Targets running on stale data — their last scan failed, so these findings are old:");
            foreach (var t in stale)
                sb.AppendLine($"  ! {t.ServerId} / {t.Target}: last scanned {t.Age.TotalDays:F1} day(s) ago");
            sb.AppendLine("  A failed scan keeps the previous results on purpose (no false all-clear), so " +
                          "these look identical to fresh ones apart from their age.");
        }

        // Named, not just counted: a failure count with no target is a number an operator cannot act on.
        var failed = Whiskers.Services.Cve.CveMetrics.FailedTargets(store.GetAll());
        if (failed.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Targets whose last scan FAILED — their counts above mean \"unknown\", not \"clean\":");
            foreach (var f in failed)
                sb.AppendLine($"  ! {f.ServerId} / {f.Target}: {f.Error} ({f.KnownFindings} finding(s) on record)");
        }

        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("List DE-DUPLICATED CVEs across the whole fleet: one entry per CVE-ID with every affected server/container behind it, how long it has been open, and whether a fix exists. Use this instead of the per-target tools to avoid duplicate CVEs.")]
    public static async Task<string> ListCveGroups(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ICveFindingsStore store,
        ICveAgeStore ageStore,
        IServerConfigService serverConfig,
        [Description("Min severity to include: Low, Medium, High, Critical (default High)")] string minSeverity = "High",
        [Description("Only CVEs that have an available fix (default false)")] bool fixableOnly = false,
        [Description("Max CVEs to return (default 60)")] int limit = 60)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "list_cve_groups");
        if (denied != null) return denied;

        var threshold = ParseSeverity(minSeverity);
        var firstSeen = await ageStore.GetFirstSeenAsync();
        var names = serverConfig.GetServers().ToDictionary(s => s.Id, s => s.Name);
        var groups = store.BuildGroups(firstSeen, names)
            .Where(g => g.Severity >= threshold)
            .Where(g => !fixableOnly || g.HasFix)
            .ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"De-duplicated CVEs (severity >= {threshold}{(fixableOnly ? ", fixable only" : "")}): {groups.Count} unique");
        if (store.LastScanAt is { } last) sb.AppendLine($"Last scan: {last:yyyy-MM-dd HH:mm} UTC");
        foreach (var g in groups.Take(Math.Clamp(limit, 1, 500)))
        {
            var days = Math.Max(0, (int)g.OpenFor.TotalDays);
            var targets = string.Join(", ", g.Affected
                .Select(a => a.Source == CveSource.Os ? $"{a.ServerName}/OS" : $"{a.ServerName}/{a.TargetLabel}")
                .Distinct().Take(8));
            if (g.Affected.Select(a => a.Source == CveSource.Os ? $"{a.ServerName}/OS" : $"{a.ServerName}/{a.TargetLabel}").Distinct().Count() > 8)
                targets += ", …";
            sb.AppendLine(
                $"- [{g.Severity}] {g.CveId} | open {days}d | {(g.HasFix ? "FIX available" : "no fix")} | " +
                $"{g.InstanceCount} instance(s) on {g.ServerCount} server(s): {targets}");
        }
        if (groups.Count > limit) sb.AppendLine($"… +{groups.Count - limit} more (raise limit)");
        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("Get the CVE findings for the host OS on one server (pending security updates and the CVE IDs they address).")]
    public static string GetServerCves(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ICveFindingsStore store,
        [Description("Server ID")] string serverId,
        [Description("Min severity to include: Low, Medium, High, Critical (default Low)")] string minSeverity = "Low")
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "get_server_cves");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId)) return "Server ID is required.";

        var threshold = ParseSeverity(minSeverity);
        var result = store.Get(serverId, null);
        if (result == null) return $"No OS scan recorded yet for server '{serverId}'.";
        if (!string.IsNullOrEmpty(result.Error))
            return $"OS scan error for '{serverId}': {result.Error}";

        var findings = result.Findings
            .Where(f => f.Severity >= threshold)
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Package)
            .ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"OS CVE findings for server '{serverId}' (scanned {result.ScannedAt:yyyy-MM-dd HH:mm} UTC):");
        sb.AppendLine($"  {findings.Count} finding(s) at severity >= {threshold}");
        foreach (var f in findings.Take(80))
        {
            var fix = string.IsNullOrEmpty(f.FixedVersion) ? "(no fix yet)" : f.FixedVersion;
            sb.AppendLine($"  - [{f.Severity}] {f.CveId} | {f.Package} {f.InstalledVersion ?? "?"} → {fix}");
        }
        if (findings.Count > 80) sb.AppendLine($"  ... +{findings.Count - 80} more");
        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("Get the CVE findings for a specific container image on a server.")]
    public static string GetContainerCves(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ICveFindingsStore store,
        [Description("Container ID")] string containerId,
        [Description("Server ID")] string serverId,
        [Description("Min severity to include: Low, Medium, High, Critical (default Low)")] string minSeverity = "Low")
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "get_container_cves");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(containerId)) return "Container ID is required.";
        if (string.IsNullOrWhiteSpace(serverId)) return "Server ID is required.";

        var threshold = ParseSeverity(minSeverity);
        var result = store.Get(serverId, containerId);
        if (result == null) return $"No CVE scan recorded for container '{containerId}' on '{serverId}'.";
        if (!string.IsNullOrEmpty(result.Error))
            return $"Container scan error: {result.Error}";

        var findings = result.Findings
            .Where(f => f.Severity >= threshold)
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Package)
            .ToList();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(
            $"CVE findings for container '{result.ContainerName ?? containerId}' " +
            $"(image {result.Image}, scanned {result.ScannedAt:yyyy-MM-dd HH:mm} UTC):");
        sb.AppendLine($"  {findings.Count} finding(s) at severity >= {threshold}");
        foreach (var f in findings.Take(80))
        {
            var fix = string.IsNullOrEmpty(f.FixedVersion) ? "(no fix yet)" : f.FixedVersion;
            var title = string.IsNullOrEmpty(f.Title) ? "" : $" — {f.Title}";
            sb.AppendLine($"  - [{f.Severity}] {f.CveId} | {f.Package} {f.InstalledVersion ?? "?"} → {fix}{title}");
        }
        if (findings.Count > 80) sb.AppendLine($"  ... +{findings.Count - 80} more");
        return sb.ToString();
    }

    private static CveSeverity ParseSeverity(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "critical" => CveSeverity.Critical,
        "high" => CveSeverity.High,
        "medium" => CveSeverity.Medium,
        "low" => CveSeverity.Low,
        _ => CveSeverity.Low
    };
}
