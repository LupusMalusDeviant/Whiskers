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

/// <summary>The create dialog of Scheduled tasks, through the real gateway with the safe default policy. A refused
/// create stays in the dialog with its reason (a snackbar alone looked like a saved task), a command whose code the
/// guardrail cannot see says why, and a task type above the person's role says so before the click.
/// The test host has no resource assembly, so texts render as their keys.</summary>
public class ScheduledTasksCreateDialogTests : BunitContext, IAsyncLifetime
{
    private readonly Scheduler _scheduler = new();
    private IRenderedComponent<MudPopoverProvider>? _popovers;
    private readonly AgentToolTestHelpers.NullMutationAudit _audit = new();
    private readonly ServersPauseResumeRoleTests.MutableUser _user = new(AppRole.Admin);

    public ScheduledTasksCreateDialogTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddMudServices();
        Services.AddSingleton<IKeyInterceptorService>(NullProxy<IKeyInterceptorService>.Create());
        var catalog = new CapabilityCatalog();
        Services.AddSingleton<ICapabilityCatalog>(catalog);
        Services.AddSingleton<IEffectiveRequirementResolver>(sp => new SchedulerRequirementResolver(catalog, sp));
        Services.AddSingleton<ISchedulerService>(_scheduler);
        Services.AddSingleton<IDockerService>(new FakeDocker());
        Services.AddSingleton<IServerConfigService>(new FakeServerConfig(
            new Whiskers.Models.ServerConfig { Id = "local", Name = "local", IsDefault = true }));
        Services.AddSingleton<ICurrentUserService>(_user);
        Services.AddSingleton<IAutomationOwnerResolver>(new Owners());
        var store = new AgentToolTestHelpers.FixedGuardrailStore(GuardrailPolicy.SafeDefault());
        var gateway = new MutationGateway(catalog, AgentToolTestHelpers.Policy(store), _audit, [],
            NullLogger<MutationGateway>.Instance, approvals: new ApprovalGate(new ApprovalStore(), store),
            // The create acts on a new record the gateway resolves (contract 0012).
            targets: new MutationTargetResolver(new ServiceCollection()
                .AddSingleton<ISchedulerService>(_scheduler)
                .AddSingleton<IServerConfigService>(new FakeServerConfig(
                    new Whiskers.Models.ServerConfig { Id = "local", Name = "local", IsDefault = true }))
                .BuildServiceProvider()));
        Services.AddSingleton<IUiMutationRunner>(new UiMutationRunner(gateway, catalog, _user));
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    [Fact]
    public async Task A_refused_script_task_stays_in_the_dialog_with_its_reason_and_is_not_saved()
    {
        var (page, dialog) = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "DB dump");
        await Type(dialog, "ScheduledTasksView_Field_Command", "/usr/local/sbin/db-dump.sh");

        await Retrying(() => CreateButton(dialog)!.ClickAsync(new MouseEventArgs()));

