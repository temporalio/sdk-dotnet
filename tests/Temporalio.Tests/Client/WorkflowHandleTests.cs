namespace Temporalio.Tests.Client;

using System;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Tests.Converters;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;

public class WorkflowHandleTests : WorkflowEnvironmentTestBase
{
    public WorkflowHandleTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [Workflow]
    public class CancelWithDetailsWorkflow
    {
        [WorkflowRun]
        public async Task RunAsync(string detail)
        {
            try
            {
                await Workflow.WaitConditionAsync(() => false);
            }
            catch (OperationCanceledException)
            {
                throw new Exceptions.CanceledFailureException("Canceled", new object?[] { detail });
            }
        }
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task GetResultAsync_ContinueAsNew_ProperlyFollowed()
    {
        // Start with a single round of continue as new
        var arg = new KSWorkflowParams(
            new KSAction(ContinueAsNew: new(WhileAboveZero: 1)));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));

        // Check result with and without following
        Assert.Equal(handle.ResultRunId, await handle.GetResultAsync());
        try
        {
            await handle.GetResultAsync(followRuns: false);
            Assert.Fail("Should have thrown an exception");
        }
        catch (Exceptions.WorkflowContinuedAsNewException ex)
        {
            Assert.NotEqual(handle.ResultRunId, ex.NewRunId);
            var continuedHandle = Client.GetWorkflowHandle<IKitchenSinkWorkflow, string>(handle.Id, runId: ex.NewRunId);
            Assert.Equal(handle.ResultRunId, await continuedHandle.GetResultAsync(followRuns: false));
        }
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task GetResultAsync_HandleWithRunId_ReturnsResultOfThatRun()
    {
        var id = $"workflow-{Guid.NewGuid()}";
        var firstArg = new KSWorkflowParams(new KSAction(Result: new(Value: "first")));
        var firstHandle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(firstArg),
            new(id: id, taskQueue: Env.KitchenSinkWorkerTaskQueue));
        Assert.Equal("first", await firstHandle.GetResultAsync());
        var secondArg = new KSWorkflowParams(new KSAction(Result: new(Value: "second")));
        await Client.ExecuteWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(secondArg),
            new(id: id, taskQueue: Env.KitchenSinkWorkerTaskQueue));

        var typedHandle = Client.GetWorkflowHandle<IKitchenSinkWorkflow, string>(id, runId: firstHandle.ResultRunId);
        Assert.Equal(firstHandle.ResultRunId, typedHandle.ResultRunId);
        Assert.Equal("first", await typedHandle.GetResultAsync());
        Assert.Equal("first", await typedHandle.GetResultAsync(followRuns: false));
        var untypedHandle = Client.GetWorkflowHandle(id, runId: firstHandle.ResultRunId);
        Assert.Equal("first", await untypedHandle.GetResultAsync<string>());
        Assert.Equal("second", await Client.GetWorkflowHandle(id).GetResultAsync<string>());
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task GetResultAsync_HandleWithRunIdOfContinuedRun_FollowsOnlyWhenAsked()
    {
        var arg = new KSWorkflowParams(
            new KSAction(ContinueAsNew: new(WhileAboveZero: 1)));
        var startHandle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));
        await startHandle.GetResultAsync();

        var handle = Client.GetWorkflowHandle<IKitchenSinkWorkflow, string>(
            startHandle.Id, runId: startHandle.ResultRunId);
        Assert.Equal(startHandle.ResultRunId, await handle.GetResultAsync());
        var exc = await Assert.ThrowsAsync<Exceptions.WorkflowContinuedAsNewException>(
            async () => await handle.GetResultAsync(followRuns: false));
        Assert.NotEqual(startHandle.ResultRunId, exc.NewRunId);
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task GetResultAsync_Failure_Throws()
    {
        var err = await Assert.ThrowsAsync<Exceptions.WorkflowFailedException>(async () =>
        {
            var arg = new KSWorkflowParams(new KSAction(
                Error: new(Message: "Some Message", Details: "Some Details")));
            await Client.ExecuteWorkflowAsync(
                (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));
        });
        var appErr = Assert.IsType<Exceptions.ApplicationFailureException>(err.InnerException);
        Assert.Equal("Some Message", appErr.Message);
        Assert.Equal("Some Details", appErr.Details.ElementAt<string>(0));
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task GetResultAsync_BenignFailure_Throws()
    {
        var err = await Assert.ThrowsAsync<Exceptions.WorkflowFailedException>(async () =>
        {
            var arg = new KSWorkflowParams(new KSAction(
                Error: new(Message: "Some Message", Details: "Some Details", IsBenign: true)));
            await Client.ExecuteWorkflowAsync(
                (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));
        });
        var appErr = Assert.IsType<Exceptions.ApplicationFailureException>(err.InnerException);
        Assert.Equal("Some Message", appErr.Message);
        Assert.Equal("Some Details", appErr.Details.ElementAt<string>(0));
        Assert.Equal(ApplicationErrorCategory.Benign, appErr.Category);
    }

    [Fact]
    public async Task GetResultAsync_NotFoundWorkflow_Throws()
    {
        var err = await Assert.ThrowsAsync<Exceptions.RpcException>(async () =>
            await Client.GetWorkflowHandle($"workflow-{Guid.NewGuid()}").GetResultAsync());
        Assert.Equal(Exceptions.RpcException.StatusCode.NotFound, err.Code);
    }

    [SkippableFact]
    public async Task GetResultAsync_Timeout_Throws()
    {
        throw new SkipException(
            "Bug in server on respecting deadline: https://github.com/temporalio/temporal/issues/8970");
#pragma warning disable CS0162 // Skipping because the above
        var arg = new KSWorkflowParams(new KSAction(Sleep: new(Millis: 50000)));
#pragma warning restore CS0162
        var err = await Assert.ThrowsAsync<Exceptions.RpcException>(async () =>
            await Client.ExecuteWorkflowAsync(
                (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue)
                {
                    Rpc = new() { Timeout = TimeSpan.FromSeconds(2) },
                }));
        Assert.True(
            err.Code == Exceptions.RpcException.StatusCode.Cancelled ||
            err.Code == Exceptions.RpcException.StatusCode.DeadlineExceeded,
            $"Unexpected code: {err.Code}");
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task GetResultAsync_CancellationToken_Throws()
    {
        using var cancelSource = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var arg = new KSWorkflowParams(new KSAction(Sleep: new(Millis: 50000)));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await Client.ExecuteWorkflowAsync(
                (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue)
                {
                    Rpc = new() { CancellationToken = cancelSource.Token },
                }));
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task SignalAsync_Simple_Succeeds()
    {
        // Start
        var arg = new KSWorkflowParams(ActionSignal: "SomeActionSignal");
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));

        // Send signal
        var signalArg = new KSAction(Result: new(Value: "Some String"));
        await handle.SignalAsync(wf => wf.SomeActionSignalAsync(signalArg));

        // Confirm result
        Assert.Equal("Some String", await handle.GetResultAsync());
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task QueryAsync_Simple_Succeeds()
    {
        // Start
        var arg = new KSWorkflowParams(new KSAction(QueryHandler: new(Name: "SomeQuery")));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));

        // Issue query
        var res = await handle.QueryAsync(wf => wf.SomeQuery("Some String"));

        // Confirm result
        Assert.Equal("Some String", res);
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task QueryAsync_WorkerFailure_Throws()
    {
        // Start
        var arg = new KSWorkflowParams(
            new KSAction(QueryHandler: new(Name: "SomeQuery", Error: "SomeError")));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));

        // Ensure proper failure
        var err = await Assert.ThrowsAsync<Exceptions.WorkflowQueryFailedException>(async () =>
            await handle.QueryAsync(wf => wf.SomeQuery("Some String")));
        Assert.Equal("SomeError", err.Message);
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task QueryAsync_Rejection_Throws()
    {
        // Start and confirm complete
        var arg = new KSWorkflowParams(
            new KSAction(QueryHandler: new(Name: "SomeQuery")),
            new KSAction(Result: new(Value: "Some String")));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));
        await handle.GetResultAsync();

        // Ensure proper failure if we have a reject condition
        var err = await Assert.ThrowsAsync<Exceptions.WorkflowQueryRejectedException>(async () =>
        {
            await handle.QueryAsync(wf => wf.SomeQuery("Some String"), new()
            {
                RejectCondition = QueryRejectCondition.NotOpen,
            });
        });
        Assert.Equal(WorkflowExecutionStatus.Completed, err.WorkflowStatus);
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task DescribeAsync_Simple_HasProperValues()
    {
        // Run
        var arg = new KSWorkflowParams(new KSAction(Result: new(Value: "Some String")));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));
        Assert.Equal("Some String", await handle.GetResultAsync());

        // Describe
        var desc = await handle.DescribeAsync();

        // Check values
        var beforeNow = DateTime.UtcNow.AddSeconds(-30);
        var afterNow = DateTime.UtcNow.AddSeconds(30);
        var temp = desc.CloseTime!.Value;
        Assert.InRange(desc.CloseTime!.Value, beforeNow, afterNow);
        Assert.InRange(desc.ExecutionTime!.Value, beforeNow, afterNow);
        Assert.Null(desc.ParentId);
        Assert.Null(desc.ParentRunId);
        Assert.Equal(handle.FirstExecutionRunId, desc.RunId);
        Assert.InRange(desc.StartTime, beforeNow, afterNow);
        Assert.Equal(WorkflowExecutionStatus.Completed, desc.Status);
        Assert.Equal(Env.KitchenSinkWorkerTaskQueue, desc.TaskQueue);
        Assert.Equal("kitchen_sink", desc.WorkflowType);
    }

    [History.HistoryFact(History.HistoryFactories.KitchenSink)]
    public async Task CancelAsync_Simple_ThrowsProperException()
    {
        // Start
        var arg = new KSWorkflowParams(new KSAction(Sleep: new(Millis: 50000)));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));

        // Cancel
        await handle.CancelAsync();

        // Wait for result
        var exc = await Assert.ThrowsAsync<Exceptions.WorkflowFailedException>(
            async () => await handle.GetResultAsync());
        Assert.IsType<Exceptions.CanceledFailureException>(exc.InnerException);
    }

    public static WorkflowReplayer CreateCancelDetailsHistoryReplayer() =>
        new(new WorkflowReplayerOptions().AddWorkflow<CancelWithDetailsWorkflow>());

    public static WorkflowReplayer CreateCodecCancelDetailsHistoryReplayer() =>
        new(new WorkflowReplayerOptions
        {
            DataConverter = Temporalio.Converters.DataConverter.Default with { PayloadCodec = new Base64PayloadCodec() },
        }.AddWorkflow<CancelWithDetailsWorkflow>());

    public static string SelectCancelDetailsHistoryFactory(bool useCodec) => useCodec ?
        nameof(CreateCodecCancelDetailsHistoryReplayer) : nameof(CreateCancelDetailsHistoryReplayer);

    [History.HistoryTheory(
        nameof(CreateCancelDetailsHistoryReplayer),
        FactorySelector = nameof(SelectCancelDetailsHistoryFactory))]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResultAsync_CanceledWithDetails_HasDetails(bool useCodec)
    {
        var client = Client;
        if (useCodec)
        {
            var options = (TemporalClientOptions)Client.Options.Clone();
            options.DataConverter = options.DataConverter with { PayloadCodec = new Base64PayloadCodec() };
            client = new TemporalClient(Client.Connection, options);
        }

        var taskQueue = $"tq-{Guid.NewGuid()}";
        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<CancelWithDetailsWorkflow>());
        await worker.ExecuteAsync(async () =>
        {
            var handle = await client.StartWorkflowAsync(
                (CancelWithDetailsWorkflow wf) => wf.RunAsync("Some details"),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue));
            await handle.CancelAsync();

            var exc = await Assert.ThrowsAsync<Exceptions.WorkflowFailedException>(
                async () => await handle.GetResultAsync());
            var inner = Assert.IsType<Exceptions.CanceledFailureException>(exc.InnerException);
            Assert.Equal("Some details", inner.Details.ElementAt<string>(0));
        });
    }

    [History.HistoryTheory(History.HistoryFactories.KitchenSink)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminateAsync_Simple_ThrowsProperException(bool useCodec)
    {
        // Start
        var arg = new KSWorkflowParams(new KSAction(Sleep: new(Millis: 50000)));
        var handle = await Client.StartWorkflowAsync(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue));

        if (useCodec)
        {
            var options = (TemporalClientOptions)Client.Options.Clone();
            options.DataConverter = options.DataConverter with { PayloadCodec = new Base64PayloadCodec() };
            var client = new TemporalClient(Client.Connection, options);
            handle = client.GetWorkflowHandle<IKitchenSinkWorkflow, string>(handle.Id, runId: handle.ResultRunId);
        }

        // Terminate
        await handle.TerminateAsync(
            "Some reason", new() { Details = new object[] { "Some details" } });

        // Wait for result
        var exc = await Assert.ThrowsAsync<Exceptions.WorkflowFailedException>(
            async () => await handle.GetResultAsync());
        var inner = Assert.IsType<Exceptions.TerminatedFailureException>(exc.InnerException);
        Assert.Equal("Some reason", inner.Message);
        Assert.Equal("Some details", inner.Details?.ElementAt<string>(0));
    }
}