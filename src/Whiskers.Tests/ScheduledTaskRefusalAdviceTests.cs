using Whiskers.Models;
using Whiskers.Services.Scheduler;
using Xunit;

namespace Whiskers.Tests;

/// <summary>The notification of a refused scheduled run says what an admin can do. A takeover helps only when the
/// owner lost their authority; a guardrail refusal stays whoever owns the task, so it must not send the admin there.</summary>
public class ScheduledTaskRefusalAdviceTests
{
    [Fact]
    public void An_owner_without_authority_is_fixed_by_a_takeover()
    {
        var advice = TaskExecutor.RefusalAdvice(new ScheduledTaskEntity { TaskType = ScheduledTaskType.CustomCommand },
            ownerLostAuthority: true);

        Assert.Contains("take it over", advice);
    }

    [Fact]
    public void A_refused_script_command_names_trusted_scripts_not_a_takeover()
    {
        var advice = TaskExecutor.RefusalAdvice(new ScheduledTaskEntity { TaskType = ScheduledTaskType.CustomCommand },
            ownerLostAuthority: false);

        Assert.Contains("does not change this refusal", advice);
        Assert.Contains("Trusted scripts", advice);
        Assert.DoesNotContain("can take it over", advice);
    }

    [Theory]
    [InlineData(ScheduledTaskType.DbBackup)]
    [InlineData(ScheduledTaskType.VolumeBackup)]
    [InlineData(ScheduledTaskType.ContainerRestart)]
    public void Other_policy_refusals_do_not_send_the_admin_to_a_takeover(ScheduledTaskType type)
    {
        var advice = TaskExecutor.RefusalAdvice(new ScheduledTaskEntity { TaskType = type }, ownerLostAuthority: false);

        Assert.Contains("does not change this refusal", advice);
        Assert.DoesNotContain("Trusted scripts", advice);
    }
}
