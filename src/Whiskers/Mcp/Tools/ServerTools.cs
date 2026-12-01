using ModelContextProtocol.Server;
using Whiskers.Models;
using System.ComponentModel;
using Whiskers.Services.Docker;
using Whiskers.Services.Server;
using Whiskers.Services.ServerConfig;
using Whiskers.Services.Mcp;
using Whiskers.Services.AuditLog;
using Whiskers.Utils;
using Microsoft.AspNetCore.Http;
using Whiskers.Services.Mutations;

namespace Whiskers.Mcp.Tools;

[McpServerToolType]
public partial class ServerTools
{
    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Renew the mTLS certificate of a server's Docker proxy (ghostunnel). A new key is generated on the host, " +
        "step-ca signs it, and the proxy restarts with it. If Whiskers cannot reach the host with the new certificate, the host " +
        "restores the previous one by itself after 3 minutes. Admin only.")]
    public static async Task<string> RenewMtlsCertificate(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        Whiskers.Services.Certificates.IMtlsCertificateService certificates,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        // R1-37: every refusal fails the operation; a failed renewal fails it through the audit report below.
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "renew_mtls_certificate");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");

        var result = await certificates.RenewAsync(serverId, cancellationToken);
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "certificate.renew_mtls", "server", serverId, serverId,
            details: result.Message, serverId: serverId, success: result.Success);
        return result.Message;
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Move one server from the fleet's shared mTLS client credential to its own (per-host identity " +
        "whiskers-client-<id>-g<n>). Issues the credential, lets the host's proxy admit it besides the old one, switches " +
        "Whiskers to it, then narrows the proxy to the new identity after proving the shared one is refused. Every host step " +
        "rolls back by itself after 3 minutes unless confirmed through the new credential; a second call resumes. One server " +
        "per call. Admin only.")]
    public static async Task<string> MigrateMtlsClientCredential(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        Whiskers.Services.Certificates.IMtlsCertificateService certificates,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "migrate_mtls_client_credential");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");

        var result = await certificates.MigrateClientAsync(serverId, null, cancellationToken);
        var message = ClientCredentialMessage(result);
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "mtls.client_migrate", "server", serverId, serverId,
            details: message, serverId: serverId, success: result.Ok);
        return message;
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Renew a migrated server's own mTLS client certificate. rotate=false: a new key and " +
        "certificate under the same identity, the host is unchanged. rotate=true: the next generation; the host's proxy is " +
        "widened, Whiskers switches, and the proxy is narrowed so the old certificate is refused there. Guarded like the " +
        "migration. Admin only.")]
    public static async Task<string> RenewMtlsClientCredential(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        Whiskers.Services.Certificates.IMtlsCertificateService certificates,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("true = next generation (the old certificate is refused afterwards); false = same identity")] bool rotate = false,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "renew_mtls_client_credential");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");

        var result = await certificates.RenewClientAsync(serverId, rotate, cancellationToken);
        var message = ClientCredentialMessage(result);
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "mtls.client_renew", "server", serverId, serverId,
            details: message, serverId: serverId, success: result.Ok);
        return message;
    }

    private static string ClientCredentialMessage(Whiskers.Services.Certificates.MtlsClientMigrationResult result) =>
        result.Ok
            ? $"Done: the server uses its own client identity {result.Identity?.CommonName} (generation {result.Identity?.Generation})."
            : $"Stopped in phase '{result.Phase}': {result.Error}";

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("List all configured servers with their connection type and status. Optionally filter by a group or tag (case-insensitive) to narrow a large fleet.")]
    public static async Task<string> ListServers(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        IDockerService docker,
        IServerConfigService serverConfig,
        [Description("Optional group name or tag to filter by (case-insensitive). Omit to list all servers.")] string? tag = null,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "list_servers");
        if (denied != null) return denied;
        var servers = serverConfig.GetEnabledServers();
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var t = tag.Trim();
            servers = servers
                .Where(s => string.Equals(s.Group, t, StringComparison.OrdinalIgnoreCase)
                            || s.Tags.Any(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
        var infos = await docker.GetAllServerSystemInfoAsync(cancellationToken);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(tag)
            ? $"Configured servers ({servers.Count}):"
            : $"Configured servers matching '{tag}' ({servers.Count}):");
        foreach (var server in servers)
        {
            var info = infos.GetValueOrDefault(server.Id);
            var org = new List<string>();
            if (!string.IsNullOrEmpty(server.Group)) org.Add($"Group: {server.Group}");
            if (server.Tags.Count > 0) org.Add($"Tags: {string.Join(", ", server.Tags)}");
            var orgSuffix = org.Count > 0 ? $" [{string.Join("; ", org)}]" : "";
            sb.AppendLine($"- {server.Name} (ID: {server.Id}, Type: {server.ConnectionType}){orgSuffix}");
            if (server.ConnectionType == Whiskers.Models.ConnectionType.Kubernetes)
                sb.AppendLine("  Kubernetes cluster — pods are shown on the dashboard (workload provider); MCP tool coverage follows in Track B.3.");
            else if (info?.IsReachable == true)
                sb.AppendLine(info.HostLoadKnown
                    ? $"  OS: {info.OperatingSystem}, CPU: {info.CpuCount} cores ({info.CpuUsagePercent:F1}%), RAM: {info.MemoryUsedBytes / 1073741824.0:F1}/{info.MemoryTotalBytes / 1073741824.0:F1} GB, Docker: {info.DockerVersion}, Containers: {info.ContainersRunning}/{info.ContainersTotal}"
                    : $"  OS: {info.OperatingSystem}, CPU: {info.CpuCount} cores (load not measured), RAM: not measured/{info.MemoryTotalBytes / 1073741824.0:F1} GB, Docker: {info.DockerVersion}, Containers: {info.ContainersRunning}/{info.ContainersTotal}");
            else
                sb.AppendLine($"  Status: Unreachable - {info?.Error ?? "unknown"}");
        }
        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("Get detailed system information for a server (OS, CPU, RAM, disk, Docker version, containers).")]
    public static async Task<string> GetServerInfo(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        IDockerService docker,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "get_server_info");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId))
            return "Server ID is required.";

        var info = await docker.GetServerSystemInfoAsync(serverId, cancellationToken);
        if (!info.IsReachable) return $"Server unreachable: {info.Error}";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Server: {info.ServerName} ({serverId})");
        sb.AppendLine($"OS: {info.OperatingSystem}");
        sb.AppendLine($"Kernel: {info.KernelVersion}");
        sb.AppendLine($"Architecture: {info.Architecture}");
        if (info.HostLoadKnown)
        {
            sb.AppendLine($"CPU: {info.CpuCount} cores, {info.CpuUsagePercent:F1}% used");
            sb.AppendLine($"Memory: {info.MemoryUsedBytes / 1073741824.0:F1} GB / {info.MemoryTotalBytes / 1073741824.0:F1} GB ({info.MemoryUsedPercent:F1}%)");
        }
        else
        {
            sb.AppendLine($"CPU: {info.CpuCount} cores, load not measured completely this time");
            sb.AppendLine($"Memory: not measured / {info.MemoryTotalBytes / 1073741824.0:F1} GB");
        }
        sb.AppendLine($"Docker: {info.DockerVersion}");
        sb.AppendLine($"Containers: {info.ContainersRunning} running / {info.ContainersTotal} total");
        sb.AppendLine($"Images: {info.ImagesCount}");
        sb.AppendLine($"IP: {info.IpAddress}");
        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Execute a shell command on a server. Use with caution.")]
    public static async Task<string> ExecuteCommand(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        IHostCommandExecutor executor,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("Shell command to execute")] string command,
        [Description("Timeout in seconds (default 30, max 600)")] int timeoutSeconds = 30)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "execute_command");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");
        if (string.IsNullOrWhiteSpace(command))
            return MutationScope.Fail("Command is required.");

        if (timeoutSeconds <= 0 || timeoutSeconds > 600)
            timeoutSeconds = 30;

        // Cap per-stream output so a chatty command can't blow up the model context.
        const int maxStreamChars = 50_000;

        var result = await executor.ExecuteMutationAsync(serverId, command, TimeSpan.FromSeconds(timeoutSeconds));
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        // The command is a payload: the audit log keeps only its length (R1-24) — no pattern knows every credential
        // syntax a shell line can carry (curl -u user:pass, …). The executed command is unchanged.
        var withheldCommand = SinkRedaction.Withheld(command);
        await auditLog.LogAsync(actor, actorType, "command.execute", "command", withheldCommand, withheldCommand, details: $"Exit code: {result.ExitCode}", serverId: serverId, success: result.ExitCode == 0);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Exit code: {result.ExitCode}");
        if (!string.IsNullOrEmpty(result.Output))
            sb.AppendLine($"Output:\n{ShellUtils.Truncate(result.Output, maxStreamChars)}");
        if (!string.IsNullOrEmpty(result.Error))
            sb.AppendLine($"Errors:\n{ShellUtils.Truncate(result.Error, maxStreamChars)}");
        if (result.ExitCode != 0)
            MutationScope.Fail($"Exit code: {result.ExitCode}");
        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("List firewall (UFW) rules on a server.")]
    public static async Task<string> ListFirewallRules(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        IFirewallService firewall,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "list_firewall_rules");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId))
            return "Server ID is required.";

        var status = await firewall.GetStatusAsync(serverId, cancellationToken);
        if (!status.Active) return "Firewall is inactive.";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Firewall: Active ({status.Rules.Count} rules)");
        foreach (var rule in status.Rules)
            sb.AppendLine($"  [{rule.Number}] {rule.Port} {rule.Action} {rule.Direction} from {rule.From}");
        return sb.ToString();
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Add a firewall rule (UFW) to allow or deny traffic on a port.")]
    public static async Task<string> AddFirewallRule(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        IFirewallService firewall,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("Port number or range (e.g. '80', '8000:9000')")] string port,
        [Description("Protocol: tcp, udp, or any (both)")] string protocol = "tcp",
        [Description("Action: allow or deny")] string action = "allow",
        [Description("Source IP/CIDR (optional, e.g. '192.168.1.0/24')")] string? from = null)
    {
        // R1-37: every refusal fails the operation; a failed ufw call fails it through the audit report below.
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "add_firewall_rule");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");
        if (string.IsNullOrWhiteSpace(port))
            return MutationScope.Fail("Port is required.");

        // The firewall service accepts tcp, udp and any; "both" was offered here but always refused there.
        protocol = protocol.ToLowerInvariant() is "both" ? "any" : protocol.ToLowerInvariant();
        var validProtocols = new[] { "tcp", "udp", "any" };
        if (!validProtocols.Contains(protocol))
            return MutationScope.Fail($"Invalid protocol '{protocol}'. Must be one of: tcp, udp, any.");

        action = action.ToLowerInvariant();
        var validActions = new[] { "allow", "deny" };
        if (!validActions.Contains(action))
            return MutationScope.Fail($"Invalid action '{action}'. Must be one of: allow, deny.");

        var result = await firewall.AddRuleAsync(serverId, port, protocol, action, from);
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        var ruleDesc = $"{action} {port}/{protocol}" + (from != null ? $" from {from}" : "");
        await auditLog.LogAsync(actor, actorType, "firewall.add", "firewall", ruleDesc, ruleDesc, serverId: serverId, success: result.Success);
        return result.Success
            ? $"Rule added: {action} {port}/{protocol}" + (from != null ? $" from {from}" : "")
            : $"Failed: {result.Error}";
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Remove a firewall rule by its number.")]
    public static async Task<string> RemoveFirewallRule(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        IFirewallService firewall,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("Rule number to remove")] int ruleNumber)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "remove_firewall_rule");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");
        if (ruleNumber <= 0)
            return MutationScope.Fail("Rule number must be a positive integer.");

        var result = await firewall.RemoveRuleAsync(serverId, ruleNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "firewall.remove", "firewall", ruleNumber.ToString(), $"Rule #{ruleNumber}", serverId: serverId, success: result.Success);
        return result.Success ? $"Rule {ruleNumber} removed." : $"Failed: {result.Error}";
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("List Nginx sites (enabled and available) on a server.")]
    public static async Task<string> ListNginxSites(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        INginxService nginx,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "list_nginx_sites");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId))
            return "Server ID is required.";

        var sites = await nginx.ListSitesAsync(serverId, cancellationToken);
        var lines = sites.Select(s => $"- {s.Name} [{(s.Enabled ? "enabled" : "available")}]");
        return $"Nginx sites:\n{string.Join('\n', lines)}";
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("Get the Nginx configuration for a specific site.")]
    public static async Task<string> GetNginxConfig(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        INginxService nginx,
        [Description("Server ID")] string serverId,
        [Description("Site name (filename in sites-available)")] string siteName,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "get_nginx_config");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId))
            return "Server ID is required.";
        if (string.IsNullOrWhiteSpace(siteName))
            return "Site name is required.";

        var config = await nginx.GetSiteConfigAsync(serverId, siteName, cancellationToken);
        return $"Nginx config for {siteName}:\n```nginx\n{config}\n```";
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Update an Nginx site configuration. Validates with nginx -t before applying.")]
    public static async Task<string> UpdateNginxConfig(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        INginxService nginx,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("Site name")] string siteName,
        [Description("New nginx config content")] string content)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "update_nginx_config");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");
        if (string.IsNullOrWhiteSpace(siteName))
            return MutationScope.Fail("Site name is required.");
        if (string.IsNullOrWhiteSpace(content))
            return MutationScope.Fail("Config content is required.");

        var result = await nginx.UpdateSiteConfigAsync(serverId, siteName, content);
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "nginx.update", "nginx", siteName, siteName, serverId: serverId, success: result.Success);
        return result.Success ? $"Nginx config for {siteName} updated and reloaded." : MutationScope.Fail($"Failed: {result.Error}");
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("List systemd services on a server.")]
    public static async Task<string> ListSystemdServices(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ISystemdService systemd,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "list_systemd_services");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId))
            return "Server ID is required.";

        var services = await systemd.ListServicesAsync(serverId, cancellationToken);
        var lines = services.Take(50).Select(s => $"- {s.Name} [{s.ActiveState}/{s.SubState}] {(s.Enabled ? "enabled" : "disabled")} — {s.Description}");
        return $"systemd services ({services.Count} total, showing first 50):\n{string.Join('\n', lines)}";
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Manage a systemd service (start, stop, restart, enable, disable).")]
    public static async Task<string> ManageSystemdService(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ISystemdService systemd,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("Service name (e.g. 'nginx', 'docker')")] string serviceName,
        [Description("Action: start, stop, restart, enable, disable")] string action)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "manage_systemd_service");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");
        if (string.IsNullOrWhiteSpace(serviceName))
            return MutationScope.Fail("Service name is required.");
        if (string.IsNullOrWhiteSpace(action))
            return MutationScope.Fail("Action is required.");

        var validActions = new[] { "start", "stop", "restart", "enable", "disable" };
        if (!validActions.Contains(action.ToLower()))
            return MutationScope.Fail($"Invalid action '{action}'. Must be one of: start, stop, restart, enable, disable.");

        var result = action.ToLower() switch
        {
            "start" => await systemd.StartAsync(serverId, serviceName),
            "stop" => await systemd.StopAsync(serverId, serviceName),
            "restart" => await systemd.RestartAsync(serverId, serviceName),
            "enable" => await systemd.EnableAsync(serverId, serviceName),
            "disable" => await systemd.DisableAsync(serverId, serviceName),
            _ => new Whiskers.Services.Server.CommandResult { ExitCode = 1, Error = $"Unknown action: {action}" }
        };
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "systemd.manage", "systemd", serviceName, serviceName, details: action, serverId: serverId, success: result.Success);
        return result.Success ? $"{serviceName}: {action} succeeded." : MutationScope.Fail($"{serviceName}: {action} failed - {result.Error}");
    }

    [McpToolLevel(McpPermissionLevels.Read)]
    [McpServerTool, Description("List SSL/TLS certificates managed by certbot on a server.")]
    public static async Task<string> ListSslCertificates(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ISslCertService ssl,
        [Description("Server ID")] string serverId,
        CancellationToken cancellationToken = default)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "list_ssl_certificates");
        if (denied != null) return denied;
        if (string.IsNullOrWhiteSpace(serverId))
            return "Server ID is required.";

        var certs = await ssl.ListCertificatesAsync(serverId, cancellationToken);
        if (!certs.Any()) return "No SSL certificates found.";

        var lines = certs.Select(c => c.ExpiresAt is { } exp
            ? $"- {c.CertName}: {string.Join(", ", c.Domains)} — Expires: {exp:yyyy-MM-dd} ({c.DaysUntilExpiry} days){(c.IsExpiringSoon ? " ⚠️" : "")}"
            : $"- {c.CertName}: {string.Join(", ", c.Domains)} — Expires: unknown");
        return $"SSL certificates:\n{string.Join('\n', lines)}";
    }

    [McpToolLevel(McpPermissionLevels.Admin)]
    [McpServerTool, Description("Renew an SSL certificate using certbot.")]
    public static async Task<string> RenewSslCertificate(
        IHttpContextAccessor httpContextAccessor,
        IMcpPermissionService permissionService,
        ISslCertService ssl,
        IToolAuditLog auditLog,
        [Description("Server ID")] string serverId,
        [Description("Certificate name (from list). Use 'all' to renew all.")] string certName)
    {
        var denied = McpPermissionCheck.CheckAccess(httpContextAccessor, permissionService, "renew_ssl_certificate");
        if (denied != null) return MutationScope.Fail(denied);
        if (string.IsNullOrWhiteSpace(serverId))
            return MutationScope.Fail("Server ID is required.");
        if (string.IsNullOrWhiteSpace(certName))
            return MutationScope.Fail("Certificate name is required. Use 'all' to renew all certificates.");

        var result = certName.ToLower() == "all"
            ? await ssl.RenewAllAsync(serverId)
            : await ssl.RenewAsync(serverId, certName);
        var (actor, actorType) = IAuditLogService.GetActorFromHttpContext(httpContextAccessor.HttpContext, permissionService);
        await auditLog.LogAsync(actor, actorType, "ssl.renew", "ssl", certName, certName, serverId: serverId, success: result.Success);
        return result.Success ? $"SSL renewal succeeded." : MutationScope.Fail($"SSL renewal failed: {result.Error}");
    }
}
