using Microsoft.Extensions.Localization;
using Whiskers.Models;

namespace Whiskers.Services.Mcp;

/// <summary>The heading a tool is listed under on the Guardrails and the MCP permissions page.</summary>
public static class McpToolCategoryText
{
    /// <summary>
    /// The category from the code, translated. <c>mcp-permissions.json</c> keeps the category a tool had when it was first
    /// seen, so an older install still holds German names there; <paramref name="stored"/> therefore only counts for a tool
    /// the code does not know. A category without a text of its own reads the same in both languages.
    /// </summary>
    public static string For(IStringLocalizer localizer, string tool, string stored)
    {
        var category = McpPermissionLevels.ToolCategories.GetValueOrDefault(tool, stored);
        if (string.IsNullOrEmpty(category)) return category;

        var text = localizer["McpToolCategory_" + Key(category)];
        return text.ResourceNotFound ? category : text.Value;
    }

    /// <summary>"Volume backups" → "VolumeBackups".</summary>
    private static string Key(string category) =>
        string.Concat(category.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}
