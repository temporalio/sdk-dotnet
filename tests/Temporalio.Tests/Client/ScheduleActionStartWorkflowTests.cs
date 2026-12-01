namespace Temporalio.Tests.Client;

using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Converters;
using Xunit;

public class ScheduleActionStartWorkflowTests
{
    [Fact]
    public async Task VersioningOverride_RoundTripsAcrossScheduleUpdate()
    {
        var versioningOverride = new VersioningOverride.Pinned(new("deployment", "build"));
        var action = ScheduleActionStartWorkflow.Create(
            "SomeWorkflow",
            Array.Empty<object?>(),
            new(id: "workflow", taskQueue: "queue") { VersioningOverride = versioningOverride });

        var proto = (await action.ToProtoAsync("default", DataConverter.Default)).StartWorkflow;
        Assert.Equal(versioningOverride.ToProto(), proto.VersioningOverride);

        var described = await ScheduleActionStartWorkflow.FromProtoAsync(
            proto, "default", DataConverter.Default);
        Assert.Equal(versioningOverride, described.Options.VersioningOverride);

        described.Options.TaskTimeout = TimeSpan.FromMinutes(7);
        var updated = (await described.ToProtoAsync("default", DataConverter.Default)).StartWorkflow;
        Assert.Equal(versioningOverride.ToProto(), updated.VersioningOverride);
        Assert.Equal(described.Options.TaskTimeout, updated.WorkflowTaskTimeout.ToTimeSpan());
    }
}
