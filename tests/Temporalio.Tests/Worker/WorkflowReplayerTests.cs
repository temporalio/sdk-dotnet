namespace Temporalio.Tests.Worker;

using Temporalio.Activities;
using Temporalio.Common;
using Temporalio.Exceptions;
using Temporalio.Tests.Converters;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;

public class WorkflowReplayerTests : WorkflowEnvironmentTestBase
{
    public WorkflowReplayerTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    public static class SayHelloActivities
    {
        [Activity]
        public static string SayHello(string name) => $"Hello, {name}!";
    }

    public record SayHelloParams(
        string Name,
        bool ShouldWait = false,
        bool ShouldError = false,
        bool ShouldCauseNonDeterminism = false);

    [Workflow]
    public class SayHelloWorkflow
    {
        private bool waiting;
        private bool finish;

        [WorkflowRun]
        public async Task<string> RunAsync(SayHelloParams parms)
        {
            var result = await Workflow.ExecuteActivityAsync(
                () => SayHelloActivities.SayHello(parms.Name),
                new() { ScheduleToCloseTimeout = TimeSpan.FromMinutes(1) });

            // Wait if requested
            if (parms.ShouldWait)
            {
                waiting = true;
                await Workflow.WaitConditionAsync(() => finish);
                waiting = false;
            }

            // Throw if requested
            if (parms.ShouldError)
            {
                throw new ApplicationFailureException("Intentional error");
            }

            // Cause non-determinism if requested
            if (parms.ShouldCauseNonDeterminism && Workflow.Unsafe.IsReplaying)
            {
                await Workflow.DelayAsync(1);
            }

            return result;
        }

        [WorkflowSignal]
        public async Task FinishAsync() => finish = true;

        [WorkflowQuery]
        public bool Waiting() => waiting;
    }

    [Workflow]
    public class TransferTypeWorkflow
    {
        [WorkflowRun]
        public Task<string> Run(PayloadConverterTests.TransferTypeHookValue value) =>
            Task.FromResult(value.Value);
    }

    [Workflow]
    public class InvalidChildVersioningOverrideWorkflow
    {
        [WorkflowRun]
        public async Task RunAsync()
        {
            var exception = await Assert.ThrowsAsync<InvalidVersioningOverrideException>(() =>
                Workflow.StartChildWorkflowAsync(
                    "ChildWorkflow",
                    Array.Empty<object?>(),
                    new()
                    {
                        Id = $"{Workflow.Info.WorkflowId}-child",
                        VersioningOverride = new VersioningOverride.Pinned(
                            new WorkerDeploymentVersion("deployment", "build")),
                    }));
            Assert.Equal($"{Workflow.Info.WorkflowId}-child", exception.WorkflowId);
            Assert.Equal("ChildWorkflow", exception.WorkflowType);
        }
    }

    public static WorkflowReplayer CreateInvalidChildVersioningHistoryReplayer() =>
        new(new WorkflowReplayerOptions().AddWorkflow<InvalidChildVersioningOverrideWorkflow>());

    public static WorkflowReplayer CreateTransferTypeHistoryReplayer() =>
        new(new WorkflowReplayerOptions().AddWorkflow<TransferTypeWorkflow>());

    [History.HistoryFact(nameof(CreateInvalidChildVersioningHistoryReplayer))]
    public async Task ReplayWorkflowAsync_InvalidChildVersioningOverrideFromServer_ThrowsTypedException()
    {
        using var worker = new TemporalWorker(
            Client,
            new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddWorkflow<InvalidChildVersioningOverrideWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            var handle = await Client.StartWorkflowAsync(
                (InvalidChildVersioningOverrideWorkflow wf) => wf.RunAsync(),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
            await handle.GetResultAsync();

            var history = await handle.FetchHistoryAsync();
            var failure = Assert.Single(
                history.Events, evt => evt.StartChildWorkflowExecutionFailedEventAttributes != null).
                    StartChildWorkflowExecutionFailedEventAttributes;
            Assert.Equal(
                Temporalio.Api.Enums.V1.StartChildWorkflowExecutionFailedCause.InvalidVersioningOverride,
                failure.Cause);
            var result = await new WorkflowReplayer(
                new WorkflowReplayerOptions().AddWorkflow<InvalidChildVersioningOverrideWorkflow>()).
                    ReplayWorkflowAsync(history);
            Assert.Null(result.ReplayFailure);
        });
    }

