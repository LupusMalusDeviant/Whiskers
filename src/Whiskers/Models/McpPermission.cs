namespace Whiskers.Models;

public class McpPermissionData
{
    public List<McpApiKeyConfig> ApiKeys { get; set; } = new();
    public Dictionary<string, McpToolConfig> Tools { get; set; } = new();
}

public class McpApiKeyConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    /// <summary>The plaintext key. Set ONLY on the instance <c>AddApiKeyAsync</c> returns (shown to the creator once)
    /// and when an old file is read for migration; never persisted — <c>null</c> is skipped on write.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }
    /// <summary>Lower-case hex SHA-256 of the key — what is stored and compared. A fast hash is enough here: keys
    /// are 256-bit random values, so there is nothing for a slow KDF to protect against brute force.</summary>
    public string KeyHash { get; set; } = "";
    /// <summary>The key's last four characters, so the UI can tell keys apart without holding the secret.</summary>
    public string KeyHint { get; set; } = "";
    public string PermissionLevel { get; set; } = "read"; // read, write, admin
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<string>? AllowedTools { get; set; } // null = use PermissionLevel defaults
}

public class McpToolConfig
{
    public bool Enabled { get; set; } = true;
    public string RequiredLevel { get; set; } = "read"; // minimum permission level
    public string Category { get; set; } = "read"; // read, write, admin
}

public static class McpPermissionLevels
{
    public const string Read = "read";
    public const string Write = "write";
    public const string Admin = "admin";

    /// <summary>No authority at all. Only <c>AutomationMutationRunner</c> produces it, for an automation whose owner
    /// store failed. What enforces it:
    /// <list type="bullet">
    /// <item>The Mutation Gateway refuses a principal at this level, in any case, for every capability, before any
    /// other check (<see cref="IsNone"/>); it is never normalised to read there.</item>
    /// <item><c>McpPermissionService</c> never stores it: adding or saving a key or a tool at a level other than
    /// read / write / admin is rejected; on load another spelling of one of them is rewritten to its exact form, and
    /// a value still unknown — <c>none</c> included — is made fail-closed (the key switched off, the tool raised to
    /// admin).</item>
    /// </list>
    /// Elsewhere — <see cref="Normalize"/>, <see cref="GetRank"/> — it reads as any unknown level.</summary>
    public const string None = "none";

    /// <summary>Whether <paramref name="level"/> is exactly one of read / write / admin.</summary>
    public static bool IsKnown(string? level) => level is Read or Write or Admin;

    /// <summary>Whether <paramref name="level"/> is <see cref="None"/>, ignoring case and surrounding spaces.</summary>
    public static bool IsNone(string? level) => string.Equals(level?.Trim(), None, StringComparison.OrdinalIgnoreCase);

    public static int GetRank(string level) => level switch
    {
        Read => 1,
        Write => 2,
        Admin => 3,
        _ => 0
    };

    public static bool HasAccess(string keyLevel, string requiredLevel)
        => GetRank(keyLevel) >= GetRank(requiredLevel);

    /// <summary>Whether a key at <paramref name="keyLevel"/> may use something that requires
    /// <paramref name="requiredLevel"/> — fail-closed: a required level that is not read / write / admin grants
    /// nothing to anyone (<see cref="HasAccess"/> ranks it 0, which every key would meet).</summary>
    public static bool Grants(string keyLevel, string requiredLevel)
        => IsKnown(requiredLevel) && HasAccess(keyLevel, requiredLevel);

    /// <summary>Coerces arbitrary (config-supplied) level text to a known level. Unknown/empty values
    /// fail safe to the least privilege (read), so a malformed ceiling can never widen access.</summary>
    public static string Normalize(string? level) => (level?.Trim().ToLowerInvariant()) switch
    {
        Read => Read,
        Write => Write,
        Admin => Admin,
        _ => Read
    };

