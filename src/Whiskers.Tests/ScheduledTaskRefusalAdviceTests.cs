using Whiskers.Models;
using Whiskers.Services.Mutations;
using Whiskers.Services.Scheduler;
using Xunit;
using static Whiskers.Services.Scheduler.TaskExecutor;

namespace Whiskers.Tests;

/// <summary>The notification of a refused scheduled run advises from what refused it. A takeover is advised where it
/// helps (a lost or unverified owner, the agent's rules over a key- or agent-created task); a rule that binds every
/// owner says a takeover changes nothing, and a script command points to the trusted scripts. Tasks cannot be edited,
/// so the advice never says "change the task". The end-to-end cases (key-owned, unverified owner) run through the real
/// runner and gateway in <c>AutomationMutationRunnerTests</c>.</summary>
public class ScheduledTaskRefusalAdviceTests
{
    private const string Unanalysable =
        "Blocked by guardrails: The 'command' cannot be checked for protected resources (it runs a script, an interpreter " +
        "or a recipe whose content is not shown here).";

    private static ScheduledTaskEntity Task(ScheduledTaskType type, string? createdBy = "user:ops@example.com",
        string? createdVia = "user:ops@example.com") =>
        new() { TaskType = type, CreatedBy = createdBy, CreatedVia = createdVia };

    private static RefusalCause Cause(string reason, string[] rules, OwnerState? state = OwnerState.Active,
        string? code = null, bool lost = false) => new(lost, state, rules, code, reason);

    [Fact]
    public void An_owner_without_authority_is_fixed_by_a_takeover() =>
        Assert.Contains("take it over",
            RefusalAdvice(Task(ScheduledTaskType.CustomCommand), Cause("x", [], lost: true)));

    [Fact]
    public void An_unverified_owner_is_fixed_by_signing_in_or_a_takeover()
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.ContainerRestart), Cause("x", [], OwnerState.Unverified));

        Assert.Contains("signed in once", advice);
        Assert.DoesNotContain("does not change this refusal", advice);
    }

    [Fact]
    public void An_unreadable_owner_store_is_named_as_such()
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.ContainerRestart), Cause("x", [], state: null));

        Assert.Contains("could not read", advice);
        Assert.DoesNotContain("take it over", advice);
    }

    [Theory]
    [InlineData("key:k1", "key:k1")]                       // owned by a key
    [InlineData("user:ops@example.com", "agent:s1")]       // created by an agent for its user
    [InlineData("user:ops@example.com", null)]             // provenance never recorded
    public void The_agents_rules_are_lifted_by_a_takeover(string createdBy, string? createdVia)
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.CustomCommand, createdBy, createdVia),
            Cause("Unattended run refused: it needs a confirmation nobody can give.", ["confirmation"],
                code: MutationReasonCodes.UnattendedConfirm));

        Assert.Contains("rules of the agent or key", advice);
        Assert.Contains("take it over", advice);
    }

    [Fact]
    public void A_refused_script_command_points_to_trusted_scripts_for_this_very_task()
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.CustomCommand), Cause(Unanalysable, ["protected-resource"]));

        Assert.Contains("does not change this refusal", advice);
        Assert.Contains("Trusted scripts", advice);
        Assert.Contains("this task's scheduled runs then pass", advice);
        Assert.DoesNotContain("delete", advice);
        Assert.DoesNotContain("Change what the task", advice);
    }

    [Fact]
    public void A_run_time_command_is_never_told_to_be_deleted_and_created_again_as_a_script()
    {
        // A new task that calls a trusted script cannot be saved yet (contract 0024 is a draft): following a
        // "delete and re-create" advice would lose the task.
        var advice = RefusalAdvice(Task(ScheduledTaskType.CustomCommand), Cause(
            "Blocked by guardrails: The 'command' cannot be checked for protected resources (it builds what it acts on " +
            "at run time).", ["protected-resource"]));

        Assert.Contains("cannot be saved yet", advice);
        Assert.Contains("keep this one", advice);
        Assert.DoesNotContain("delete", advice);
    }

    [Fact]
    public void The_owners_own_ceiling_is_lifted_by_a_takeover()
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.CustomCommand), Cause("Blocked by guardrails: x", ["principal-ceiling"]));

        Assert.Contains("take it over", advice);
        Assert.DoesNotContain("does not change this refusal", advice);
    }

    [Fact]
    public void A_switched_off_capability_wins_over_an_unverified_owner()
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.ContainerRestart),
            Cause("Refused: 'restart_container' is disabled in Settings → MCP.", [], OwnerState.Unverified));

        Assert.Contains("Settings → MCP", advice);
        Assert.DoesNotContain("signed in", advice);
        Assert.DoesNotContain("can also take it over", advice);
    }

    [Fact]
    public void A_key_owned_script_task_is_still_told_that_a_takeover_changes_nothing()
    {
        // The protected-resource rule binds a person too: the agent's rules are not what refused it.
        var advice = RefusalAdvice(Task(ScheduledTaskType.CustomCommand, "key:k1", "key:k1"),
            Cause(Unanalysable, ["protected-resource"]));

        Assert.Contains("does not change this refusal", advice);
        Assert.DoesNotContain("rules of the agent or key", advice);
    }

    [Theory]
    [InlineData("read-only-mode")]
    [InlineData("protected-resource")]
    [InlineData("trusted-script-approval")]
    public void Rules_for_every_owner_are_not_lifted_by_a_takeover(string rule)
    {
        var advice = RefusalAdvice(Task(ScheduledTaskType.VolumeBackup), Cause("Blocked by guardrails: x", [rule]));

        Assert.Contains("does not change this refusal", advice);
        Assert.Contains("cannot be edited", advice);
        Assert.DoesNotContain("Trusted scripts", advice);
    }

    [Fact]
    public void A_switched_off_capability_is_not_lifted_by_a_takeover() =>
        Assert.Contains("does not change this refusal", RefusalAdvice(Task(ScheduledTaskType.ContainerRestart, "key:k1", "key:k1"),
            Cause("Refused: 'restart_container' is disabled in Settings → MCP.", [])));

    [Fact]
    public void A_task_name_that_quotes_the_settings_words_is_not_taken_for_a_switched_off_capability()
    {
        // The level refusal names the principal, and so the task: a name with the words must not pass for the gateway's
        // own sentence.
        var advice = RefusalAdvice(Task(ScheduledTaskType.ContainerRestart), Cause(
            "Refused: 'container.restart' requires 'write'; Scheduled task 'x is disabled in Settings → MCP.' (owner ops) " +
            "holds 'read'.", [], OwnerState.Unverified));

        Assert.Contains("signed in once", advice);
        Assert.DoesNotContain("switch the capability on", advice);
    }

    [Fact]
    public void A_refusal_whose_reason_says_it_all_gets_no_advice() =>
        Assert.Equal("", RefusalAdvice(Task(ScheduledTaskType.DbBackup), Cause("Container not found: db", [])));
}
