using System.Reflection;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using Whiskers.Components.Pages;
using Whiskers.Models;
using Whiskers.Services.Database;
using Whiskers.Services.Docker;
using Whiskers.Services.Mutations;
using Whiskers.Services.Server;

namespace Whiskers.Tests.ComponentTests;

/// <summary>The database tab moved out of ContainerDetail into <see cref="ContainerDatabasePanel"/>. It works on the
/// container, server and role it is given; its state lives in the <see cref="ContainerDatabaseState"/> ContainerDetail
/// owns, so a tab switch (MudTabs disposes the inactive panel) neither reloads nor forgets anything; and a mutation
/// still goes through the gateway — refused below its role (R1-21), run inside the decision at it.</summary>
public class ContainerDatabasePanelTests : BunitContext, IAsyncLifetime
{
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
    async Task IAsyncLifetime.DisposeAsync() => await DisposeAsync();

    private readonly CannedDatabase _db = new();
    private readonly Recording _mutations = new();
    private readonly List<(string ContainerId, string? ServerId)> _envReads = [];
    private readonly SecretsRecordingHost _host = new();

    public ContainerDatabasePanelTests()
    {
        Services.AddLogging();
        Services.AddLocalization();
        Services.AddMudServices();
        Services.AddSingleton<IKeyInterceptorService>(ServersKubeconfigSaveTests.NullProxy<IKeyInterceptorService>.Create());
        Services.AddSingleton<IDockerService>(EnvDocker.Create(_envReads));
        Services.AddSingleton<IDatabaseService>(_db);
        Services.AddSingleton<IHostCommandExecutor>(_host);
        Services.AddSingleton<IUiMutationRunner>(_mutations);
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    private static ContainerInfo Postgres() => new() { Id = "abc123", Name = "app-db", Image = "postgres:16", State = "running" };

    private IRenderedComponent<ContainerDatabasePanel> RenderPanel(AppRole role, ContainerDatabaseState state) =>
        Render<ContainerDatabasePanel>(p => p
            .Add(x => x.Container, Postgres())
            .Add(x => x.ContainerId, "abc123")
            .Add(x => x.ServerId, "srv-1")
            .Add(x => x.Role, role)
            .Add(x => x.State, state));

    private static Task InvokePrivate(IRenderedComponent<ContainerDatabasePanel> panel, string name)
    {
        var method = typeof(ContainerDatabasePanel).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        return panel.InvokeAsync(() => (Task)method.Invoke(panel.Instance, null)!);
    }

    [Fact]
    public async Task Opening_the_tab_loads_the_given_container_on_the_given_server_once()
    {
        var panel = RenderPanel(AppRole.Operator, new ContainerDatabaseState());

        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);

        panel.WaitForAssertion(() => Assert.Contains("users", panel.Markup));
        Assert.Contains("appuser", panel.Markup);
        Assert.Equal(("abc123", (string?)"srv-1"), Assert.Single(_envReads));
        Assert.Equal(1, _db.DatabaseListings);
        Assert.Equal(("abc123", "appdb", (string?)"srv-1"), _db.LastTables);
    }

    [Fact]
    public async Task A_tab_switch_keeps_the_loaded_data_the_query_and_a_running_import()
    {
        var state = new ContainerDatabaseState();
        var first = RenderPanel(AppRole.Admin, state);
        await first.InvokeAsync(first.Instance.EnsureLoadedAsync);
        state.DbQuery = "select 4711";
        state.ShowSeed = true;
        state.SeedFileName = "seed-4711.sql";
        state.DbSeeding = true;

        // Another tab becomes active: MudTabs disposes the panel; coming back renders a new one.
        await DisposeComponentsAsync();
        var second = RenderPanel(AppRole.Admin, state);
        await second.InvokeAsync(second.Instance.EnsureLoadedAsync);

        Assert.Equal(1, _db.DatabaseListings);
        Assert.Single(_envReads);
        // What the new panel shows comes from the shared state: the tables, the query, the chosen file, and the
        // running import's spinner with its button still disabled.
        second.WaitForAssertion(() => Assert.Contains("users", second.Markup));
        Assert.Contains("select 4711", second.Markup);
        Assert.Contains("seed-4711.sql", second.Markup);
        Assert.Contains("mud-progress-circular", second.Markup);
    }