    /// <summary>The level each tool requires, as the permission check reads it. An unlisted tool resolves to
    /// <see cref="Admin"/> (fail-closed) — which also means a forgotten entry produces a tool that is registered
    /// and listed but denied to the agent on every call, silently.
    ///
    /// <para>Do not edit this map on its own. For a <b>mutating</b> tool (write / admin) the level comes from
    /// <see cref="Whiskers.Services.Mutations.CapabilityCatalog"/> (R1-05, the one table for MCP and UI):
    /// <see cref="WithCatalogLevels"/> overwrites the entry here with the catalog level. Change the catalog first,
    /// then bring the tool's <c>[McpToolLevel]</c> attribute and this entry along. For a <b>read</b> tool the level
    /// is declared on the method via <c>[McpToolLevel]</c> and mirrored here. <c>McpToolLevelTests</c> and
    /// <c>CapabilityTableConsistencyTests</c> compare all three and fail the build on any drift — including an
    /// entry here for a tool that no longer exists.</para></summary>
    public static readonly Dictionary<string, string> DefaultToolLevels = WithCatalogLevels(new()
    {
        // Read tools
        ["list_containers"] = Read,
        // GAP-7: reads compose labels only.
        ["get_blast_radius"] = Read,
        ["get_container_details"] = Read,
        ["get_container_logs"] = Read,
        ["list_servers"] = Read,
        ["get_server_info"] = Read,
        ["get_server_logs"] = Read,
        ["get_health_summary"] = Read,
        ["get_container_metrics"] = Read,
        ["get_server_metrics"] = Read,
        ["get_update_status"] = Read,
        // Reads the last nightly auto-patch report; touches nothing.
        ["get_auto_patch_status"] = Read,
        ["get_cve_summary"] = Read,
        ["get_server_cves"] = Read,
        ["get_container_cves"] = Read,
        ["list_cve_groups"] = Read,
        ["list_firewall_rules"] = Read,
        ["list_nginx_sites"] = Read,
        ["get_nginx_config"] = Read,
        ["list_systemd_services"] = Read,
        ["list_ssl_certificates"] = Read,
        ["get_container_env"] = Read,

        // Write tools
        ["set_container_env"] = Admin,   // R1-05: compose .env + up -d, root-equivalent
        ["start_container"] = Write,
        ["stop_container"] = Write,
        ["restart_container"] = Write,
        ["update_container"] = Write,
        // Dry run only: pulls candidate images and puts the old tags back, recreates nothing.
        ["preview_auto_patch"] = Write,
        // GAP-6 / R1-48: pulls the candidate image (image.assess_update); starts and restarts nothing.
        ["assess_update_risk"] = Write,
        // Admin (not Write): both accept arbitrary host bind-mounts / images, so a container they create
        // can mount the host root = de-facto root on the host. Keep them above the write boundary.
        ["deploy_app"] = Admin,
        ["deploy_compose"] = Admin,
        ["renew_mtls_certificate"] = Admin,  // swaps the key of a proxy every command to that host passes through
        // R1-44: change which client a host's proxy admits (per-host client credentials).
        ["migrate_mtls_client_credential"] = Admin,
        ["renew_mtls_client_credential"] = Admin,
        ["add_firewall_rule"] = Admin,
        ["remove_firewall_rule"] = Admin,
        ["update_nginx_config"] = Admin,
        ["manage_systemd_service"] = Admin,
        ["renew_ssl_certificate"] = Write,

        // Database tools
        ["detect_database"] = Read,
        ["list_databases"] = Read,
        ["list_tables"] = Read,
        ["get_schema"] = Read,
        // PC-D3: arbitrary SQL as the database superuser (COPY … TO PROGRAM) is root on the DB host.
        ["execute_query"] = Admin,
        ["backup_database"] = Write,

        // Log tools
        ["search_logs"] = Read,
        ["list_log_alerts"] = Read,
        ["create_log_alert"] = Write,

        // Git deploy / volume backups / alert history — read-only for now (Plan-0013 WP4). Triggering a
        // deploy, taking or restoring a backup, and sending notifications are deliberately NOT exposed.
        // Setting up an app, its token and its webhook is (Brokkr, contract 0001): those levels come from the catalog.
        ["list_git_deploy_apps"] = Read,
        ["get_git_deploy_app"] = Read,
        ["list_volume_backups"] = Read,
        ["list_volumes"] = Read,
        ["list_recent_alerts"] = Read,
        // Plan-0005 WP2 — the emergency stop. Pausing is Write, not Admin: it makes Whiskers do LESS,
        // and putting it behind the highest bar would mean the load-shedding switch is the one thing an
        // operator-level key cannot reach while the fleet is under load.
        ["get_log_hygiene_report"] = Read,   // Plan-0007 WP-MCP — no write counterpart, by design
        ["get_action_outcomes"] = Read,       // Plan-0006 WP-MCP — no counterpart that clears the record
        ["get_host_load"] = Read,             // Plan-0004 WP-MCP — no threshold-setting counterpart, by design
        ["endpoint_checks_list"] = Read,      // R1-57 — read only; checks are defined by an Admin in the UI
        ["get_whiskers_self_status"] = Read,   // Plan-0003 WP-MCP — no write counterpart: an agent that
        // could reset these counters could erase the evidence that something has been broken for a week
        ["list_paused_servers"] = Read,
        ["pause_server_checks"] = Write,
        ["resume_server_checks"] = Write,

        // Scheduler tools
        ["list_scheduled_tasks"] = Read,
        ["create_scheduled_task"] = Write,
        ["delete_scheduled_task"] = Write,
        ["run_scheduled_task"] = Write,

        // Network tools
        ["list_networks"] = Read,
        ["create_network"] = Admin,
        ["remove_network"] = Admin,
        ["connect_container_to_network"] = Admin,
        ["disconnect_container_from_network"] = Admin,

        // Admin tools
        ["execute_command"] = Admin,

        // Contract 0018 part E (D5): adding and onboarding a server are Admin (their level comes from the catalog,
        // server.create / server.onboard). get_onboarding_status is the first Admin-level read without a capability: the
        // status log carries the Tailscale login link and host details. It is judged by DirectMcpCallGuard at this level
        // (fail closed, see the contract's open point); CapabilityTableConsistencyTests.AdminLevelReads names it.
        ["add_server"] = Admin,
        ["onboard_server"] = Admin,
        ["get_onboarding_status"] = Admin,

        // Agent: an MCP caller (e.g. external Claude Code) instructs the in-process agent.
        // Read level, because the agent only inherits the caller's rights anyway. NOT agent-callable
        // (see AgentToolRegistry.NonAgentTools) — otherwise the agent would call itself recursively.
        ["instruct_agent"] = Read,

        // Cloud (provider-agnostic) read tools
        ["list_cloud_servers"] = Read,
        ["cloud_status"] = Read,
        ["cloud_metrics"] = Read,

        // Cloud (provider-agnostic) write tools
        ["cloud_power_on"] = Admin,
        ["cloud_shutdown"] = Admin,
        ["cloud_reboot"] = Admin,
        ["cloud_hard_reset"] = Admin,
        ["cloud_create_snapshot"] = Admin,

        // Hetzner-only extras
        ["hetzner_list_snapshots"] = Read,
        ["hetzner_enable_rescue"] = Admin,   // issues a root password for the server
        ["hetzner_disable_rescue"] = Admin,
        ["hetzner_enable_backups"] = Admin,
        ["hetzner_disable_backups"] = Admin,
        ["hetzner_change_server_type"] = Admin,
        ["hetzner_delete_snapshot"] = Admin,

        // DNS (Modules/Dns): one global provider token, zone-fenced. delete is Write, not Admin — it is the
        // undo of set_dns_record and limited to the same four record types (never NS/SOA/MX).
        ["list_dns_records"] = Read,
        ["set_dns_record"] = Write,
        ["delete_dns_record"] = Write,
    });