        dialog.WaitForAssertion(() =>
        {
            var refusal = dialog.Find("[data-test='create-refusal']");
            Assert.Contains("ScheduledTasksView_Dialog_NotSaved", refusal.TextContent);
            Assert.Contains("cannot be checked for protected resources", refusal.TextContent);
            Assert.Contains("ScheduledTasksView_Dialog_UnanalysableHint", refusal.TextContent);
        }, TimeSpan.FromSeconds(10));
        Assert.Empty(_scheduler.Created);
        Assert.NotNull(CreateButton(dialog));   // still open, entries kept
        _ = page;
    }

    [Fact]
    public async Task A_plain_command_is_saved_and_shows_no_refusal()
    {
        var (_, dialog) = await OpenDialog();
        await PickType(dialog, "ScheduledTasksView_TaskType_CustomCommand");
        await Type(dialog, "ScheduledTasksView_Field_Name", "Disk usage");
        await Type(dialog, "ScheduledTasksView_Field_Command", "df -h");

        await Retrying(() => CreateButton(dialog)!.ClickAsync(new MouseEventArgs()));

        dialog.WaitForAssertion(() => Assert.Single(_scheduler.Created), TimeSpan.FromSeconds(10));
        Assert.Empty(dialog.FindAll("[data-test='create-refusal']"));
    }

    [Theory]
    [InlineData("ScheduledTasksView_TaskType_DbBackup", true)]
    [InlineData("ScheduledTasksView_TaskType_CustomCommand", true)]
    [InlineData("ScheduledTasksView_TaskType_SelfBackup", true)]
    [InlineData("ScheduledTasksView_TaskType_ContainerRestart", false)]
    public async Task An_operator_learns_before_the_click_which_types_need_an_admin(string type, bool needsAdmin)
    {
        _user.Role = AppRole.Operator;
        var (_, dialog) = await OpenDialog();
        await PickType(dialog, type);

        dialog.WaitForAssertion(() =>
            Assert.Equal(needsAdmin, dialog.FindAll("[data-test='create-role']").Count == 1), TimeSpan.FromSeconds(10));
        if (needsAdmin) Assert.True(CreateButton(dialog)!.HasAttribute("disabled"));
    }

    [Theory]
    [InlineData("/usr/local/sbin/burgcloud-db-dump.sh", true)]
    [InlineData("bash -c \"$X\"", true)]
    [InlineData("docker exec gitlab gitlab-backup create BACKUP=$(date +%F)", true)]
    [InlineData("df -h", false)]
    [InlineData("docker system prune -f", true)]   // the dialog's old placeholder: the guardrail cannot check it either
    [InlineData("uptime", false)]
    [InlineData("", false)]
    public void Unanalysable_commands_are_told_apart(string command, bool expected) =>
        Assert.Equal(expected, ScheduledTasksView.IsUnanalysable(command));

    private async Task<(IRenderedComponent<ScheduledTasksView> Page, IRenderedComponent<MudDialogProvider> Dialog)> OpenDialog()
    {
        _popovers = Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var page = Render<ScheduledTasksView>();
        await Retrying(() => page.FindAll("button").First(b => b.TextContent.Contains("ScheduledTasksView_Button_CreateTask"))
            .ClickAsync(new MouseEventArgs()));
        provider.WaitForAssertion(() => Assert.NotNull(CreateButton(provider)), TimeSpan.FromSeconds(10));
        return (page, provider);
    }

    private static AngleSharp.Dom.IElement? CreateButton(IRenderedComponent<MudDialogProvider> dialog) =>
        dialog.FindAll("button").LastOrDefault(b => b.TextContent.Trim() == "ScheduledTasksView_Button_Create");

    /// <summary>Opens the task-type select and picks the item with this text.</summary>
    private async Task PickType(IRenderedComponent<MudDialogProvider> dialog, string itemText)
    {
        await Retrying(() => dialog.FindAll(".mud-select")
            .First(s => s.TextContent.Contains("ScheduledTasksView_Field_Type"))
            .QuerySelector(".mud-input-control-input-container, .mud-select-input, .mud-input")!
            .MouseDownAsync(new MouseEventArgs()));
        var popovers = _popovers!;
        popovers.WaitForAssertion(() => Assert.Contains(popovers.FindAll(".mud-list-item"), i => i.TextContent.Contains(itemText)),
            TimeSpan.FromSeconds(10));
        await Retrying(() => popovers.FindAll(".mud-list-item").First(i => i.TextContent.Contains(itemText))
            .ClickAsync(new MouseEventArgs()));
    }

    /// <summary>Types into the text field whose label is <paramref name="label"/>.</summary>
    private static async Task Type(IRenderedComponent<MudDialogProvider> dialog, string label, string value) =>
        await Retrying(() => dialog.FindAll(".mud-input-control")
            .First(c => c.TextContent.Contains(label) && c.QuerySelector("input") is not null)
            .QuerySelector("input")!.InputAsync(new ChangeEventArgs { Value = value }));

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
}
