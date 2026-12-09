namespace Temporalio.Tests.Client;

using Temporalio.Api.Schedule.V1;
using Temporalio.Client.Schedules;
using Xunit;

public class SchedulePolicyTests
{
    [Fact]
    public void KeepOriginalWorkflowId_Default_False()
    {
        var policy = new SchedulePolicy();

        Assert.False(policy.KeepOriginalWorkflowId);
        Assert.False(policy.ToProto().KeepOriginalWorkflowId);
    }

    [Fact]
    public void KeepOriginalWorkflowId_RoundTripsThroughProto()
    {
        var proto = new SchedulePolicies
        {
            KeepOriginalWorkflowId = true,
        };

        var policy = SchedulePolicy.FromProto(proto);
        Assert.True(policy.KeepOriginalWorkflowId);

        var updated = policy with { PauseOnFailure = true };
        var roundTripped = updated.ToProto();

        Assert.True(roundTripped.KeepOriginalWorkflowId);
        Assert.True(roundTripped.PauseOnFailure);
    }
}