    [Fact]
    public async Task An_operation_that_finishes_after_a_tab_switch_re_renders_the_panel_showing_it()
    {
        var state = new ContainerDatabaseState { ShowSeed = true, SeedFileName = "seed-4711.sql", DbSeeding = true };
        var panel = RenderPanel(AppRole.Admin, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);
        Assert.Contains("mud-progress-circular", panel.Markup);

        // The handler of the disposed panel finishes into the shared state and says so.
        state.DbSeeding = false;
        state.NotifyChanged();

        panel.WaitForAssertion(() => Assert.DoesNotContain("mud-progress-circular", panel.Markup));
    }

    [Fact]
    public async Task A_migration_below_the_admin_role_is_refused_through_the_gateway_with_the_right_target()
    {
        var panel = RenderPanel(AppRole.Operator, new ContainerDatabaseState());
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);

        await InvokePrivate(panel, "RunMigration");

        var refusal = Assert.Single(_mutations.Refused);
        Assert.Equal("container.exec", refusal.Capability);
        Assert.Equal("abc123", refusal.Arguments.GetProperty("containerId").GetString());
        Assert.Equal("app-db", refusal.Arguments.GetProperty("name").GetString());
        Assert.Equal("srv-1", refusal.Arguments.GetProperty("serverId").GetString());
        Assert.Empty(_mutations.Ran);
    }

    [Fact]
    public async Task An_admin_query_runs_inside_the_db_query_decision_for_the_given_container()
    {
        var state = new ContainerDatabaseState();
        var panel = RenderPanel(AppRole.Admin, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);
        state.DbQuery = "select count(*) from users";

        await InvokePrivate(panel, "ExecuteQuery");

        var run = Assert.Single(_mutations.Ran);
        Assert.Equal("db.query", run.Capability);
        Assert.Equal("abc123", run.Arguments.GetProperty("containerId").GetString());
        Assert.Equal("srv-1", run.Arguments.GetProperty("serverId").GetString());
        Assert.Equal(("abc123", "select count(*) from users", (string?)"srv-1"), _db.LastQuery);
        Assert.Empty(_mutations.Refused);
        Assert.True(state.DbResult?.Success);
    }

    /// <summary>Records each command with the secrets delivered beside it (what the real executor would hand on).</summary>
    private sealed class SecretsRecordingHost : IHostCommandExecutor
    {
        public List<(string Command, IReadOnlyList<KeyValuePair<string, string>> Secrets)> Calls { get; } = [];
        public CommandResult Answer { get; set; } = new() { ExitCode = 0, Output = "" };

        public Task<CommandResult> ExecuteAsync(string serverId, string command, TimeSpan? timeout = null,
            CancellationToken ct = default, int? maxOutputChars = null)
        {
            Calls.Add((command, Whiskers.Services.Server.HostCommandSecrets.Current.ToList()));
            return Task.FromResult(Answer);
        }

        public Task<CommandResult> ExecuteMutationAsync(string serverId, string command, TimeSpan? timeout = null,
            CancellationToken ct = default, int? maxOutputChars = null) => ExecuteAsync(serverId, command, timeout, ct, maxOutputChars);
    }

    [Theory]
    [InlineData("RunMigration")]
    [InlineData("RollbackMigration")]
    public async Task A_migration_whose_output_was_cut_is_not_shown_as_a_success(string flow)
    {
        // The commands end in "|| echo 'NO_ARTISAN'": a failure has exit code 0 and stands at the end of the output.
        Services.AddSingleton(ConfirmingDialogs.Create());
        _host.Answer = new CommandResult { ExitCode = 0, Output = "migrating …", OutputTruncated = true };
        var state = new ContainerDatabaseState();
        var panel = RenderPanel(AppRole.Admin, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);

        await InvokePrivate(panel, flow);

        Assert.Single(_host.Calls);
        Assert.False(state.MigrationSuccess);
    }

    [Fact]
    public async Task An_import_names_the_database_password_and_delivers_it_beside_the_command()
    {
        // Fable review: the SQL import and seed put the password into the host's command line
        // (PGPASSWORD='…' psql), visible in its process list and in every log of the command.
        var state = new ContainerDatabaseState();
        var panel = RenderPanel(AppRole.Admin, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);

        var secret = (IReadOnlyList<KeyValuePair<string, string>>)typeof(ContainerDatabasePanel)
            .GetMethod("DbPasswordSecret", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(panel.Instance, null)!;
        Assert.Equal([new KeyValuePair<string, string>("PGPASSWORD", "pw")], secret);

        var exec = typeof(ContainerDatabasePanel).GetMethod("ExecInContainerViaHost", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await panel.InvokeAsync(() => (Task)exec.Invoke(panel.Instance,
            ["db.query", new[] { "sh", "-c", "psql -U 'appuser' -d 'appdb'" }, TimeSpan.FromMinutes(1), null, "select 1", "appdb", null, secret])!);

        var (command, delivered) = Assert.Single(_host.Calls);
        Assert.StartsWith("docker exec -e PGPASSWORD -- 'abc123' ", command);
        Assert.DoesNotContain("pw'", command);
        Assert.Equal(secret, delivered);
        Assert.Empty(Whiskers.Services.Server.HostCommandSecrets.Current);   // only for that one call
    }

    /// <summary>Answers every confirmation with yes, so the flows behind one can run.</summary>
    private class ConfirmingDialogs : ServersKubeconfigSaveTests.NullProxy<IDialogService>
    {
        public static new IDialogService Create() => DispatchProxy.Create<IDialogService, ConfirmingDialogs>();

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IDialogService.ShowMessageBoxAsync)
                ? Task.FromResult<bool?>(true)
                : base.Invoke(method, args);
    }

    [Theory]
    [InlineData("ExecuteMigrationFile")]
    [InlineData("ExecuteSeedFile")]
    public async Task Running_a_sql_file_delivers_the_database_password_beside_the_command(string flow)
    {
        Services.AddSingleton(ConfirmingDialogs.Create());
        var state = new ContainerDatabaseState
        {
            MigrationFileData = "select 1;"u8.ToArray(), MigrationFileName = "m.sql",
            SeedFileData = "insert into t values (1);"u8.ToArray(), SeedFileName = "seed.sql",
        };
        var panel = RenderPanel(AppRole.Admin, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);

        await InvokePrivate(panel, flow);

        var (command, delivered) = Assert.Single(_host.Calls);
        Assert.StartsWith("docker exec -e PGPASSWORD -- 'abc123' ", command);
        Assert.Equal([new KeyValuePair<string, string>("PGPASSWORD", "pw")], delivered);
    }

    // Review 1.0.0 (T3): a file the database does not import echoed a hint with exit code 0 and was shown as a success.
    [Theory]
    [InlineData("seed.csv")]
    [InlineData("seed.json")]
    public async Task A_file_the_database_does_not_import_is_refused_before_anything_runs(string file)
    {
        Services.AddSingleton(ConfirmingDialogs.Create());
        var state = new ContainerDatabaseState { SeedFileData = "a,b\n1,2"u8.ToArray(), SeedFileName = file };
        var panel = RenderPanel(AppRole.Admin, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);

        await InvokePrivate(panel, "ExecuteSeedFile");

        Assert.Empty(_host.Calls);
        Assert.False(state.SeedSuccess);
        Assert.Contains("ContainerDetail_Db_ImportUnsupported", state.SeedOutput);
    }

    // Review 1.0.0 (T3): an Operator was offered the query builder's Execute and the table's quick queries, all
    // db.query (Admin), which the gateway then refused.
    [Theory]
    [InlineData(AppRole.Operator, true)]
    [InlineData(AppRole.Admin, false)]
    public async Task The_query_buttons_are_disabled_below_the_gateway_level(AppRole role, bool disabled)
    {
        var state = new ContainerDatabaseState();
        var panel = RenderPanel(role, state);
        await panel.InvokeAsync(panel.Instance.EnsureLoadedAsync);
        state.DbSelectedTable = "users";
        state.QbTable = "users";
        state.NotifyChanged();

        panel.WaitForAssertion(() => Assert.Contains("ContainerDetail_Db_Preview50", panel.Markup));
        var quick = panel.FindAll("button").Where(b => b.TextContent.Trim() is "ContainerDetail_Db_Preview50" or "COUNT"
            or "ContainerDetail_Db_AllCsv").ToList();
        var execute = panel.FindAll("button").Where(b => b.TextContent.Trim() == "ContainerDetail_Db_Execute").ToList();
        Assert.Equal(3, quick.Count);
        Assert.NotEmpty(execute);   // the builder's (and, for an Admin, the editor's)
        Assert.All(quick, b => Assert.Equal(disabled, b.HasAttribute("disabled")));
        if (disabled) Assert.All(execute, b => Assert.True(b.HasAttribute("disabled")));
    }

    [Fact]
    public void No_command_on_the_database_panel_carries_the_password_itself()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Whiskers.slnx"))) dir = dir.Parent;
        var source = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Whiskers", "Components", "Pages", "ContainerDatabasePanel.razor"));

        Assert.DoesNotMatch(@"(PGPASSWORD|MYSQL_PWD|REDISCLI_AUTH|NEO4J_PASSWORD)=", source);
        Assert.DoesNotMatch(@"\{Quote\(State\.DbCreds\.Password\)\}", source);
    }

    private sealed class CannedDatabase : IDatabaseService
    {
        public int DatabaseListings { get; private set; }
        public (string, string, string?) LastTables { get; private set; }
        public (string, string, string?) LastQuery { get; private set; }

        public Task<List<string>> GetDatabasesAsync(string containerId, DatabaseType dbType, DatabaseCredentials creds, string? serverId = null,
            CancellationToken ct = default)
        {
            DatabaseListings++;
            return Task.FromResult(new List<string> { "appdb", "postgres" });
        }

        public Task<List<TableInfo>> GetTablesAsync(string containerId, string database, DatabaseType dbType, DatabaseCredentials creds, string? serverId = null,
            CancellationToken ct = default)
        {
            LastTables = (containerId, database, serverId);
            return Task.FromResult(new List<TableInfo> { new() { Name = "users", RowCount = 3 } });
        }

        public Task<List<ColumnInfo>> GetSchemaAsync(string containerId, string database, string table, DatabaseType dbType, DatabaseCredentials creds, string? serverId = null,
            CancellationToken ct = default) =>
            Task.FromResult(new List<ColumnInfo>());

        public Task<QueryResult> ExecuteQueryAsync(string containerId, string query, DatabaseType dbType, DatabaseCredentials creds, string? serverId = null,
            CancellationToken ct = default)
        {
            LastQuery = (containerId, query, serverId);
            return Task.FromResult(new QueryResult { Columns = ["count"], Rows = [["3"]], RowCount = 1 });
        }

        public Task<(bool Success, string FilePath, long SizeBytes, string Error)> BackupDatabaseAsync(string containerId, string database,
            DatabaseType dbType, DatabaseCredentials creds, string? serverId = null, string? containerName = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("not expected");
    }

    /// <summary>A Docker service whose only answer is the container env the credentials are read from; it records
    /// which container on which server it was asked about.</summary>
    private class EnvDocker : ServersKubeconfigSaveTests.NullProxy<IDockerService>
    {
        private List<(string, string?)> _reads = null!;

        public static IDockerService Create(List<(string, string?)> reads)
        {
            var proxy = DispatchProxy.Create<IDockerService, EnvDocker>();
            ((EnvDocker)(object)proxy)._reads = reads;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IDockerService.GetContainerEnvAsync)) return base.Invoke(method, args);
            _reads.Add(((string)args![0]!, (string?)args[1]));
            return Task.FromResult(new List<KeyValuePair<string, string>>
            {
                new("POSTGRES_USER", "appuser"), new("POSTGRES_PASSWORD", "pw"), new("POSTGRES_DB", "appdb"),
            });
        }
    }

    private sealed class Recording : IUiMutationRunner
    {
        public Task<T> RunAsync<TTarget, T>(string capabilityId, object arguments,
            Func<TTarget, CancellationToken, Task<T>> action, CancellationToken ct = default) where TTarget : ResolvedTarget =>
            RunAsync(capabilityId, arguments, token => action(TestTargets.Of<TTarget>(capabilityId, arguments), token), ct);

        public Task RunAsync<TTarget>(string capabilityId, object arguments,
            Func<TTarget, CancellationToken, Task> action, CancellationToken ct = default) where TTarget : ResolvedTarget =>
            RunAsync(capabilityId, arguments, token => action(TestTargets.Of<TTarget>(capabilityId, arguments), token), ct);

        public List<(string Capability, JsonElement Arguments)> Refused { get; } = [];
        public List<(string Capability, JsonElement Arguments)> Ran { get; } = [];

        private static JsonElement Json(object arguments) => JsonSerializer.SerializeToElement(arguments);

        public Task<T> RunAsync<T>(string capabilityId, object arguments, Func<CancellationToken, Task<T>> action,
            CancellationToken ct = default)
        {
            Ran.Add((capabilityId, Json(arguments)));
            return action(ct);
        }

        public Task RunAsync(string capabilityId, object arguments, Func<CancellationToken, Task> action,
            CancellationToken ct = default)
        {
            Ran.Add((capabilityId, Json(arguments)));
            return action(ct);
        }

        public Task RefuseAsync(string capabilityId, object arguments, string reason, CancellationToken ct = default)
        {
            Refused.Add((capabilityId, Json(arguments)));
            return Task.CompletedTask;
        }
    }
}