    [History.HistoryFact(nameof(CreateTransferTypeHistoryReplayer))]
    public async Task ReplayWorkflowAsync_TransferTypeConvertibleInput_Succeeds()
    {
        using var worker = new TemporalWorker(
            Env.Client, new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddWorkflow<TransferTypeWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            var handle = await Env.Client.StartWorkflowAsync(
                (TransferTypeWorkflow wf) => wf.Run(new("transfer-type-value")),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
            Assert.Equal("transfer-type-value", await handle.GetResultAsync());

            var result = await new WorkflowReplayer(
                new WorkflowReplayerOptions().AddWorkflow<TransferTypeWorkflow>()).
                    ReplayWorkflowAsync(await handle.FetchHistoryAsync());
            Assert.Null(result.ReplayFailure);
        });
    }

    public static WorkflowReplayer CreateHistoryReplayer() =>
        new(new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>());

    [History.HistoryFact(nameof(CreateHistoryReplayer))]
    public async Task ReplayWorkflowAsync_SimpleRun_Succeeds()
    {
        using var worker = new TemporalWorker(
            Env.Client, new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddActivity(SayHelloActivities.SayHello).AddWorkflow<SayHelloWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            // Run workflow to completion
            var arg = new SayHelloParams("Temporal");
            var handle = await Env.Client.StartWorkflowAsync(
                (SayHelloWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
            Assert.Equal("Hello, Temporal!", await handle.GetResultAsync());

            // Collect history and replay it
            var result = await new WorkflowReplayer(
                new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>()).
                    ReplayWorkflowAsync(await handle.FetchHistoryAsync());
            Assert.Null(result.ReplayFailure);
        });
    }

    [Fact]
    public async Task ReplayWorkflowAsync_SimpleRunFromJson_Succeeds()
    {
        // Replay history from JSON
        var json = TestUtils.ReadAllFileText("Histories/replayer-test.complete.json");
        var result = await new WorkflowReplayer(
            new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>()).
                ReplayWorkflowAsync(WorkflowHistory.FromJson("some-id", json));
        Assert.Null(result.ReplayFailure);
    }

    [History.HistoryFact(nameof(CreateHistoryReplayer))]
    public async Task ReplayWorkflowAsync_IncompleteRun_Succeeds()
    {
        using var worker = new TemporalWorker(
            Env.Client, new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddActivity(SayHelloActivities.SayHello).AddWorkflow<SayHelloWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            // Start workflow
            var arg = new SayHelloParams("Temporal", ShouldWait: true);
            var handle = await Env.Client.StartWorkflowAsync(
                (SayHelloWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
            // Wait until waiting
            await AssertMore.EventuallyAsync(
                async () => Assert.True(await handle.QueryAsync(wf => wf.Waiting())));

            // Collect history and replay it
            var result = await new WorkflowReplayer(
                new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>()).
                    ReplayWorkflowAsync(await handle.FetchHistoryAsync());
            Assert.Null(result.ReplayFailure);
        });
    }

    [History.HistoryFact(nameof(CreateHistoryReplayer))]
    public async Task ReplayWorkflowAsync_FailedRun_Succeeds()
    {
        using var worker = new TemporalWorker(
            Env.Client, new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddActivity(SayHelloActivities.SayHello).AddWorkflow<SayHelloWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            // Run workflow to completion
            var arg = new SayHelloParams("Temporal", ShouldError: true);
            var handle = await Env.Client.StartWorkflowAsync(
                (SayHelloWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
            await Assert.ThrowsAsync<WorkflowFailedException>(() => handle.GetResultAsync());

            // Collect history and replay it
            var result = await new WorkflowReplayer(
                new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>()).
                    ReplayWorkflowAsync(await handle.FetchHistoryAsync());
            Assert.Null(result.ReplayFailure);
        });
    }

    [Fact]
    public async Task ReplayWorkflowAsync_NonDeterministicRun_Fails()
    {
        using var worker = new TemporalWorker(
            Env.Client, new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddActivity(SayHelloActivities.SayHello).AddWorkflow<SayHelloWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            // Run workflow to completion
            var arg = new SayHelloParams("Temporal", ShouldCauseNonDeterminism: true);
            var handle = await Env.Client.StartWorkflowAsync(
                (SayHelloWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
            Assert.Equal("Hello, Temporal!", await handle.GetResultAsync());

            // Collect history and replay it
            var history = await handle.FetchHistoryAsync();
            var replayer = new WorkflowReplayer(
                new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>());
            var exc = await Assert.ThrowsAsync<WorkflowNondeterminismException>(
                async () => await replayer.ReplayWorkflowAsync(history));
            Assert.Contains("Nondeterminism", exc.Message);

            // Also confirm we can ask it not to throw
            var result = await replayer.ReplayWorkflowAsync(history, throwOnReplayFailure: false);
            exc = Assert.IsType<WorkflowNondeterminismException>(result.ReplayFailure);
            Assert.Contains("Nondeterminism", exc.Message);
        });
    }

    [Fact]
    public async Task ReplayWorkflowAsync_NonDeterministicRunFromJson_Fails()
    {
        // Replay history from JSON
        var history = WorkflowHistory.FromJson(
            "some-id",
            TestUtils.ReadAllFileText("Histories/replayer-test.nondeterministic.json"));
        var replayer = new WorkflowReplayer(
            new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>());
        var exc = await Assert.ThrowsAsync<WorkflowNondeterminismException>(
            () => replayer.ReplayWorkflowAsync(history));
        Assert.Contains("Nondeterminism", exc.Message);

        // Also confirm we can ask it not to throw
        var result = await replayer.ReplayWorkflowAsync(history, throwOnReplayFailure: false);
        exc = Assert.IsType<WorkflowNondeterminismException>(result.ReplayFailure);
        Assert.Contains("Nondeterminism", exc.Message);
    }

    [Fact]
    public async Task ReplayWorkflowAsync_MultipleHistories_WorksProperly()
    {
        static IEnumerable<WorkflowHistory> HistoryIter()
        {
            yield return WorkflowHistory.FromJson(
                "some-id1",
                TestUtils.ReadAllFileText("Histories/replayer-test.complete.json"));
            yield return WorkflowHistory.FromJson(
                "some-id1",
                TestUtils.ReadAllFileText("Histories/replayer-test.nondeterministic.json"));
        }

        // Fail slow sync iter
        var replayer = new WorkflowReplayer(
            new WorkflowReplayerOptions().AddWorkflow<SayHelloWorkflow>());
        var results = (await replayer.ReplayWorkflowsAsync(HistoryIter())).ToList();
        Assert.Equal(2, results.Count);
        Assert.Null(results[0].ReplayFailure);
        Assert.IsType<WorkflowNondeterminismException>(results[1].ReplayFailure);

        // Fail fast sync iter
        await Assert.ThrowsAsync<WorkflowNondeterminismException>(
            () => replayer.ReplayWorkflowsAsync(HistoryIter(), throwOnReplayFailure: true));

        static async IAsyncEnumerable<WorkflowHistory> HistoryIterAsync()
        {
            yield return WorkflowHistory.FromJson(
                "some-id1",
                TestUtils.ReadAllFileText("Histories/replayer-test.complete.json"));
            yield return WorkflowHistory.FromJson(
                "some-id1",
                TestUtils.ReadAllFileText("Histories/replayer-test.nondeterministic.json"));
        }

        // Fail slow sync iter
        var resultList = new List<WorkflowReplayResult>();
        await foreach (var res in replayer.ReplayWorkflowsAsync(HistoryIterAsync()))
        {
            resultList.Add(res);
        }
        Assert.Equal(2, resultList.Count);
        Assert.Null(resultList[0].ReplayFailure);
        Assert.IsType<WorkflowNondeterminismException>(resultList[1].ReplayFailure);

        // Fail fast async iter
        await Assert.ThrowsAsync<WorkflowNondeterminismException>(async () =>
        {
            await foreach (var res in replayer.ReplayWorkflowsAsync(HistoryIterAsync(), throwOnReplayFailure: true))
            {
            }
        });
    }
}
