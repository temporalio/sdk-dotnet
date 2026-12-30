namespace Temporalio.Tests.History;

using Temporalio.Worker;

public static class HistoryFactories
{
    public const string KitchenSink = "Temporalio.Tests.History.HistoryFactories:CreateKitchenSink";

    public static WorkflowReplayer CreateKitchenSink() =>
        new(new WorkflowReplayerOptions().AddWorkflow<KitchenSinkWorkflow>());
}
