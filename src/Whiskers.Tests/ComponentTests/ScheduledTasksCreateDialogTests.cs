using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using Whiskers.Components.Pages;
using Whiskers.Configuration;
using Whiskers.Models;
using Whiskers.Services.Approvals;
using Whiskers.Services.Auth;
using Whiskers.Services.Docker;
using Whiskers.Services.Mcp;
using Whiskers.Services.Mutations;
using Whiskers.Services.Scheduler;
using Whiskers.Services.ServerConfig;

namespace Whiskers.Tests.ComponentTests;

/// <summary>The create dialog of Scheduled tasks, through the real gateway (with the scheduler's requirement resolver)
/// and the safe default policy. A refused create stays in the dialog with its reason and the entries (a snackbar alone
/// looked like a saved task); only a command whose code the guardrail cannot see gets the hint about it; what a task
/// type needs (a role, keeping backups, a switched-off capability) is said before the click.
/// Texts render as their key followed by their arguments ("key [a|b]"), so a notice can be checked for what it names.</summary>
public class ScheduledTasksCreateDialogTests : BunitContext, IAsyncLifetime
{
    private readonly Scheduler _scheduler = new();
    private readonly Overrides _overrides = new();
    private IRenderedComponent<MudPopoverProvider>? _popovers;
    private readonly ServersPauseResumeRoleTests.MutableUser _user = new(AppRole.Admin);

    public ScheduledTasksCreateDialogTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddSingleton<Microsoft.Extensions.Localization.IStringLocalizer<SharedResource>, EchoLocalizer>();
        Services.AddMudServices();
        Services.AddSingleton<IKeyInterceptorService>(NullProxy<IKeyInterceptorService>.Create());
        var catalog = new CapabilityCatalog();
        Services.AddSingleton<ICapabilityCatalog>(catalog);
        Services.AddSingleton<ICapabilityOverrides>(_overrides);
        Services.AddSingleton<IEffectiveRequirementResolver>(sp => new SchedulerRequirementResolver(catalog, sp));
        Services.AddSingleton<ISchedulerService>(_scheduler);
        Services.AddSingleton<IDockerService>(new FakeDocker());
        Services.AddSingleton<IServerConfigService>(new FakeServerConfig(
            new Whiskers.Models.ServerConfig { Id = "local", Name = "local", IsDefault = true },
            new Whiskers.Models.ServerConfig { Id = "burgcloud", Name = "burgcloud" }));
        Services.AddSingleton<ICurrentUserService>(_user);
        Services.AddSingleton<IAutomationOwnerResolver>(new Owners());
        var store = new AgentToolTestHelpers.FixedGuardrailStore(GuardrailPolicy.SafeDefault());
        var gatewayServices = new ServiceCollection()
            .AddSingleton<ISchedulerService>(_scheduler)
            .AddSingleton<ICapabilityOverrides>(_overrides)
            .AddSingleton<IServerConfigService>(new FakeServerConfig(
                new Whiskers.Models.ServerConfig { Id = "local", Name = "local", IsDefault = true },
                new Whiskers.Models.ServerConfig { Id = "burgcloud", Name = "burgcloud" }))
            .BuildServiceProvider();
        var gateway = new MutationGateway(catalog, AgentToolTestHelpers.Policy(store), new AgentToolTestHelpers.NullMutationAudit(), [],
            NullLogger<MutationGateway>.Instance, approvals: new ApprovalGate(new ApprovalStore(), store),
            overrides: _overrides,
            requirements: new SchedulerRequirementResolver(catalog, gatewayServices),
            // The create acts on a new record the gateway resolves (contract 0012).
            targets: new MutationTargetResolver(gatewayServices));
        Services.AddSingleton<IUiMutationRunner>(new UiMutationRunner(gateway, catalog, _user));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    [Fact]
    public async Task A_refused_script_task_stays_in_the_dialog_with_its_reason_and_entries_and_is_not_saved()
    {
        var dialog = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "DB dump");
        await Type(dialog, "ScheduledTasksView_Field_Command", "/usr/local/sbin/db-dump.sh");

        await Create(dialog);

