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

    // Historical harnesses may disable diagnostic analyzers, but must still compile generated implementations.
    [GeneratedRegex("^history-[0-9]+$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GeneratedCasePattern();
}
