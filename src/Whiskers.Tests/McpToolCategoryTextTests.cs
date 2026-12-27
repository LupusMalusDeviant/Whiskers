using Whiskers.Models;
using Whiskers.Services.Mcp;

namespace Whiskers.Tests;

/// <summary>The tool groups on the Guardrails and the MCP permissions page: English by default, German in the German UI.
/// Four of them were German constants and showed up as such in the English UI.</summary>
public class McpToolCategoryTextTests
{
    [Fact]
    public void Every_category_is_an_english_name()
    {
        Assert.Equal(
            ["Admin", "Agent", "Cloud", "Container", "DNS", "Database", "Deployment", "Firewall", "Git Deploy", "Logs", "Monitoring",
             "Network", "Nginx", "Notifications", "SSL", "Scheduler", "Server", "Systemd", "Volume backups"],
            McpPermissionLevels.ToolCategories.Values.Distinct().Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("list_recent_alerts", "Notifications", "Benachrichtigungen")]
    [InlineData("list_databases", "Database", "Datenbank")]
    [InlineData("list_networks", "Network", "Netzwerk")]
    [InlineData("list_volumes", "Volume backups", "Volume-Backups")]
    [InlineData("get_host_load", "Monitoring", "Monitoring")]
    public void A_category_is_shown_in_the_language_of_the_ui(string tool, string english, string german)
    {
        var category = McpPermissionLevels.ToolCategories[tool];

        Assert.Equal(english, McpToolCategoryText.For(ReadinessTexts.English, tool, category));
        Assert.Equal(german, McpToolCategoryText.For(ReadinessTexts.German, tool, category));
    }

    /// <summary>mcp-permissions.json of an older install holds the German name; the code's category wins.</summary>
    [Fact]
    public void A_german_name_stored_by_an_older_install_is_not_shown()
    {
        Assert.Equal("Notifications", McpToolCategoryText.For(ReadinessTexts.English, "list_recent_alerts", "Benachrichtigungen"));
    }

    [Fact]
    public void A_tool_the_code_does_not_know_keeps_its_stored_category()
    {
        Assert.Equal("Legacy", McpToolCategoryText.For(ReadinessTexts.English, "retired_tool", "Legacy"));
    }
}