        dialog.WaitForAssertion(() =>
        {
            var refusal = dialog.Find("[data-test='create-refusal']");
            Assert.Contains("ScheduledTasksView_Dialog_NotSaved", refusal.TextContent);
            Assert.Contains("cannot be checked for protected resources", refusal.TextContent);
            Assert.Contains("ScheduledTasksView_Dialog_UnanalysableHint", refusal.TextContent);
        }, TimeSpan.FromSeconds(10));
        Assert.Empty(_scheduler.Created);
        Assert.Equal("DB dump", Input(dialog, "ScheduledTasksView_Field_Name").GetAttribute("value"));
        Assert.Equal("/usr/local/sbin/db-dump.sh", Input(dialog, "ScheduledTasksView_Field_Command").GetAttribute("value"));
    }

    [Fact]
    public async Task A_refusal_for_a_named_resource_shows_no_hint_about_unreadable_commands()
    {
        // The safe default protects whiskers*; the policy's patterns apply to every argument, the task's name included
        // (contract 0024 D2 is a draft: this is today's behaviour).
        var dialog = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_Cleanup");
        await Type(dialog, "ScheduledTasksView_Field_Name", "Whiskers cleanup");

        await Create(dialog);

        dialog.WaitForAssertion(() =>
        {
            var refusal = dialog.Find("[data-test='create-refusal']");
            Assert.Contains("is a protected resource", refusal.TextContent);
            Assert.DoesNotContain("ScheduledTasksView_Dialog_UnanalysableHint", refusal.TextContent);
        }, TimeSpan.FromSeconds(10));
        Assert.Empty(_scheduler.Created);
    }

    [Fact]
    public async Task A_refusal_disappears_when_the_task_type_changes()
    {
        var dialog = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "DB dump");
        await Type(dialog, "ScheduledTasksView_Field_Command", "/usr/local/sbin/db-dump.sh");
        await Create(dialog);
        dialog.WaitForAssertion(() => Assert.Single(dialog.FindAll("[data-test='create-refusal']")), TimeSpan.FromSeconds(10));

        await PickType(dialog, "ScheduledTasksView_TaskType_Cleanup");

        dialog.WaitForAssertion(() => Assert.Empty(dialog.FindAll("[data-test='create-refusal']")), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_refusal_disappears_when_the_server_changes()
    {
        var dialog = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "DB dump");
        await Type(dialog, "ScheduledTasksView_Field_Command", "/usr/local/sbin/db-dump.sh");
        await Create(dialog);
        dialog.WaitForAssertion(() => Assert.Single(dialog.FindAll("[data-test='create-refusal']")), TimeSpan.FromSeconds(10));

        await Pick(dialog, "ScheduledTasksView_Field_TargetServer", "burgcloud");

        dialog.WaitForAssertion(() => Assert.Empty(dialog.FindAll("[data-test='create-refusal']")), TimeSpan.FromSeconds(10));
    }

    /// <summary>The switch is named before any role: an Operator on a type that needs Admin sees the switch, not the
    /// role, since no role would let anybody create it.</summary>
    [Theory]
    [InlineData(AppRole.Admin, "ScheduledTasksView_TaskType_Cleanup", null)]
    [InlineData(AppRole.Operator, "ScheduledTasksView_TaskType_CustomCommand", "df -h")]
    public async Task Switched_off_task_creation_is_named_for_every_type(AppRole role, string type, string? command)
    {
        _overrides.Disabled.Add("scheduler.create");
        _user.Role = role;
        var dialog = await OpenDialog();
        await PickType(dialog, type);
        await Type(dialog, "ScheduledTasksView_Field_Name", "nightly");
        if (command is not null) await Type(dialog, "ScheduledTasksView_Field_Command", command);

        dialog.WaitForAssertion(() =>
        {
            var notice = Assert.Single(dialog.FindAll("[data-test='create-disabled']"));
            Assert.Contains("[create_scheduled_task]", notice.TextContent);
            Assert.Empty(dialog.FindAll("[data-test='create-role']"));
            Assert.True(CreateButton(dialog)!.HasAttribute("disabled"));
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("ScheduledTasksView_TaskType_Cleanup", null)]
    [InlineData("ScheduledTasksView_TaskType_VolumeBackup", "0")]
    public async Task Task_creation_raised_to_admin_holds_an_operator_for_every_type(string type, string? maxBackups)
    {
        // Settings → MCP raised create_scheduled_task to admin: the gateway refuses an Operator whatever the type, so
        // the dialog names the role (not "0 is enough") and keeps Create disabled.
        _overrides.Raised["scheduler.create"] = McpPermissionLevels.Admin;
        _user.Role = AppRole.Operator;
        var dialog = await OpenDialog();
        await PickType(dialog, type);
        await Type(dialog, "ScheduledTasksView_Field_Name", "nightly");
        if (maxBackups is not null)
        {
            await Type(dialog, "ScheduledTasksView_Field_VolumeName", "data");
            await Type(dialog, "ScheduledTasksView_Field_MaxBackups", maxBackups);
        }

        dialog.WaitForAssertion(() =>
        {
            Assert.Contains("ScheduledTasksView_Dialog_NeedsRole", Assert.Single(dialog.FindAll("[data-test='create-role']")).TextContent);
            Assert.True(CreateButton(dialog)!.HasAttribute("disabled"));
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(MutationStatus.Denied, true)]
    [InlineData(MutationStatus.PendingApproval, false)]   // waiting for an approval is not a refusal of the command
    public void Only_a_denial_for_an_unreadable_command_gets_the_hint(MutationStatus status, bool expected)
    {
        var ex = new MutationRefusedException(
            "Blocked by guardrails: The 'command' cannot be checked for protected resources (it runs a script, an " +
            "interpreter or a recipe whose content is not shown here).", status, "op-1")
        {
            MatchedRules = [Whiskers.Services.Guardrails.ProtectedResourceRule.RuleId],
        };

        Assert.Equal(expected, ScheduledTasksView.IsUnanalysableRefusal(ex));
    }

    [Fact]
    public async Task A_plain_command_is_saved_and_shows_no_refusal()
    {
        var dialog = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "Disk usage");
        await Type(dialog, "ScheduledTasksView_Field_Command", "df -h");

        await Create(dialog);

        dialog.WaitForAssertion(() => Assert.Single(_scheduler.Created), TimeSpan.FromSeconds(10));
        Assert.Empty(dialog.FindAll("[data-test='create-refusal']"));
    }

    /// <summary>Every field the type needs is filled, so only what the type needs keeps Create disabled.</summary>
    [Theory]
    [InlineData("ScheduledTasksView_TaskType_Cleanup", null, null, false, null)]
    [InlineData("ScheduledTasksView_TaskType_VolumeBackup", "ScheduledTasksView_Field_VolumeName", "0", false, null)]
    [InlineData("ScheduledTasksView_TaskType_VolumeBackup", "ScheduledTasksView_Field_VolumeName", "7", true, "ScheduledTasksView_Dialog_RetentionNeedsRole")]
    [InlineData("ScheduledTasksView_TaskType_CustomCommand", "ScheduledTasksView_Field_Command", null, true, "ScheduledTasksView_Dialog_NeedsRole")]
    [InlineData("ScheduledTasksView_TaskType_SelfBackup", null, null, true, "ScheduledTasksView_Dialog_NeedsRole")]
    public async Task An_operator_learns_before_the_click_what_a_type_needs(string type, string? targetField, string? maxBackups,
        bool blocked, string? notice)
    {
        _user.Role = AppRole.Operator;
        var dialog = await OpenDialog();
        await PickType(dialog, type);
        await Type(dialog, "ScheduledTasksView_Field_Name", "nightly");
        if (targetField is not null) await Type(dialog, targetField, targetField.EndsWith("Command") ? "df -h" : "data");
        if (maxBackups is not null) await Type(dialog, "ScheduledTasksView_Field_MaxBackups", maxBackups);

        dialog.WaitForAssertion(() =>
        {
            Assert.Equal(blocked, CreateButton(dialog)!.HasAttribute("disabled"));
            var shown = dialog.FindAll("[data-test='create-role']");
            if (notice is null) Assert.Empty(shown);
            else Assert.Contains(notice, Assert.Single(shown).TextContent);
        }, TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(AppRole.Admin)]
    [InlineData(AppRole.Operator)]   // a custom command needs Admin: the switch is named, not the role as well
    public async Task A_switched_off_capability_is_named_instead_of_a_role(AppRole role)
    {
        _overrides.Disabled.Add("host.exec");
        _user.Role = role;
        var dialog = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "Disk usage");
        await Type(dialog, "ScheduledTasksView_Field_Command", "df -h");

        dialog.WaitForAssertion(() =>
        {
            var notice = Assert.Single(dialog.FindAll("[data-test='create-disabled']"));
            Assert.Contains("[execute_command]", notice.TextContent);
            Assert.Empty(dialog.FindAll("[data-test='create-role']"));
            Assert.True(CreateButton(dialog)!.HasAttribute("disabled"));
        }, TimeSpan.FromSeconds(10));
    }

    private async Task<IRenderedComponent<MudDialogProvider>> OpenDialog()
    {
        _popovers = Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var page = Render<ScheduledTasksView>();
        await Retrying(() => page.FindAll("button").First(b => b.TextContent.Contains("ScheduledTasksView_Button_CreateTask"))
            .ClickAsync(new MouseEventArgs()));
        provider.WaitForAssertion(() => Assert.NotNull(CreateButton(provider)), TimeSpan.FromSeconds(10));
        return provider;
    }

    private static AngleSharp.Dom.IElement? CreateButton(IRenderedComponent<MudDialogProvider> dialog) =>
        dialog.FindAll("button").LastOrDefault(b => b.TextContent.Trim() == "ScheduledTasksView_Button_Create");

    private static Task Create(IRenderedComponent<MudDialogProvider> dialog) =>
        Retrying(() => CreateButton(dialog)!.ClickAsync(new MouseEventArgs()));

    /// <summary>Opens the task-type select and picks the item with this text.</summary>
    private Task PickType(IRenderedComponent<MudDialogProvider> dialog, string itemText) =>
        Pick(dialog, "ScheduledTasksView_Field_Type", itemText);

    /// <summary>Opens the select whose label is <paramref name="label"/> and picks the item with this text.</summary>
    private async Task Pick(IRenderedComponent<MudDialogProvider> dialog, string label, string itemText)
    {
        await Retrying(() => dialog.FindAll(".mud-select")
            .First(s => s.TextContent.Contains(label))
            .QuerySelector(".mud-input-control-input-container, .mud-select-input, .mud-input")!
            .MouseDownAsync(new MouseEventArgs()));
        var popovers = _popovers!;
        popovers.WaitForAssertion(() => Assert.Contains(popovers.FindAll(".mud-list-item"), i => i.TextContent.Contains(itemText)),
            TimeSpan.FromSeconds(10));
        await Retrying(() => popovers.FindAll(".mud-list-item").First(i => i.TextContent.Contains(itemText))
            .ClickAsync(new MouseEventArgs()));
    }

    private static AngleSharp.Dom.IElement Input(IRenderedComponent<MudDialogProvider> dialog, string label) =>
        dialog.FindAll(".mud-input-control")
            .First(c => c.TextContent.Contains(label) && c.QuerySelector("input") is not null)
            .QuerySelector("input")!;

    /// <summary>Types into the field whose label is <paramref name="label"/>.</summary>
    private static async Task Type(IRenderedComponent<MudDialogProvider> dialog, string label, string value) =>
        await Retrying(() => Input(dialog, label).InputAsync(new ChangeEventArgs { Value = value }));

    private static async Task Retrying(Func<Task> fire)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { await fire(); return; }
            catch (Bunit.Rendering.UnknownEventHandlerIdException) when (attempt < 5) { await Task.Delay(50); }
        }
    }

    private sealed class Scheduler : ISchedulerService
    {
        public List<ScheduledTaskEntity> Created { get; } = [];
        public Task<List<ScheduledTaskEntity>> GetTasksAsync() => Task.FromResult(Created.ToList());
        public Task<ScheduledTaskEntity> CreateTaskAsync(ScheduledTaskEntity task)
        {
            lock (Created) Created.Add(task);
            return Task.FromResult(task);
        }
        public Task UpdateTaskAsync(ScheduledTaskEntity task) => throw new NotSupportedException();
        public Task DeleteTaskAsync(string taskId) => throw new NotSupportedException();
        public Task<(bool Success, string Output)> RunNowAsync(string taskId) => throw new NotSupportedException();
        public Task<bool> SetOwnerAsync(string taskId, string ownerId, string? expectedOwnerId, string? createdVia = null) =>
            throw new NotSupportedException();
        public Task<List<TaskRunHistoryEntity>> GetHistoryAsync(string? taskId = null, int limit = 50) =>
            Task.FromResult(new List<TaskRunHistoryEntity>());
    }

    /// <summary>Every owner still holds write.</summary>
    private sealed class Owners : IAutomationOwnerResolver
    {
        public MutationPrincipal Resolve(string ownerId) =>
            new(MutationPrincipalKind.Human, ownerId, ownerId, McpPermissionLevels.Write);
    }

    /// <summary>Renders a text as its key followed by its arguments, so a test can see what a notice names.</summary>
    private sealed class EchoLocalizer : Microsoft.Extensions.Localization.IStringLocalizer<SharedResource>
    {
        public Microsoft.Extensions.Localization.LocalizedString this[string name] => new(name, name);
        public Microsoft.Extensions.Localization.LocalizedString this[string name, params object[] arguments] =>
            new(name, arguments.Length == 0 ? name : $"{name} [{string.Join("|", arguments)}]");
        public IEnumerable<Microsoft.Extensions.Localization.LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    /// <summary>Settings → MCP: the catalog levels, with the listed capabilities switched off.</summary>
    private sealed class Overrides : ICapabilityOverrides
    {
        public HashSet<string> Disabled { get; } = new(StringComparer.Ordinal);
        /// <summary>Capabilities raised to another level.</summary>
        public Dictionary<string, string> Raised { get; } = new(StringComparer.Ordinal);
        public CapabilityAvailability Resolve(Capability capability) =>
            new(!Disabled.Contains(capability.Id), Raised.GetValueOrDefault(capability.Id, capability.RequiredLevel));
        public CapabilityAvailability ResolveTool(string toolName, string codeLevel) => new(true, codeLevel);
    }
}
