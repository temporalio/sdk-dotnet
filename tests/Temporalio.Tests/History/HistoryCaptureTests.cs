namespace Temporalio.Tests.History;

using System.Text.RegularExpressions;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.History.V1;
using Temporalio.Common;
using Xunit;

public partial class HistoryCaptureTests
{
    [Theory]
    [InlineData(EventType.WorkflowTaskScheduled, false)]
    [InlineData(EventType.WorkflowTaskStarted, false)]
    [InlineData(EventType.WorkflowTaskFailed, false)]
    [InlineData(EventType.WorkflowTaskTimedOut, false)]
    [InlineData(EventType.WorkflowTaskCompleted, true)]
    public void HasReplayableWorkflowTask_RequiresCompletedTask(EventType taskEvent, bool expected)
    {
        var history = new WorkflowHistory("workflow", new[]
        {
            new HistoryEvent { EventType = EventType.WorkflowExecutionStarted },
            new HistoryEvent { EventType = taskEvent },
            new HistoryEvent { EventType = EventType.WorkflowExecutionTerminated },
        });
        Assert.Equal(expected, HistoryCapture.HasReplayableWorkflowTask(history));
    }

    [Fact]
    public void HasReplayableWorkflowTask_EmptyHistoryIsNotReplayable() =>
        Assert.False(HistoryCapture.HasReplayableWorkflowTask(
            new WorkflowHistory("workflow", Array.Empty<HistoryEvent>())));

    [Fact]
    public void SourceGenerators_RemainEnabledInHistoricalHarness() =>
        Assert.Matches(GeneratedCasePattern(), "history-123");

    [Theory]
    [InlineData(false, "CreateCancelDetailsHistoryReplayer")]
    [InlineData(true, "CreateCodecCancelDetailsHistoryReplayer")]
    public void TheoryFactory_UsesConcreteRowConfiguration(bool useCodec, string expected)
    {
        var method = typeof(Client.WorkflowHandleTests).GetMethod(
            nameof(Client.WorkflowHandleTests.GetResultAsync_CanceledWithDetails_HasDetails))!;
        Assert.Equal(expected, HistoryTestCase.ResolveFactory(method, new object[] { useCodec }));
    }

    [Fact]
    public void ReplayDependencySharing_RequiresExactIdentityAndBytes()
    {
        var assembly = typeof(HistoryCaptureTests).Assembly;
        Assert.True(HistoryReplayCommand.CanShareDependency(assembly.GetName(), assembly.Location, assembly));
        Assert.False(HistoryReplayCommand.CanShareDependency(
            assembly.GetName(), typeof(Temporalio.Worker.WorkflowReplayer).Assembly.Location, assembly));
        Assert.False(HistoryReplayCommand.CanShareDependency(
            typeof(Temporalio.Worker.WorkflowReplayer).Assembly.GetName(), assembly.Location, assembly));
    }

    // Historical harnesses may disable diagnostic analyzers, but must still compile generated implementations.
    [GeneratedRegex("^history-[0-9]+$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GeneratedCasePattern();
}