    /// <summary>R1-05: the capability catalog owns the level of every mutating tool. An entry above that disagrees is
    /// replaced, so the MCP gate, the approval card and the UI can never require different levels.</summary>
    private static Dictionary<string, string> WithCatalogLevels(Dictionary<string, string> levels)
    {
        foreach (var (tool, level) in Whiskers.Services.Mutations.CapabilityCatalog.McpToolLevels)
            levels[tool] = level;
        return levels;
    }

    /// <summary>The group a tool is listed under, in English; <see cref="Whiskers.Services.Mcp.McpToolCategoryText"/>
    /// translates it for display.</summary>
    public static readonly Dictionary<string, string> ToolCategories = new()
    {
        ["list_containers"] = "Container",
        ["get_container_details"] = "Container",
        ["get_container_logs"] = "Container",
        ["start_container"] = "Container",
        ["stop_container"] = "Container",
        ["restart_container"] = "Container",
        ["update_container"] = "Container",
        ["get_container_env"] = "Container",
        ["set_container_env"] = "Container",
        ["search_logs"] = "Logs",
        ["list_log_alerts"] = "Logs",
        ["create_log_alert"] = "Logs",
        ["list_scheduled_tasks"] = "Scheduler",
        ["create_scheduled_task"] = "Scheduler",
        ["delete_scheduled_task"] = "Scheduler",
        ["run_scheduled_task"] = "Scheduler",
        ["detect_database"] = "Database",
        ["list_databases"] = "Database",
        ["list_tables"] = "Database",
        ["get_schema"] = "Database",
        ["execute_query"] = "Database",
        ["backup_database"] = "Database",
        ["list_networks"] = "Network",
        ["create_network"] = "Network",
        ["remove_network"] = "Network",
        ["connect_container_to_network"] = "Network",
        ["disconnect_container_from_network"] = "Network",
        ["deploy_app"] = "Deployment",
        ["deploy_compose"] = "Deployment",
        ["renew_mtls_certificate"] = "Server",
        ["migrate_mtls_client_credential"] = "Server",
        ["renew_mtls_client_credential"] = "Server",
        ["get_update_status"] = "Monitoring",
        ["get_auto_patch_status"] = "Monitoring",
        ["preview_auto_patch"] = "Container",
        ["get_cve_summary"] = "Monitoring",
        ["get_server_cves"] = "Monitoring",
        ["get_container_cves"] = "Monitoring",
        ["list_cve_groups"] = "Monitoring",
        ["get_health_summary"] = "Monitoring",
        ["get_container_metrics"] = "Monitoring",
        ["get_server_metrics"] = "Monitoring",
        ["get_server_logs"] = "Monitoring",
        ["list_servers"] = "Server",
        ["get_server_info"] = "Server",
        ["add_server"] = "Server",
        ["onboard_server"] = "Server",
        ["get_onboarding_status"] = "Server",
        ["list_firewall_rules"] = "Firewall",
        ["add_firewall_rule"] = "Firewall",
        ["remove_firewall_rule"] = "Firewall",
        ["list_nginx_sites"] = "Nginx",
        ["get_nginx_config"] = "Nginx",
        ["update_nginx_config"] = "Nginx",
        ["list_systemd_services"] = "Systemd",
        ["manage_systemd_service"] = "Systemd",
        ["list_ssl_certificates"] = "SSL",
        ["renew_ssl_certificate"] = "SSL",
        ["execute_command"] = "Admin",
        ["instruct_agent"] = "Agent",
        ["list_git_deploy_apps"] = "Git Deploy",
        ["get_git_deploy_app"] = "Git Deploy",
        ["create_git_deploy_app"] = "Git Deploy",
        ["set_git_deploy_token"] = "Git Deploy",
        ["create_git_deploy_webhook"] = "Git Deploy",
        ["rotate_git_deploy_webhook_secret"] = "Git Deploy",
        ["list_volume_backups"] = "Volume backups",
        ["list_volumes"] = "Volume backups",
        ["list_recent_alerts"] = "Notifications",
        ["get_log_hygiene_report"] = "Logs",
        ["get_action_outcomes"] = "Monitoring",
        ["get_host_load"] = "Monitoring",
        ["endpoint_checks_list"] = "Monitoring",
        ["get_whiskers_self_status"] = "Monitoring",
        ["list_paused_servers"] = "Monitoring",
        ["pause_server_checks"] = "Monitoring",
        ["resume_server_checks"] = "Monitoring",

        // Cloud (Hetzner/Hostinger)
        ["list_cloud_servers"] = "Cloud",
        ["cloud_status"] = "Cloud",
        ["cloud_metrics"] = "Cloud",
        ["cloud_power_on"] = "Cloud",
        ["cloud_shutdown"] = "Cloud",
        ["cloud_reboot"] = "Cloud",
        ["cloud_hard_reset"] = "Cloud",
        ["cloud_create_snapshot"] = "Cloud",
        ["hetzner_list_snapshots"] = "Cloud",
        ["hetzner_enable_rescue"] = "Cloud",
        ["hetzner_disable_rescue"] = "Cloud",
        ["hetzner_enable_backups"] = "Cloud",
        ["hetzner_disable_backups"] = "Cloud",
        ["hetzner_change_server_type"] = "Cloud",
        ["hetzner_delete_snapshot"] = "Cloud",

        // DNS
        ["list_dns_records"] = "DNS",
        ["set_dns_record"] = "DNS",
        ["delete_dns_record"] = "DNS",
    };
}
