namespace Temporalio.Tests.Client;

using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Converters;
using Xunit;

public class ScheduleActionStartWorkflowTests
{
    public static IEnumerable<object[]> VersioningOverrides() =>
        new List<object[]>
        {
            new object[] { new VersioningOverride.Pinned(new("deployment", "build")) },
            new object[] { new VersioningOverride.AutoUpgrade() },
            new object[] { new VersioningOverride.OneTime(new("deployment", "build")) },
        };

    [Fact]
    public async Task ToProtoAsync_StartDelay_Throws()
    {
        var action = ScheduleActionStartWorkflow.Create(
            "SomeWorkflow",
            Array.Empty<object?>(),
            new(id: "workflow", taskQueue: "queue")
            {
                StartDelay = TimeSpan.FromMinutes(1),
            });

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => action.ToProtoAsync("default", DataConverter.Default));
        Assert.Contains("Start delay", exception.Message);
    }

    [Fact]
    public async Task ToProtoAsync_RequestEagerStart_Throws()
    {
        var action = ScheduleActionStartWorkflow.Create(
            "SomeWorkflow",
            Array.Empty<object?>(),
            new(id: "workflow", taskQueue: "queue")
            {
                RequestEagerStart = true,
            });

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => action.ToProtoAsync("default", DataConverter.Default));
        Assert.Contains("Eager start", exception.Message);
    }

    [Theory]
    [MemberData(nameof(VersioningOverrides))]
    public async Task VersioningOverride_RoundTripsAcrossScheduleUpdate(
        VersioningOverride versioningOverride)
    {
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
