namespace Temporalio.Tests.Worker;

using System.Collections.Concurrent;
using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Activities;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Client.Interceptors;
using Temporalio.Common;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Nexus;
using Temporalio.Worker;
using Temporalio.Worker.Interceptors;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;

[CloudTestExclusion(
    CloudTestExclusionReason.NeedsCloudAdaptation,
    "Requires Cloud Nexus endpoint setup and cleanup.")]
public class NexusWorkerTests : WorkflowEnvironmentTestBase
{
    public NexusWorkerTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [NexusService]
    public interface IStringService
    {
        [NexusOperation]
        string DoSomething(string name);
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class HandlerFactoryStringService
    {
        private readonly Func<IOperationHandler<string, string>> handlerFactory;

        public HandlerFactoryStringService(Func<IOperationHandler<string, string>> handlerFactory) =>
            this.handlerFactory = handlerFactory;

        [NexusOperationHandler]
        public IOperationHandler<string, string> DoSomething() => handlerFactory();
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class TemporalOperationStringService
    {
        private readonly Func<ITemporalNexusClient, string,
            Task<TemporalOperationResult<string>>> startFunc;

        public TemporalOperationStringService(
            Func<ITemporalNexusClient, string,
                Task<TemporalOperationResult<string>>> startFunc) =>
            this.startFunc = startFunc;

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoSomething(
            ITemporalNexusClient client, string input) =>
            startFunc(client, input);
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class AsyncFuncStringService
    {
        private readonly AsyncFuncOperationHandler handler;

        public AsyncFuncStringService(
            Func<OperationStartContext, string, Task<OperationStartResult<string>>> start,
            Func<OperationCancelContext, Task>? cancel = null) =>
            handler = new(start, cancel);

        [NexusOperationHandler]
        public IOperationHandler<string, string> DoSomething() => handler;

        private class AsyncFuncOperationHandler : IOperationHandler<string, string>
        {
            private readonly Func<OperationStartContext, string, Task<OperationStartResult<string>>> start;
            private readonly Func<OperationCancelContext, Task>? cancel;

            public AsyncFuncOperationHandler(
                Func<OperationStartContext, string, Task<OperationStartResult<string>>> start,
                Func<OperationCancelContext, Task>? cancel)
            {
                this.start = start;
                this.cancel = cancel;
            }

            public Task<OperationStartResult<string>> StartAsync(OperationStartContext context, string input) =>
                start(context, input);

            public Task CancelAsync(OperationCancelContext context) =>
                cancel is { } cancelFunc ? cancelFunc(context) : throw new NotImplementedException();
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_SimpleService_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpointName = $"nexus-endpoint-{workerOptions.TaskQueue}";
        var endpoint = await Env.TestEnv.CreateNexusEndpointAsync(
            endpointName, workerOptions.TaskQueue!);
        try
        {
            await RunInWorkflowAsync(workerOptions, async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpointName).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                Assert.Equal("Hello, some-name", result);
            });
        }
        finally
        {
            // We'll delete the endpoint on just this test to confirm that works
            await Env.TestEnv.DeleteNexusEndpointAsync(endpoint);
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ContextHasEndpoint()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) =>
                    NexusOperationExecutionContext.Current.Info.Endpoint)));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal(endpoint, result);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_InfoPopulatedAndInterceptorSeesHeaders()
    {
        var taskQueue = $"tq-{Guid.NewGuid()}";
        NexusOperationInfo? capturedInfo = null;
        var interceptor = new EventCaptureWorkerInterceptor();
        var options = new TemporalWorkerOptions(taskQueue)
        {
            Interceptors = new IWorkerInterceptor[] { interceptor },
        }.AddNexusService(new HandlerFactoryStringService(() =>
            OperationHandler.Sync<string, string>((_, name) =>
            {
                capturedInfo = NexusOperationExecutionContext.Current.Info;
                return name;
            })));
        var endpoint = await CreateNexusEndpointAsync(taskQueue);

        await RunInWorkflowAsync(options, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("some-name", result);
        });
        Assert.NotNull(capturedInfo);
        Assert.Equal(Client.Options.Namespace, capturedInfo.Namespace);
        Assert.Equal(taskQueue, capturedInfo.TaskQueue);
        Assert.Equal(endpoint, capturedInfo.Endpoint);
        Assert.Equal("StringService", capturedInfo.Service);
        Assert.Equal("DoSomething", capturedInfo.Operation);
        Assert.False(string.IsNullOrEmpty(capturedInfo.RequestId));
        // Handlers no longer see headers, so confirm interceptors still do. The server sends
        // request-timeout on every Nexus request, so it is present without the caller setting it.
        var startContext = Assert.IsType<OperationStartContext>(interceptor.StartContext);
        Assert.NotNull(startContext.Headers);
        Assert.True(startContext.Headers.ContainsKey("request-timeout"));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_InfoRequestId_DiffersPerOperation()
    {
        var requestIds = new ConcurrentQueue<string?>();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((_, name) =>
                {
                    requestIds.Enqueue(NexusOperationExecutionContext.Current.Info.RequestId);
                    return name;
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var nexusClient = Workflow.CreateNexusWorkflowClient<IStringService>(endpoint);
            await nexusClient.ExecuteNexusOperationAsync(svc => svc.DoSomething("first"));
            await nexusClient.ExecuteNexusOperationAsync(svc => svc.DoSomething("second"));
        });

        Assert.Collection(
            requestIds,
            first => Assert.False(string.IsNullOrEmpty(first)),
            second =>
            {
                Assert.False(string.IsNullOrEmpty(second));
                Assert.NotEqual(requestIds.First(), second);
            });
    }

    [Workflow]
    public class SimpleWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string name) => $"Hello from workflow, {name}";
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_SimpleWorkflow_Succeeds()
    {
        WorkflowRunOperationContext? capturedContext = null;
        NexusWorkflowRunHandle<string>? capturedRunHandle = null;
        // Build the worker options w/ the nexus service
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    async (WorkflowRunOperationContext context, string input) =>
                    {
                        capturedContext = context;
                        capturedRunHandle = await context.StartWorkflowAsync(
                            (SimpleWorkflow wf) => wf.RunAsync(input),
                            new() { Id = $"wf-{Guid.NewGuid()}" });
                        return capturedRunHandle;
                    }))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        // Run the Nexus client code in workflow
        var handle = await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("Hello from workflow, some-name", result);
        });

        // Check the Nexus context is as expected
        Assert.Equal("StringService", capturedContext!.HandlerContext.Service);
        Assert.Equal("DoSomething", capturedContext.HandlerContext.Operation);
        Assert.True(Guid.TryParse(capturedContext.HandlerContext.RequestId, out _));
        Assert.False(string.IsNullOrEmpty(capturedContext.HandlerContext.CallbackUrl));
        var wfEvent = Assert.Single(capturedContext.HandlerContext.InboundLinks).ToWorkflowEvent();
        Assert.Equal(handle.Id, wfEvent.WorkflowId);
        Assert.Equal(handle.ResultRunId, wfEvent.RunId);
        Assert.Equal(Api.Enums.V1.EventType.NexusOperationScheduled, wfEvent.EventRef.EventType);

        // Get the operation started event and check the link points to the started workflow
        var startEvent = Assert.Single(
            (await handle.FetchHistoryAsync()).Events,
            evt => evt.NexusOperationStartedEventAttributes != null);
        var link = Assert.Single(startEvent.Links);
        Assert.Equal(1, link.WorkflowEvent.EventRef.EventId);
        Assert.Equal(Api.Enums.V1.EventType.WorkflowExecutionStarted, link.WorkflowEvent.EventRef.EventType);
        Assert.Equal(capturedRunHandle!.WorkflowId, link.WorkflowEvent.WorkflowId);
    }

    [Workflow]
    public class DeclaredTaskWorkflow
    {
        [WorkflowRun]
        public Task RunAsync() => Task.FromResult("unexpected");
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_DeclaredTaskWorkflow_HasNoResult()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    (WorkflowRunOperationContext context, string input) =>
                        context.StartWorkflowAsync<string>(
                            "DeclaredTaskWorkflow",
                            Array.Empty<object?>(),
                            new() { Id = $"wf-{Guid.NewGuid()}" })))).
            AddWorkflow<DeclaredTaskWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var handle = await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Null(result);
        });

        var completedEvent = Assert.Single(
            (await handle.FetchHistoryAsync()).Events,
            evt => evt.NexusOperationCompletedEventAttributes != null);
        Assert.Equal(
            "binary/null",
            completedEvent.NexusOperationCompletedEventAttributes.Result.Metadata["encoding"].ToStringUtf8());
    }

    [Workflow]
    public class WaitForeverWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string name)
        {
            await Workflow.WaitConditionAsync(() => false);
            return "never-reached";
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_WaitForeverWorkflow_CanBeCanceled()
    {
        // Build the worker options w/ the nexus service
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    (WorkflowRunOperationContext context, string input) =>
                        context.StartWorkflowAsync(
                            (WaitForeverWorkflow wf) => wf.RunAsync(input),
                            new() { Id = $"wf-{Guid.NewGuid()}" })))).
            AddWorkflow<WaitForeverWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        // Run the Nexus client code in workflow, then cancel the whole workflow and confirm it
        // has expected exceptions
        var wfExc = await Assert.ThrowsAsync<WorkflowFailedException>(() => RunInWorkflowAsync(
            workerOptions,
            async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                Assert.Equal("Hello from workflow, some-name", result);
            },
            beforeGetResultFunc: async handle =>
            {
                // Wait for Nexus operation to get started
                await AssertMore.HasEventEventuallyAsync(
                    handle, evt => evt.NexusOperationStartedEventAttributes != null);
                // Now cancel entire workflow
                await handle.CancelAsync();
            }));
        Assert.IsType<CanceledFailureException>(wfExc.InnerException);

        // Do the same thing, but instead of cancelling whole workflow, we will cancel just the
        // operation
        wfExc = await Assert.ThrowsAsync<WorkflowFailedException>(() => RunInWorkflowAsync(
            workerOptions,
            async () =>
            {
                // Start with cancel token
                using var cancelSource = new CancellationTokenSource();
                var handle = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    StartNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new() { CancellationToken = cancelSource.Token });
                // Cancel and wait for result to bubble out cancel
#pragma warning disable CA1849 // Call async methods when in an async method
#pragma warning disable VSTHRD103 // Call async methods when in an async method
                // https://github.com/temporalio/sdk-dotnet/issues/327
                cancelSource.Cancel();
#pragma warning restore VSTHRD103 // Call async methods when in an async method
#pragma warning restore CA1849 // Call async methods when in an async method
                await handle.GetResultAsync();
            }));
        var inner = Assert.IsType<NexusOperationFailureException>(wfExc.InnerException);
        Assert.Equal(endpoint, inner.Endpoint);
        Assert.Equal("StringService", inner.Service);
        Assert.Equal("DoSomething", inner.Operation);
        Assert.IsType<CanceledFailureException>(inner.InnerException);

        // Also check the token
        var token = NexusWorkflowRunHandle<string>.FromToken(inner.OperationToken);
        Assert.Equal(Env.Client.Options.Namespace, token.Namespace);
        Assert.IsType<CanceledFailureException>(
            (await Assert.ThrowsAsync<WorkflowFailedException>(() =>
                Client.GetWorkflowHandle(token.WorkflowId).GetResultAsync())).InnerException);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_SyncTimeout_FailsAsExpected()
    {
        var cancellationReasonSource = new TaskCompletionSource<string?>();
        var neverCompletedSource = new TaskCompletionSource();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) =>
                {
                    try
                    {
                        await neverCompletedSource.Task.WaitAsync(ctx.CancellationToken);
                        cancellationReasonSource.TrySetResult("none");
                        return "done";
                    }
                    catch (TaskCanceledException)
                    {
                        cancellationReasonSource.TrySetResult(ctx.CancellationReason);
                        // A successful sync result here would race the server's timeout and could
                        // complete the operation, leaving the workflow to succeed. Throwing makes
                        // the server retry instead, re-invoking this handler, hence TrySetResult.
                        throw;
                    }
                    catch (Exception)
                    {
                        cancellationReasonSource.TrySetResult("other exception");
                        throw;
                    }
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // Confirm the workflow fails with the timeout
        var exc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new() { ScheduleToCloseTimeout = TimeSpan.FromSeconds(4) });
            }));
        var timeoutExc = Assert.IsType<TimeoutFailureException>(
            Assert.IsType<NexusOperationFailureException>(exc.InnerException).InnerException);
        Assert.Equal(TimeoutType.ScheduleToClose, timeoutExc.TimeoutType);
        // Check that it is cancelled for the proper reason
        using CancellationTokenSource timeoutSource = new(TimeSpan.FromSeconds(5));
        var reason = await cancellationReasonSource.Task.WaitAsync(timeoutSource.Token);
        Assert.Equal("timed out", reason);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_RequestDeadline_SetOnContext()
    {
        var requestDeadlineSource = new TaskCompletionSource<DateTime?>();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new AsyncFuncStringService(
                start: (ctx, input) =>
                {
                    requestDeadlineSource.SetResult(ctx.RequestDeadline);
                    return Task.FromResult(OperationStartResult.SyncResult($"Hello, {input}"));
                }));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("Hello, some-name", result);
        });
        // Server always sends a request timeout header, so the deadline should be set
        using CancellationTokenSource timeoutSource = new(TimeSpan.FromSeconds(5));
        Assert.NotNull(await requestDeadlineSource.Task.WaitAsync(timeoutSource.Token));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_OperationSummary_FoundInHistory()
    {
        string expectedSummary = "custom operation summary";

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) => name)));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var handle = await RunInWorkflowAsync(workerOptions, async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new() { Summary = expectedSummary });
            });

        HistoryEvent? nexusOperationScheduledEvent = null;
        await foreach (HistoryEvent historyEvent in handle.FetchHistoryEventsAsync())
        {
            if (historyEvent.NexusOperationScheduledEventAttributes is not null)
            {
                nexusOperationScheduledEvent = historyEvent;
            }
        }

        Assert.NotNull(nexusOperationScheduledEvent);
        string actualSummary = Client.Options.DataConverter.PayloadConverter.ToValue<string>(
            nexusOperationScheduledEvent.UserMetadata.Summary);
        Assert.Equal(expectedSummary, actualSummary);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ScheduleToStartTimeout_FailsAsExpected()
    {
        var cancellationReasonSource = new TaskCompletionSource<string?>();
        var neverCompletedSource = new TaskCompletionSource();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) =>
                {
                    try
                    {
                        await neverCompletedSource.Task.WaitAsync(ctx.CancellationToken);
                        cancellationReasonSource.TrySetResult("none");
                        return "done";
                    }
                    catch (TaskCanceledException)
                    {
                        cancellationReasonSource.TrySetResult(ctx.CancellationReason);
                        // A successful sync result here would race the server's timeout and could
                        // complete the operation, leaving the workflow to succeed. Throwing makes
                        // the server retry instead, re-invoking this handler, hence TrySetResult.
                        throw;
                    }
                    catch (Exception)
                    {
                        cancellationReasonSource.TrySetResult("other exception");
                        throw;
                    }
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // Confirm the workflow fails with the timeout
        var exc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new() { ScheduleToStartTimeout = TimeSpan.FromSeconds(5) });
            }));
        var timeoutExc = Assert.IsType<TimeoutFailureException>(
            Assert.IsType<NexusOperationFailureException>(exc.InnerException).InnerException);
        Assert.Equal(TimeoutType.ScheduleToStart, timeoutExc.TimeoutType);
        // Check that it is cancelled for the proper reason
        using CancellationTokenSource timeoutSource = new(TimeSpan.FromSeconds(5));
        var reason = await cancellationReasonSource.Task.WaitAsync(timeoutSource.Token);
        Assert.Equal("timed out", reason);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_StartToCloseTimeout_FailsAsExpected()
    {
        // Build a workflow-backed async operation that will never complete
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    (WorkflowRunOperationContext context, string input) =>
                        context.StartWorkflowAsync(
                            (WaitForeverWorkflow wf) => wf.RunAsync(input),
                            new() { Id = $"wf-{Guid.NewGuid()}" })))).
            AddWorkflow<WaitForeverWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // Confirm the workflow fails with the timeout
        var exc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new()
                        {
                            ScheduleToStartTimeout = TimeSpan.FromSeconds(30),
                            StartToCloseTimeout = TimeSpan.FromSeconds(2),
                        });
            }));
        var timeoutExc = Assert.IsType<TimeoutFailureException>(
            Assert.IsType<NexusOperationFailureException>(exc.InnerException).InnerException);
        Assert.Equal(TimeoutType.StartToClose, timeoutExc.TimeoutType);
    }

    [Workflow]
    public class WaitForSignalWorkflow
    {
        private bool signalReached;

        [WorkflowRun]
        public async Task<string> RunAsync(string name)
        {
            await Workflow.WaitConditionAsync(() => signalReached);
            return $"Hello, {name}!";
        }

        [WorkflowSignal]
        public async Task SignalAsync() => signalReached = true;
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_SimpleWorkflow_ConflictPolicy()
    {
        // Example of a Nexus service that creates a second operation with the same ID and
        // therefore will fail with conflict
        var workflowId = $"wf-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    (WorkflowRunOperationContext context, string input) =>
                        context.StartWorkflowAsync(
                            (WaitForSignalWorkflow wf) => wf.RunAsync(input),
                            new() { Id = workflowId })))).
            AddWorkflow<WaitForSignalWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // Run workflow, and check all the exception levels
        var exc = await Assert.ThrowsAnyAsync<Exception>(() => RunInWorkflowAsync(
            workerOptions,
            async () =>
            {
                // Start one Nexus operation which will succeed and another which will fail because
                // the second tries to start with the same ID
                var client = Workflow.CreateNexusWorkflowClient<IStringService>(endpoint);
                await client.StartNexusOperationAsync(svc => svc.DoSomething("some-name1"));
                await client.StartNexusOperationAsync(svc => svc.DoSomething("some-name2"));
            }));
        Assert.IsType<WorkflowFailedException>(exc);
        exc = exc.InnerException;
        Assert.IsType<NexusOperationFailureException>(exc);
        exc = exc.InnerException;
        Assert.IsType<HandlerException>(exc);
        exc = exc.InnerException;
        Assert.IsType<ApplicationFailureException>(exc);
        Assert.StartsWith("Workflow execution is already running", exc!.Message);

        // Example of a Nexus service that creates a second operation with the same ID, but this
        // time we set a conflict policy, so it will succeed
        workflowId = $"wf-{Guid.NewGuid()}";
        workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    (WorkflowRunOperationContext context, string input) =>
                        context.StartWorkflowAsync(
                            (WaitForSignalWorkflow wf) => wf.RunAsync(input),
                            new() { Id = workflowId, IdConflictPolicy = WorkflowIdConflictPolicy.UseExisting })))).
            AddWorkflow<WaitForSignalWorkflow>();
        endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // Run workflow
        List<string> results = new();
        await RunInWorkflowAsync(
            workerOptions,
            async () =>
            {
                // Start both Nexus operations which will both succeed and be backed by the same
                // operation
                var client = Workflow.CreateNexusWorkflowClient<IStringService>(endpoint);
                var handle1 = await client.StartNexusOperationAsync(svc => svc.DoSomething("some-name1"));
                var handle2 = await client.StartNexusOperationAsync(svc => svc.DoSomething("some-name2"));

                // Signal the workflow to complete
                await Workflow.GetExternalWorkflowHandle<WaitForSignalWorkflow>(workflowId).
                    SignalAsync(wf => wf.SignalAsync());

                // Set both results
                results.Add(await handle1.GetResultAsync());
                results.Add(await handle2.GetResultAsync());
            });
        // Confirm results are for only the first param sets
        Assert.Equal(new List<string> { "Hello, some-name1!", "Hello, some-name1!" }, results);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_HandlerSignal_ForwardsInboundLinks()
    {
        // A target workflow that the handler will signal from inside the operation. The signal it
        // issues must carry the inbound Nexus task links so the WorkflowExecutionSignaled event on
        // the target links back to the caller workflow.
        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var calleeWorkflowId = $"callee-{Guid.NewGuid()}";
        var callerWorkflowId = $"caller-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) =>
                {
                    await NexusOperationExecutionContext.Current.TemporalClient.
                        GetWorkflowHandle<WaitForSignalWorkflow>(calleeWorkflowId).
                        SignalAsync(wf => wf.SignalAsync());
                    return $"signaled {name}";
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        // Run the target workflow on its own worker/task queue so the handler can signal it.
        using var targetWorker = new TemporalWorker(
            Client, new TemporalWorkerOptions(targetTaskQueue).
                AddWorkflow<WaitForSignalWorkflow>());
        await targetWorker.ExecuteAsync(async () =>
        {
            var targetHandle = await Client.StartWorkflowAsync(
                (WaitForSignalWorkflow wf) => wf.RunAsync("target"),
                new(calleeWorkflowId, targetTaskQueue));

            var callerHandle = await RunInWorkflowAsync(
                workerOptions,
                async () =>
                {
                    var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                    Assert.Equal("signaled some-name", result);
                },
                callerWorkflowId: callerWorkflowId);

            // The target workflow's signal event should carry a link pointing back at the caller.
            var signalEvent = Assert.Single(
                (await targetHandle.FetchHistoryAsync()).Events,
                evt => evt.WorkflowExecutionSignaledEventAttributes != null);
            var link = Assert.Single(signalEvent.Links);
            Assert.Equal(callerHandle.Id, link.WorkflowEvent.WorkflowId);
            Assert.Equal(
                Api.Enums.V1.EventType.NexusOperationScheduled,
                link.WorkflowEvent.EventRef.EventType);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_HandlerStart_ForwardsInboundLinks()
    {
        // A handler that plain-starts a target workflow from inside the operation. The start request
        // must carry the inbound Nexus task links so the target's WorkflowExecutionStarted event
        // links back to the caller workflow. Request links work on any server (unlike backlinks), so
        // this is an unconditional [Fact].
        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var calleeWorkflowId = $"callee-{Guid.NewGuid()}";
        var callerWorkflowId = $"caller-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) =>
                {
                    await NexusOperationExecutionContext.Current.TemporalClient.StartWorkflowAsync(
                        (WaitForSignalWorkflow wf) => wf.RunAsync("target"),
                        new(calleeWorkflowId, targetTaskQueue));
                    return $"started {name}";
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        // Run a worker for the target task queue so the started workflow makes progress.
        using var targetWorker = new TemporalWorker(
            Client, new TemporalWorkerOptions(targetTaskQueue).
                AddWorkflow<WaitForSignalWorkflow>());
        await targetWorker.ExecuteAsync(async () =>
        {
            var callerHandle = await RunInWorkflowAsync(
                workerOptions,
                async () =>
                {
                    var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                    Assert.Equal("started some-name", result);
                },
                callerWorkflowId: callerWorkflowId);

            // The started workflow's WorkflowExecutionStarted event should carry a link pointing
            // back at the caller's NexusOperationScheduled event.
            var calleeHandle = Client.GetWorkflowHandle(calleeWorkflowId);
            var startedEvent = Assert.Single(
                (await calleeHandle.FetchHistoryAsync()).Events,
                evt => evt.WorkflowExecutionStartedEventAttributes != null);
            var link = Assert.Single(startedEvent.Links);
            Assert.Equal(callerHandle.Id, link.WorkflowEvent.WorkflowId);
            Assert.Equal(
                Api.Enums.V1.EventType.NexusOperationScheduled,
                link.WorkflowEvent.EventRef.EventType);
        });
    }

    [SkippableFact]
    public async Task ExecuteNexusOperationAsync_HandlerSignal_PropagatesBacklink()
    {
        // The backward direction is gated by the server's history.enableCHASMSignalBacklinks dynamic
        // config (which requires history.enableChasm); older servers leave the response link unset.
        // Run against such a server with ENABLE_SIGNAL_BACKLINK_TESTS=1 to exercise this end to end.
        Skip.IfNot(
            Environment.GetEnvironmentVariable("ENABLE_SIGNAL_BACKLINK_TESTS") == "1",
            "Set ENABLE_SIGNAL_BACKLINK_TESTS=1 and run against a server with " +
                "history.enableCHASMSignalBacklinks=true");

        // A target workflow the handler signals from inside the operation. The server returns a
        // backlink on the signal response pointing at the target's WorkflowExecutionSignaled event;
        // the SDK must propagate it onto the caller's NexusOperationCompleted event.
        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var calleeWorkflowId = $"callee-{Guid.NewGuid()}";
        var callerWorkflowId = $"caller-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) =>
                {
                    await NexusOperationExecutionContext.Current.TemporalClient.
                        GetWorkflowHandle<WaitForSignalWorkflow>(calleeWorkflowId).
                        SignalAsync(wf => wf.SignalAsync());
                    return $"signaled {name}";
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        using var targetWorker = new TemporalWorker(
            Client, new TemporalWorkerOptions(targetTaskQueue).
                AddWorkflow<WaitForSignalWorkflow>());
        await targetWorker.ExecuteAsync(async () =>
        {
            await Client.StartWorkflowAsync(
                (WaitForSignalWorkflow wf) => wf.RunAsync("target"),
                new(calleeWorkflowId, targetTaskQueue));

            var callerHandle = await RunInWorkflowAsync(
                workerOptions,
                async () =>
                {
                    var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                    Assert.Equal("signaled some-name", result);
                },
                callerWorkflowId: callerWorkflowId);

            // The caller's NexusOperationCompleted event should carry a backlink pointing at the
            // target's WorkflowExecutionSignaled event.
            var completedEvent = Assert.Single(
                (await callerHandle.FetchHistoryAsync()).Events,
                evt => evt.NexusOperationCompletedEventAttributes != null);
            var backlink = Assert.Single(completedEvent.Links);
            Assert.Equal(calleeWorkflowId, backlink.WorkflowEvent.WorkflowId);
            // Server PR temporalio/temporal#9897 keys these backlinks via RequestIdReference rather
            // than EventReference, so accept either oneof variant (matches the Java/Go/Python tests).
            var backlinkEventType = backlink.WorkflowEvent.RequestIdRef != null
                ? backlink.WorkflowEvent.RequestIdRef.EventType
                : backlink.WorkflowEvent.EventRef.EventType;
            Assert.Equal(Api.Enums.V1.EventType.WorkflowExecutionSignaled, backlinkEventType);
        });
    }

    [SkippableFact]
    public async Task ExecuteNexusOperationAsync_HandlerSignalsMultiple_PropagatesAllBacklinks()
    {
        // Integration-level counterpart to the unit-level accumulation tests: a single operation
        // handler signals several workflows and the server returns one backlink per signal, all of
        // which must land on the caller's single NexusOperationCompleted event (mirrors the
        // Java/Go/TypeScript multi-callee tests).
        Skip.IfNot(
            Environment.GetEnvironmentVariable("ENABLE_SIGNAL_BACKLINK_TESTS") == "1",
            "Set ENABLE_SIGNAL_BACKLINK_TESTS=1 and run against a server with " +
                "history.enableCHASMSignalBacklinks=true");

        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var multicallerWorkflowId = $"multicaller-{Guid.NewGuid()}";
        var targetWorkflowIds = new List<string>
        {
            $"multicallee-a-{Guid.NewGuid()}",
            $"multicallee-b-{Guid.NewGuid()}",
            $"multicallee-c-{Guid.NewGuid()}",
        };
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) =>
                {
                    foreach (var targetWorkflowId in targetWorkflowIds)
                    {
                        await NexusOperationExecutionContext.Current.TemporalClient.
                            GetWorkflowHandle<WaitForSignalWorkflow>(targetWorkflowId).
                            SignalAsync(wf => wf.SignalAsync());
                    }
                    return $"signaled {name}";
                })));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        using var targetWorker = new TemporalWorker(
            Client, new TemporalWorkerOptions(targetTaskQueue).
                AddWorkflow<WaitForSignalWorkflow>());
        await targetWorker.ExecuteAsync(async () =>
        {
            foreach (var targetWorkflowId in targetWorkflowIds)
            {
                await Client.StartWorkflowAsync(
                    (WaitForSignalWorkflow wf) => wf.RunAsync("target"),
                    new(targetWorkflowId, targetTaskQueue));
            }

            var callerHandle = await RunInWorkflowAsync(
                workerOptions,
                async () =>
                {
                    var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                    Assert.Equal("signaled some-name", result);
                },
                callerWorkflowId: multicallerWorkflowId);

            // The caller's NexusOperationCompleted event should carry one backlink per signalled
            // target, each pointing at that target's WorkflowExecutionSignaled event.
            var completedEvent = Assert.Single(
                (await callerHandle.FetchHistoryAsync()).Events,
                evt => evt.NexusOperationCompletedEventAttributes != null);
            Assert.Equal(targetWorkflowIds.Count, completedEvent.Links.Count);
            var linkedWorkflowIds = new HashSet<string>();
            foreach (var backlink in completedEvent.Links)
            {
                linkedWorkflowIds.Add(backlink.WorkflowEvent.WorkflowId);
                // Server PR temporalio/temporal#9897 keys these backlinks via RequestIdReference
                // rather than EventReference, so accept either oneof variant.
                var backlinkEventType = backlink.WorkflowEvent.RequestIdRef != null
                    ? backlink.WorkflowEvent.RequestIdRef.EventType
                    : backlink.WorkflowEvent.EventRef.EventType;
                Assert.Equal(Api.Enums.V1.EventType.WorkflowExecutionSignaled, backlinkEventType);
            }
            Assert.Equal(new HashSet<string>(targetWorkflowIds), linkedWorkflowIds);
        });
    }

    [SkippableFact]
    public async Task ExecuteNexusOperationAsync_AsyncHandlerSignal_PropagatesBacklinkOnStarted()
    {
        // Backlink propagation for an async operation: the handler signals a target workflow (the
        // server returns a backlink on the signal response) and then starts a backing workflow,
        // returning an async start result. Because the operation is async, the backlink must land on
        // the caller's NexusOperationStarted event (not NexusOperationCompleted). Gated like the
        // other backlink tests on a server with history.enableCHASMSignalBacklinks.
        Skip.IfNot(
            Environment.GetEnvironmentVariable("ENABLE_SIGNAL_BACKLINK_TESTS") == "1",
            "Set ENABLE_SIGNAL_BACKLINK_TESTS=1 and run against a server with " +
                "history.enableCHASMSignalBacklinks=true");

        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var calleeWorkflowId = $"async-callee-{Guid.NewGuid()}";
        var callerWorkflowId = $"async-caller-{Guid.NewGuid()}";
        var backingWorkflowId = $"async-callee-backing-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    async (WorkflowRunOperationContext context, string input) =>
                    {
                        // Signal the target; the server returns a backlink we must propagate.
                        await NexusOperationExecutionContext.Current.TemporalClient.
                            GetWorkflowHandle<WaitForSignalWorkflow>(calleeWorkflowId).
                            SignalAsync(wf => wf.SignalAsync());
                        // Start a backing workflow to make this an async operation.
                        return await context.StartWorkflowAsync(
                            (WaitForSignalWorkflow wf) => wf.RunAsync(input),
                            new() { Id = backingWorkflowId });
                    }))).
            AddWorkflow<WaitForSignalWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        using var targetWorker = new TemporalWorker(
            Client, new TemporalWorkerOptions(targetTaskQueue).
                AddWorkflow<WaitForSignalWorkflow>());
        await targetWorker.ExecuteAsync(async () =>
        {
            await Client.StartWorkflowAsync(
                (WaitForSignalWorkflow wf) => wf.RunAsync("target"),
                new(calleeWorkflowId, targetTaskQueue));

            var callerHandle = await RunInWorkflowAsync(
                workerOptions,
                async () =>
                {
                    // Start (not execute) so the workflow does not block on the backing workflow's
                    // completion; we only need the NexusOperationStarted event.
                    await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        StartNexusOperationAsync(svc => svc.DoSomething("some-name"));
                },
                callerWorkflowId: callerWorkflowId);

            // The caller's NexusOperationStarted event carries two links for an async workflow-run
            // operation: the operation->backing-workflow forward link (WorkflowExecutionStarted on
            // the backing workflow) and the signal backlink. Select the backlink pointing at the
            // signaled target, tolerating the backing-workflow link.
            var startedEvent = Assert.Single(
                (await callerHandle.FetchHistoryAsync()).Events,
                evt => evt.NexusOperationStartedEventAttributes != null);
            var backlink = Assert.Single(
                startedEvent.Links,
                link => link.WorkflowEvent?.WorkflowId == calleeWorkflowId);
            // Server PR temporalio/temporal#9897 keys these backlinks via RequestIdReference rather
            // than EventReference, so accept either oneof variant.
            var backlinkEventType = backlink.WorkflowEvent.RequestIdRef != null
                ? backlink.WorkflowEvent.RequestIdRef.EventType
                : backlink.WorkflowEvent.EventRef.EventType;
            Assert.Equal(Api.Enums.V1.EventType.WorkflowExecutionSignaled, backlinkEventType);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_BadArgs_FailsOperation()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) => "never reached")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // Converter failure is non-retryable BAD_REQUEST, so workflow should fail
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(
                workerOptions,
                // Use int as arg
                async () => await Workflow.CreateNexusWorkflowClient("StringService", endpoint).
                    ExecuteNexusOperationAsync<string>("DoSomething", 1234)));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.BadRequest, exc3.ErrorType);
        Assert.Equal(
            HandlerErrorRetryBehavior.NonRetryable, exc3.ErrorRetryBehavior);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_Untyped_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(
            workerOptions,
            async () => await Workflow.CreateNexusWorkflowClient("StringService", endpoint).
                ExecuteNexusOperationAsync<string>("DoSomething", "some-name"),
            checkResultFunc: async handle =>
                Assert.Equal("Hello, some-name", await handle.GetResultAsync()));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_InputManip_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    async (WorkflowRunOperationContext context, string input) =>
                        await context.StartWorkflowAsync(
                            (SimpleWorkflow wf) => wf.RunAsync($"{input}-suffixed"),
                            new() { Id = $"wf-{Guid.NewGuid()}" })))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("Hello from workflow, some-name-suffixed", result);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ApplicationFailure_NonRetryable()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) =>
                    throw new ApplicationFailureException("Intentional failure", nonRetryable: true)))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out with the Temporal Failure proto format:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- NexusRpc.Handlers.HandlerException : handler error (INTERNAL): Handler failed with non-retryable application error
        // ------------ Temporalio.Exceptions.ApplicationFailureException : Intentional failure
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"))));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.Internal, exc3.ErrorType);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Intentional failure", exc4.Message);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_OperationException_ProperlyFails()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) =>
                    throw OperationException.CreateFailed("Intentional failure")))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- Temporalio.Exceptions.ApplicationFailureException : Intentional failure
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"))));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<ApplicationFailureException>(exc2.InnerException);
        Assert.Equal("Intentional failure", exc3.Message);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_OperationExceptionWithCause_PreservesCauseChain()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) =>
                    throw OperationException.CreateFailed(
                        "Operation failed",
                        new ApplicationFailureException("Root cause", errorType: "CustomError"))))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- Temporalio.Exceptions.ApplicationFailureException : Operation failed
        // ------------ Temporalio.Exceptions.ApplicationFailureException : Root cause
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"))));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<ApplicationFailureException>(exc2.InnerException);
        Assert.Equal("Operation failed", exc3.Message);
        Assert.Equal("OperationError", exc3.ErrorType);
        Assert.True(exc3.NonRetryable);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Root cause", exc4.Message);
        Assert.Equal("CustomError", exc4.ErrorType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_OperationExceptionCanceled_ProperlyFails()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) =>
                    throw OperationException.CreateCanceled("Operation was canceled")))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- Temporalio.Exceptions.CanceledFailureException : Operation was canceled
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"))));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<CanceledFailureException>(exc2.InnerException);
        Assert.Equal("Operation was canceled", exc3.Message);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_OperationExceptionCanceledWithCause_PreservesCauseChain()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) =>
                    throw OperationException.CreateCanceled(
                        "Operation was canceled",
                        new ApplicationFailureException("Root cause", errorType: "CustomError"))))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- Temporalio.Exceptions.CanceledFailureException : Operation was canceled
        // ------------ Temporalio.Exceptions.ApplicationFailureException : Root cause
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"))));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<CanceledFailureException>(exc2.InnerException);
        Assert.Equal("Operation was canceled", exc3.Message);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Root cause", exc4.Message);
        Assert.Equal("CustomError", exc4.ErrorType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_HandlerException_ProperlyFails()
    {
        // Non-retryable
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) =>
                    throw new HandlerException(HandlerErrorType.BadRequest, "Intentional failure")))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out with Temporal Failure proto format:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- NexusRpc.Handlers.HandlerException : handler error (BAD_REQUEST): Intentional failure
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"))));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.BadRequest, exc3.ErrorType);
        Assert.Equal("Intentional failure", exc3.Message);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ManualDefinition_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddWorkflow<SimpleWorkflow>();
        var svcDefn = new ServiceDefinition(
            "my-service",
            new Dictionary<string, OperationDefinition>
            {
                ["my-operation"] = new OperationDefinition("my-operation", typeof(string), typeof(string)),
            });
        workerOptions.NexusServices.Add(new ServiceHandlerInstance(
            new ServiceDefinition(
                "my-service",
                new Dictionary<string, OperationDefinition>
                {
                    ["my-operation"] = new OperationDefinition("my-operation", typeof(string), typeof(string)),
                }),
            new Dictionary<string, IOperationHandler<object?, object?>>
            {
                ["my-operation"] = OperationHandler.Sync<object?, object?>(
                    (context, input) => $"manual-handler, param: {input}"),
            }));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient("my-service", endpoint).
                ExecuteNexusOperationAsync<string>("my-operation", "some-param");
            Assert.Equal("manual-handler, param: some-param", result);
        });
    }

    public class EventCaptureWorkerInterceptor : IWorkerInterceptor
    {
        public List<string> Events { get; } = new();

        public OperationStartContext? StartContext { get; private set; }

        public NexusOperationInboundInterceptor InterceptNexusOperation(
            NexusOperationInboundInterceptor nextInterceptor) =>
            new NexusInbound(this, nextInterceptor);

        private class NexusInbound : NexusOperationInboundInterceptor
        {
            private readonly EventCaptureWorkerInterceptor capture;

            public NexusInbound(
                EventCaptureWorkerInterceptor capture, NexusOperationInboundInterceptor next)
                : base(next) => this.capture = capture;

            public override Task<OperationStartResult<object?>> ExecuteNexusOperationStartAsync(
                ExecuteNexusOperationStartInput input)
            {
                capture.StartContext = input.Context;
                capture.Events.Add($"start-operation: {input.Context.Operation}");
                return base.ExecuteNexusOperationStartAsync(input);
            }

            public override Task ExecuteNexusOperationCancelAsync(ExecuteNexusOperationCancelInput input)
            {
                capture.Events.Add($"cancel-operation: {input.Context.Operation}");
                return base.ExecuteNexusOperationCancelAsync(input);
            }
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_Interceptor_Reached()
    {
        var workflowId = $"wf-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                WorkflowRunOperationHandler.FromHandleFactory(
                    (WorkflowRunOperationContext context, string input) =>
                        context.StartWorkflowAsync(
                            (WaitForSignalWorkflow wf) => wf.RunAsync(input),
                            new() { Id = workflowId })))).
            AddWorkflow<WaitForSignalWorkflow>();
        var interceptor = new EventCaptureWorkerInterceptor();
        workerOptions.Interceptors = new IWorkerInterceptor[] { interceptor };
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        var exc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(
                workerOptions,
                () => Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name")),
                beforeGetResultFunc: async handle =>
                {
                    // Wait for Nexus operation to get started
                    await AssertMore.HasEventEventuallyAsync(
                        handle, evt => evt.NexusOperationStartedEventAttributes != null);
                    // Now cancel entire workflow
                    await handle.CancelAsync();
                }));
        Assert.IsType<CanceledFailureException>(exc.InnerException);
        Assert.Equal(
            new List<string> { "start-operation: DoSomething", "cancel-operation: DoSomething" },
            interceptor.Events);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ServiceNotFound_ProperlyFails()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) => "never reached"))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- NexusRpc.Handlers.HandlerException : handler error (NOT_FOUND): Unrecognized service missing-service or operation unknown-operation
        // ------------ Temporalio.Exceptions.ApplicationFailureException : Unrecognized service missing-service or operation unknown-operation
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient("missing-service", endpoint).
                    ExecuteNexusOperationAsync("unknown-operation", "some-param")));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.NotFound, exc3.ErrorType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_OperationNotFound_ProperlyFails()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (context, input) => "never reached"))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        // How the exceptions come out:
        // Temporalio.Exceptions.WorkflowFailedException : Workflow failed
        // ---- Temporalio.Exceptions.NexusOperationFailureException : nexus operation completed unsuccessfully
        // -------- NexusRpc.Handlers.HandlerException : handler error (NOT_FOUND): Unrecognized service StringService or operation unknown-operation
        // ------------ Temporalio.Exceptions.ApplicationFailureException : Unrecognized service StringService or operation unknown-operation
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient("StringService", endpoint).
                    ExecuteNexusOperationAsync("unknown-operation", "some-param")));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.NotFound, exc3.ErrorType);
    }

    [Workflow]
    public class NoReturnWorkflow
    {
        [WorkflowRun]
        public async Task RunAsync(string param)
        {
            // Do nothing
        }
    }

    [Workflow]
    public class NoParamWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync() => "done";
    }

    [Workflow]
    public class NoReturnOrParamWorkflow
    {
        [WorkflowRun]
        public async Task RunAsync()
        {
            // Do nothing
        }
    }

    [NexusService]
    public interface IVoidService
    {
        [NexusOperation]
        void NoReturn(string param);

        [NexusOperation]
        string NoParam();

        [NexusOperation]
        void NoReturnOrParam();
    }

    [NexusServiceHandler(typeof(IVoidService))]
    public class VoidService
    {
        [NexusOperationHandler]
        public IOperationHandler<string, NoValue> NoReturn() =>
            WorkflowRunOperationHandler.FromHandleFactory<string>((context, param) =>
                context.StartWorkflowAsync(
                    (NoReturnWorkflow wf) => wf.RunAsync(param),
                    new() { Id = $"wf-{Guid.NewGuid()}" }));

        [NexusOperationHandler]
        public IOperationHandler<NoValue, string> NoParam() =>
            WorkflowRunOperationHandler.FromHandleFactory(context =>
                context.StartWorkflowAsync(
                    (NoParamWorkflow wf) => wf.RunAsync(),
                    new() { Id = $"wf-{Guid.NewGuid()}" }));

        [NexusOperationHandler]
        public IOperationHandler<NoValue, NoValue> NoReturnOrParam() =>
            WorkflowRunOperationHandler.FromHandleFactory(context =>
                context.StartWorkflowAsync(
                    (NoReturnOrParamWorkflow wf) => wf.RunAsync(),
                    new() { Id = $"wf-{Guid.NewGuid()}" }));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_VoidTypes_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new VoidService()).
            AddWorkflow<NoReturnWorkflow>().
            AddWorkflow<NoParamWorkflow>().
            AddWorkflow<NoReturnOrParamWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var handle = await RunInWorkflowAsync(workerOptions, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<IVoidService>(endpoint);
            await client.ExecuteNexusOperationAsync(svc => svc.NoReturn("some-param"));
            var result = await client.ExecuteNexusOperationAsync(svc => svc.NoParam());
            Assert.Equal("done", result);
            await client.ExecuteNexusOperationAsync(svc => svc.NoReturnOrParam());
        });
        // Collect the linked Nexus workflows
        var workflowIds = (await handle.FetchHistoryAsync()).Events.SelectMany(evt =>
            evt.Links.Select(link => link.WorkflowEvent?.WorkflowId).OfType<string>()).ToList();
        Assert.Equal(3, workflowIds.Count);
        // Check each is the proper type
        Assert.Equal(
            "NoReturnWorkflow",
            (await Client.GetWorkflowHandle(workflowIds[0]).DescribeAsync()).WorkflowType);
        Assert.Equal(
            "NoParamWorkflow",
            (await Client.GetWorkflowHandle(workflowIds[1]).DescribeAsync()).WorkflowType);
        Assert.Equal(
            "NoReturnOrParamWorkflow",
            (await Client.GetWorkflowHandle(workflowIds[2]).DescribeAsync()).WorkflowType);
    }

    [NexusService]
    public interface ICancelTypeService
    {
        [NexusOperation]
        void SomeOperation();

        public enum Scenario
        {
            WaitRequestedTargetHang,
            WaitRequestedHandlerFail,
            WaitCompletedTargetTimerAndRethrow,
            Abandon,
            TryCancelHandlerFail,
        }
    }

    [NexusServiceHandler(typeof(ICancelTypeService))]
    public class CancelTypeService(ICancelTypeService.Scenario Scenario)
    {
        [NexusOperationHandler]
        public IOperationHandler<NoValue, NoValue> SomeOperation()
        {
            var handler = WorkflowRunOperationHandler.FromHandleFactory(context =>
                context.StartWorkflowAsync(
                    (CancelTypeWorkflow wf) => wf.RunAsync(Scenario),
                    new() { Id = $"wf-{Guid.NewGuid()}" }));
            if (Scenario == ICancelTypeService.Scenario.WaitRequestedHandlerFail ||
                Scenario == ICancelTypeService.Scenario.TryCancelHandlerFail)
            {
                handler = new FailCancelOperationHandler(handler);
            }
            return handler;
        }

        private class FailCancelOperationHandler(IOperationHandler<NoValue, NoValue> Underlying) :
            IOperationHandler<NoValue, NoValue>
        {
            public Task<OperationStartResult<NoValue>> StartAsync(
                OperationStartContext context, NoValue input) =>
                Underlying.StartAsync(context, input);

            public Task CancelAsync(OperationCancelContext context) =>
                throw new HandlerException(HandlerErrorType.NotImplemented, "Intentional failure");
        }
    }

    [Workflow]
    public class CancelTypeWorkflow
    {
        [WorkflowRun]
        public async Task RunAsync(ICancelTypeService.Scenario scenario)
        {
            // Wait on cancellation then return success
            try
            {
                await Workflow.WaitConditionAsync(() => false);
                throw new InvalidOperationException("Unexpected success");
            }
            catch (OperationCanceledException)
            {
                switch (scenario)
                {
                    case ICancelTypeService.Scenario.WaitRequestedTargetHang:
                        await Workflow.WaitConditionAsync(() => false, cancellationToken: CancellationToken.None);
                        return;
                    case ICancelTypeService.Scenario.WaitCompletedTargetTimerAndRethrow:
                        await Workflow.DelayAsync(100, cancellationToken: CancellationToken.None);
                        throw;
                }
            }
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CancelWaitCompleted_ProperlyCancels()
    {
        var ret = await RunCancelOperationScenarioAsync(ICancelTypeService.Scenario.WaitCompletedTargetTimerAndRethrow);

        // Check caller workflow got Nexus cancel request and cancel completed
        Assert.Single(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestedEventAttributes != null);
        Assert.Single(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestCompletedEventAttributes != null);

        // Confirm target got cancel requested, completed a timer, and is canceled
        Assert.Equal(WorkflowExecutionStatus.Canceled, (await ret.TargetHandle.DescribeAsync()).Status);
        Assert.Single(
            (await ret.TargetHandle.FetchHistoryAsync()).Events,
            e => e.TimerFiredEventAttributes != null);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CancelWaitRequested_ProperlyCancels()
    {
        var ret = await RunCancelOperationScenarioAsync(ICancelTypeService.Scenario.WaitRequestedTargetHang);

        // Check caller workflow got Nexus cancel request and cancel completed
        Assert.Single(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestedEventAttributes != null);
        Assert.Single(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestCompletedEventAttributes != null);

        // Confirm target got cancel requested but is still running
        var targetDesc = await ret.TargetHandle.DescribeAsync();
        Assert.Equal(WorkflowExecutionStatus.Running, targetDesc.Status);
        Assert.True(targetDesc.RawDescription.WorkflowExtendedInfo.CancelRequested);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CancelWaitRequested_ProperlyFails()
    {
        // Confirm workflow fails trying to cancel
        var exc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunCancelOperationScenarioAsync(ICancelTypeService.Scenario.WaitRequestedHandlerFail));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.NotImplemented, exc3.ErrorType);
        // Newer servers wrap a failed cancel handler in a cancellation-request HandlerException.
        // The original handler error, including its message, is retained as the inner exception.
        var handlerError = exc3.InnerException as HandlerException ?? exc3;
        Assert.Equal("Intentional failure", handlerError.Message);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CancelAbandon_ProperlyCancels()
    {
        var ret = await RunCancelOperationScenarioAsync(ICancelTypeService.Scenario.Abandon);

        // Check caller workflow got cancel request but not a Nexus cancel request
        Assert.Single(
            ret.CallerHistory.Events,
            e => e.WorkflowExecutionCancelRequestedEventAttributes != null);
        Assert.DoesNotContain(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestedEventAttributes != null);

        // Confirm target never got cancel requested and is still running
        var targetDesc = await ret.TargetHandle.DescribeAsync();
        Assert.Equal(WorkflowExecutionStatus.Running, targetDesc.Status);
        Assert.False(targetDesc.RawDescription.WorkflowExtendedInfo.CancelRequested);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CancelTryCancel_ProperlyCancels()
    {
        var ret = await RunCancelOperationScenarioAsync(ICancelTypeService.Scenario.TryCancelHandlerFail);

        // Check caller workflow got Nexus cancel request but no cancel completed
        Assert.Single(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestedEventAttributes != null);
        Assert.DoesNotContain(
            ret.CallerHistory.Events,
            e => e.NexusOperationCancelRequestCompletedEventAttributes != null);

        // Confirm target never got cancel requested and is still running
        var targetDesc = await ret.TargetHandle.DescribeAsync();
        Assert.Equal(WorkflowExecutionStatus.Running, targetDesc.Status);
        Assert.False(targetDesc.RawDescription.WorkflowExtendedInfo.CancelRequested);
    }

    private async Task<(WorkflowHistory CallerHistory, WorkflowHandle TargetHandle)> RunCancelOperationScenarioAsync(
        ICancelTypeService.Scenario scenario)
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new CancelTypeService(scenario)).
            AddWorkflow<CancelTypeWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var handle = await RunInWorkflowAsync(
            workerOptions,
            inWorkflowFunc: async () =>
            {
                var client = Workflow.CreateNexusWorkflowClient<ICancelTypeService>(endpoint);
                try
                {
                    await client.ExecuteNexusOperationAsync(
                        svc => svc.SomeOperation(),
                        new()
                        {
                            CancellationType = scenario switch
                            {
                                ICancelTypeService.Scenario.WaitRequestedTargetHang or
                                ICancelTypeService.Scenario.WaitRequestedHandlerFail =>
                                    NexusOperationCancellationType.WaitCancellationRequested,
                                ICancelTypeService.Scenario.WaitCompletedTargetTimerAndRethrow =>
                                    NexusOperationCancellationType.WaitCancellationCompleted,
                                ICancelTypeService.Scenario.Abandon =>
                                    NexusOperationCancellationType.Abandon,
                                ICancelTypeService.Scenario.TryCancelHandlerFail =>
                                    NexusOperationCancellationType.TryCancel,
                                _ => throw new ArgumentException("Unknown scenario"),
                            },
                        });
                    throw new InvalidOperationException("Unexpected success");
                }
                catch (NexusOperationFailureException e) when (TemporalException.IsCanceledException(e))
                {
                    // Do nothing
                }
            },
            beforeGetResultFunc: async handle =>
            {
                // Wait for the Nexus operation to show as started
                await AssertMore.HasEventEventuallyAsync(
                    handle, evt => evt.NexusOperationStartedEventAttributes != null);
                // Now cancel the workflow
                await handle.CancelAsync();
            });

        // Check caller workflow got Nexus start
        var callerHistory = await handle.FetchHistoryAsync();
        var nexusStartEvent = Assert.Single(
            callerHistory.Events,
            e => e.NexusOperationStartedEventAttributes != null);
        return (
            CallerHistory: callerHistory,
            TargetHandle: Client.GetWorkflowHandle(nexusStartEvent.Links.Single().WorkflowEvent.WorkflowId));
    }

    private class FailOnceCodec : IPayloadCodec
    {
        private int decodeCallCount;

        public int DecodeCallCount => decodeCallCount;

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads)
        {
            if (Interlocked.Increment(ref decodeCallCount) == 1)
            {
                throw new InvalidOperationException("Simulated codec failure");
            }
            return Task.FromResult(payloads);
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CodecFailure_IsRetried()
    {
        var codec = new FailOnceCodec();
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with { PayloadCodec = codec };
        var codecClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                Assert.Equal("Hello, some-name", result);
                return null;
            })));

        using var worker = new TemporalWorker(codecClient, workerOptions);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await codecClient.StartWorkflowAsync(
                (CustomFuncWorkflow wf) => wf.RunAsync(),
                new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
            await handle.GetResultAsync();
        });

        // Decode is called once for the Nexus input (fails), once for the retry (succeeds),
        // and once for the Nexus result on the workflow side.
        Assert.True(
            codec.DecodeCallCount >= 2,
            $"Expected at least 2 decode calls (confirming retry), got {codec.DecodeCallCount}");
    }

    private class RejectSystemEnvelopeCodec : IPayloadCodec
    {
        private readonly Converters.Base64PayloadCodec inner = new();

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(
            IReadOnlyCollection<Payload> payloads)
        {
            Assert.All(payloads, payload =>
                Assert.False(SystemNexusPayloads.IsSystemPayload(payload)));
            return inner.EncodeAsync(payloads);
        }

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(
            IReadOnlyCollection<Payload> payloads)
        {
            Assert.All(payloads, payload =>
                Assert.False(SystemNexusPayloads.IsSystemPayload(payload)));
            return inner.DecodeAsync(payloads);
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_SystemPayloadWithCodec_DecodesNestedPayloads()
    {
        const string service = "system-payload-service";
        const string operation = "decode";
        var clientOptions = (TemporalClientOptions)Client.Options.Clone();
        clientOptions.DataConverter = DataConverter.Default with
        {
            PayloadCodec = new RejectSystemEnvelopeCodec(),
        };
        var codecClient = new TemporalClient(Client.Connection, clientOptions);
        var systemPayload = new SystemNexusPayloadConverter(
            DataConverter.Default.PayloadConverter,
            DataConverter.Default.FailureConverter).ToPayload(
                new SignalWithStartWorkflowRequest(
                    workflow: "test-workflow",
                    id: "target-workflow-id",
                    taskQueue: "target-task-queue",
                    signal: "test-signal",
                    idReusePolicy: WorkflowIdReusePolicy.AllowDuplicate,
                    @namespace: "target-namespace")
                {
                    Args = new object?[] { "workflow-input" },
                });

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}");
        workerOptions.NexusServices.Add(new ServiceHandlerInstance(
            new ServiceDefinition(
                service,
                new Dictionary<string, OperationDefinition>
                {
                    [operation] = new(
                        operation,
                        typeof(SignalWithStartWorkflowRequest),
                        typeof(string)),
                }),
            new Dictionary<string, IOperationHandler<object?, object?>>
            {
                [operation] = OperationHandler.Sync<object?, object?>((context, input) =>
                {
                    var request = Assert.IsType<SignalWithStartWorkflowRequest>(input);
                    return Assert.Single(request.Args!)?.ToString();
                }),
            }));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(
            workerOptions,
            () => Workflow.CreateNexusWorkflowClient(service, endpoint).
                ExecuteNexusOperationAsync<string>(operation, new RawValue(systemPayload.Clone())),
            checkResultFunc: async handle =>
                Assert.Equal("workflow-input", await handle.GetResultAsync()),
            client: codecClient);
    }

    [NexusService]
    public interface INoArgService
    {
        [NexusOperation]
        string DoSomething();
    }

    [NexusServiceHandler(typeof(INoArgService))]
    public class NoArgService
    {
        [NexusOperationHandler]
        public IOperationHandler<NoValue, string> DoSomething() =>
            OperationHandler.Sync<NoValue, string>((ctx, _) => "hello");
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_NoValueInputWithCodec_Succeeds()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadCodec = new Converters.Base64PayloadCodec(),
        };
        var codecClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new NoArgService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<INoArgService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething());
                Assert.Equal("hello", result);
                return null;
            })));

        using var worker = new TemporalWorker(codecClient, workerOptions);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await codecClient.StartWorkflowAsync(
                (CustomFuncWorkflow wf) => wf.RunAsync(),
                new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
            await handle.GetResultAsync();
        });
    }

    private class AlwaysFailPayloadConverter : IPayloadConverter
    {
        private readonly IPayloadConverter inner = DataConverter.Default.PayloadConverter;

        public Payload ToPayload(object? value) => inner.ToPayload(value);

        public object? ToValue(Payload payload, Type type) =>
            throw new InvalidOperationException("Simulated converter failure");
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ConverterFailure_IsNotRetried()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadConverter = new AlwaysFailPayloadConverter(),
        };
        var converterClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                return null;
            })));

        // Use converterClient for the worker (Nexus handler uses failing converter)
        // but regular Client for starting the workflow (args serialize correctly)
        using var worker = new TemporalWorker(converterClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await Client.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.BadRequest, exc3.ErrorType);
        Assert.Equal(
            HandlerErrorRetryBehavior.NonRetryable, exc3.ErrorRetryBehavior);
        Assert.Contains(
            "Payload converter failed to decode Nexus operation input",
            exc3.Message);
    }

    private class HandlerExceptionCodec : IPayloadCodec
    {
        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads)
        {
            // Only fail for the Nexus input so unrelated decodes (e.g. workflow failure
            // details on the caller side) are unaffected
            if (payloads.Any(p => p.Data.ToStringUtf8().Contains("codec-handler-error")))
            {
                throw new HandlerException(
                    HandlerErrorType.NotFound, "Intentional codec handler exception");
            }
            return Task.FromResult(payloads);
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CodecHandlerException_IsPassedThrough()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadCodec = new HandlerExceptionCodec(),
        };
        var codecClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("codec-handler-error"),
                        // Bound the operation so a regression (i.e. wrapping in a retryable
                        // INTERNAL handler exception) fails the test instead of hanging
                        new() { ScheduleToCloseTimeout = TimeSpan.FromSeconds(20) });
                return null;
            })));

        using var worker = new TemporalWorker(codecClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await codecClient.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        // The user's handler exception is passed through instead of being wrapped in an
        // INTERNAL handler exception
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.NotFound, exc3.ErrorType);
        Assert.Contains("Intentional codec handler exception", exc3.Message);
        Assert.DoesNotContain("Payload codec failed to decode", exc3.Message);
    }

    private class HandlerExceptionPayloadConverter : IPayloadConverter
    {
        private readonly IPayloadConverter inner = DataConverter.Default.PayloadConverter;

        public Payload ToPayload(object? value) => inner.ToPayload(value);

        public object? ToValue(Payload payload, Type type)
        {
            var value = inner.ToValue(payload, type);
            // Only fail for the Nexus input so unrelated conversions are unaffected
            if (value as string == "converter-handler-error")
            {
                throw new HandlerException(
                    HandlerErrorType.NotFound, "Intentional converter handler exception");
            }
            return value;
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ConverterHandlerException_IsPassedThrough()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadConverter = new HandlerExceptionPayloadConverter(),
        };
        var converterClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("converter-handler-error"));
                return null;
            })));

        using var worker = new TemporalWorker(converterClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await converterClient.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        // The user's handler exception is passed through instead of being wrapped in a
        // BAD_REQUEST handler exception
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.NotFound, exc3.ErrorType);
        Assert.Contains("Intentional converter handler exception", exc3.Message);
        Assert.DoesNotContain("Payload converter failed to decode", exc3.Message);
    }

    private class ApplicationFailurePayloadConverter : IPayloadConverter
    {
        private readonly IPayloadConverter inner = DataConverter.Default.PayloadConverter;

        public Payload ToPayload(object? value) => inner.ToPayload(value);

        public object? ToValue(Payload payload, Type type)
        {
            var value = inner.ToValue(payload, type);
            // Only fail for the Nexus input so unrelated conversions are unaffected
            switch (value as string)
            {
                case "payload-validation-error":
                    throw PayloadValidationError.CreateException(new { Reason = "invalid input" });
                case "other-application-error":
                    throw new ApplicationFailureException(
                        "Intentional application failure",
                        errorType: "SomeOtherError",
                        nonRetryable: true);
            }
            return value;
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ConverterPayloadValidationFailure_IsBadRequest()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadConverter = new ApplicationFailurePayloadConverter(),
        };
        var converterClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("payload-validation-error"));
                return null;
            })));

        using var worker = new TemporalWorker(converterClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await converterClient.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        // A non-retryable payload validation failure means the input itself is invalid, so it
        // becomes a non-retryable BAD_REQUEST instead of an INTERNAL handler error
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.BadRequest, exc3.ErrorType);
        Assert.Equal(HandlerErrorRetryBehavior.NonRetryable, exc3.ErrorRetryBehavior);
        // A validation failure gets its own message, distinct from the generic decode failure
        Assert.Contains(
            "Invalid operation input", exc3.Message);
        Assert.DoesNotContain("Payload converter failed to decode", exc3.Message);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Payload validation failed", exc4.Message);
        Assert.Equal("PayloadValidationError", exc4.ErrorType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_ConverterApplicationFailure_IsInternal()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadConverter = new ApplicationFailurePayloadConverter(),
        };
        var converterClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("other-application-error"));
                return null;
            })));

        using var worker = new TemporalWorker(converterClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await converterClient.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        // The BAD_REQUEST translation only applies to the reserved payload validation error type,
        // any other application failure keeps its INTERNAL treatment
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.Internal, exc3.ErrorType);
        Assert.DoesNotContain("Payload converter failed to decode", exc3.Message);
        Assert.DoesNotContain("Invalid operation input", exc3.Message);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Intentional application failure", exc4.Message);
        Assert.Equal("SomeOtherError", exc4.ErrorType);
    }

    private class ApplicationFailureCodec : IPayloadCodec
    {
        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads)
        {
            // Only fail for the Nexus input so unrelated decodes (e.g. workflow failure
            // details on the caller side) are unaffected
            if (payloads.Any(p => p.Data.ToStringUtf8().Contains("codec-payload-validation-error")))
            {
                throw PayloadValidationError.CreateException(new { Reason = "invalid input" });
            }
            if (payloads.Any(p => p.Data.ToStringUtf8().Contains("codec-other-application-error")))
            {
                throw new ApplicationFailureException(
                    "Intentional application failure",
                    errorType: "SomeOtherError",
                    nonRetryable: true);
            }
            return Task.FromResult(payloads);
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CodecPayloadValidationFailure_IsBadRequest()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadCodec = new ApplicationFailureCodec(),
        };
        var codecClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("codec-payload-validation-error"),
                        // Bound the operation so a regression (i.e. keeping the retryable
                        // INTERNAL handler exception) fails the test instead of hanging
                        new() { ScheduleToCloseTimeout = TimeSpan.FromSeconds(20) });
                return null;
            })));

        using var worker = new TemporalWorker(codecClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await codecClient.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        // A non-retryable payload validation failure means the input itself is invalid, so it
        // becomes a non-retryable BAD_REQUEST instead of the retryable INTERNAL a codec failure
        // would otherwise get
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.BadRequest, exc3.ErrorType);
        Assert.Equal(HandlerErrorRetryBehavior.NonRetryable, exc3.ErrorRetryBehavior);
        // A validation failure gets its own message, distinct from the generic decode failure
        Assert.Contains("Invalid operation input", exc3.Message);
        Assert.DoesNotContain("Payload codec failed to decode", exc3.Message);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Payload validation failed", exc4.Message);
        Assert.Equal("PayloadValidationError", exc4.ErrorType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_CodecApplicationFailure_IsInternal()
    {
        var newOptions = (TemporalClientOptions)Client.Options.Clone();
        newOptions.DataConverter = DataConverter.Default with
        {
            PayloadCodec = new ApplicationFailureCodec(),
        };
        var codecClient = new TemporalClient(Client.Connection, newOptions);

        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>((ctx, name) => $"Hello, {name}")));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        workerOptions.Interceptors = new IWorkerInterceptor[] { new XunitExceptionInterceptor() };
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () =>
            {
                await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(
                        svc => svc.DoSomething("codec-other-application-error"),
                        new() { ScheduleToCloseTimeout = TimeSpan.FromSeconds(20) });
                return null;
            })));

        using var worker = new TemporalWorker(codecClient, workerOptions);
        var exc1 = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => worker.ExecuteAsync(async () =>
            {
                var handle = await codecClient.StartWorkflowAsync(
                    (CustomFuncWorkflow wf) => wf.RunAsync(),
                    new($"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
                await handle.GetResultAsync();
            }));
        var exc2 = Assert.IsType<NexusOperationFailureException>(exc1.InnerException);
        // The BAD_REQUEST translation only applies to the reserved payload validation error type,
        // any other application failure keeps its INTERNAL treatment
        var exc3 = Assert.IsType<HandlerException>(exc2.InnerException);
        Assert.Equal(HandlerErrorType.Internal, exc3.ErrorType);
        Assert.DoesNotContain("Payload codec failed to decode", exc3.Message);
        Assert.DoesNotContain("Invalid operation input", exc3.Message);
        var exc4 = Assert.IsType<ApplicationFailureException>(exc3.InnerException);
        Assert.Equal("Intentional application failure", exc4.Message);
        Assert.Equal("SomeOtherError", exc4.ErrorType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_StartWorkflow_Succeeds()
    {
        // Build the worker options w/ the nexus service using the new generic handler
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                    await client.StartWorkflowAsync(
                        (SimpleWorkflow wf) => wf.RunAsync(input),
                        new() { Id = $"wf-{Guid.NewGuid()}" }))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        // Run the Nexus client code in workflow
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("Hello from workflow, some-name", result);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_Cancel_Succeeds()
    {
        // Build the worker options w/ the nexus service using the new generic handler
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                    await client.StartWorkflowAsync(
                        (WaitForeverWorkflow wf) => wf.RunAsync(input),
                        new() { Id = $"wf-{Guid.NewGuid()}" }))).
            AddWorkflow<WaitForeverWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        // Cancel the whole workflow and confirm it has expected exceptions
        var wfExc = await Assert.ThrowsAsync<WorkflowFailedException>(() => RunInWorkflowAsync(
            workerOptions,
            async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                Assert.Equal("Hello from workflow, some-name", result);
            },
            beforeGetResultFunc: async handle =>
            {
                // Wait for Nexus operation to get started
                await AssertMore.HasEventEventuallyAsync(
                    handle, evt => evt.NexusOperationStartedEventAttributes != null);
                // Now cancel entire workflow
                await handle.CancelAsync();
            }));
        Assert.IsType<CanceledFailureException>(wfExc.InnerException);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_SyncResult_Succeeds()
    {
        // Build the worker options w/ a handler that returns a sync result
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                (client, input) =>
                    Task.FromResult(TemporalOperationResult<string>.SyncResult($"Hello, {input}"))));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("world"));
            Assert.Equal("Hello, world", result);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_LinksAndContext_Populated()
    {
        NexusOperationInfo? capturedInfo = null;
        ITemporalNexusClient? capturedClient = null;
        var interceptor = new EventCaptureWorkerInterceptor();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                {
                    capturedInfo = NexusOperationExecutionContext.Current.Info;
                    capturedClient = client;
                    return await client.StartWorkflowAsync(
                        (SimpleWorkflow wf) => wf.RunAsync(input),
                        new() { Id = $"wf-{Guid.NewGuid()}" });
                })).
            AddWorkflow<SimpleWorkflow>();
        workerOptions.Interceptors = new IWorkerInterceptor[] { interceptor };
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var handle = await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("Hello from workflow, some-name", result);
        });

        Assert.NotNull(capturedInfo);
        Assert.Equal(Env.Client.Options.Namespace, capturedInfo.Namespace);
        Assert.Equal(workerOptions.TaskQueue, capturedInfo.TaskQueue);
        Assert.Equal(endpoint, capturedInfo.Endpoint);
        Assert.Equal("StringService", capturedInfo.Service);
        Assert.Equal("DoSomething", capturedInfo.Operation);
        Assert.False(string.IsNullOrEmpty(capturedInfo.RequestId));
        var interceptedContext = Assert.IsType<OperationStartContext>(interceptor.StartContext);
        Assert.Equal(interceptedContext.RequestId, capturedInfo.RequestId);
        Assert.False(string.IsNullOrEmpty(interceptedContext.CallbackUrl));
        // Inbound link points to the caller workflow's scheduled event
        var wfEvent = Assert.Single(interceptedContext.InboundLinks).ToWorkflowEvent();
        Assert.Equal(handle.Id, wfEvent.WorkflowId);
        Assert.Equal(Api.Enums.V1.EventType.NexusOperationScheduled, wfEvent.EventRef.EventType);

        // Nexus client exposes the temporal client
        Assert.NotNull(capturedClient);
        Assert.Equal(Env.Client.Options.Namespace, capturedClient.TemporalClient.Options.Namespace);

        // Outbound link on the start event points to the workflow that the handler started
        var startEvent = Assert.Single(
            (await handle.FetchHistoryAsync()).Events,
            evt => evt.NexusOperationStartedEventAttributes != null);
        var link = Assert.Single(startEvent.Links);
        Assert.Equal(1, link.WorkflowEvent.EventRef.EventId);
        Assert.Equal(
            Api.Enums.V1.EventType.WorkflowExecutionStarted,
            link.WorkflowEvent.EventRef.EventType);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_InvocationTokenIsCanceledOnTimeout()
    {
        var observedCancellation = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(async (client, input) =>
            {
                var token = NexusOperationExecutionContext.Current.CancellationToken;
                try
                {
                    return TemporalOperationResult<string>.SyncResult(await pending.Task.WaitAsync(token));
                }
                catch (OperationCanceledException e) when (e.CancellationToken == token)
                {
                    observedCancellation.TrySetResult(token);
                    throw;
                }
            }));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(
            workerOptions,
            () => Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).ExecuteNexusOperationAsync(
                svc => svc.DoSomething("wait"),
                new() { ScheduleToCloseTimeout = TimeSpan.FromSeconds(4) }),
            checkResultFunc: async handle =>
            {
                var failure = await Assert.ThrowsAsync<WorkflowFailedException>(() => handle.GetResultAsync());
                Assert.IsType<TimeoutFailureException>(
                    Assert.IsType<NexusOperationFailureException>(failure.InnerException).InnerException);
                // Worker shutdown also cancels the token, so observe it before the worker stops.
                Assert.True((await observedCancellation.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsCancellationRequested);
            });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_CancelOperation_CancelsUnderlying()
    {
        // The default CancelWorkflowRunAsync should cancel the underlying workflow when the
        // operation is canceled (as opposed to canceling the caller workflow itself).
        var workflowId = $"wf-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                    await client.StartWorkflowAsync(
                        (WaitForeverWorkflow wf) => wf.RunAsync(input),
                        new() { Id = workflowId }))).
            AddWorkflow<WaitForeverWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var wfExc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, async () =>
            {
                using var cancelSource = new CancellationTokenSource();
                var handle = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    StartNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new() { CancellationToken = cancelSource.Token });
#pragma warning disable CA1849, VSTHRD103 // https://github.com/temporalio/sdk-dotnet/issues/327
                cancelSource.Cancel();
#pragma warning restore CA1849, VSTHRD103
                await handle.GetResultAsync();
            }));
        var nexusExc = Assert.IsType<NexusOperationFailureException>(wfExc.InnerException);
        Assert.IsType<CanceledFailureException>(nexusExc.InnerException);

        // Underlying workflow was canceled too
        Assert.IsType<CanceledFailureException>(
            (await Assert.ThrowsAsync<WorkflowFailedException>(() =>
                Client.GetWorkflowHandle(workflowId).GetResultAsync())).InnerException);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_CancelOverride_Invoked()
    {
        // Subclass with a CancelWorkflowRunAsync override; verify the override is used and
        // receives the right workflow ID.
        var workflowId = $"wf-{Guid.NewGuid()}";
        CancelOverrideHandler? capturedHandler = null;
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
            {
                capturedHandler ??= new CancelOverrideHandler(
                    async (client, input) =>
                        await client.StartWorkflowAsync(
                            (WaitForeverWorkflow wf) => wf.RunAsync(input),
                            new() { Id = workflowId }));
                return capturedHandler;
            })).
            AddWorkflow<WaitForeverWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, async () =>
            {
                using var cancelSource = new CancellationTokenSource();
                var handle = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    StartNexusOperationAsync(
                        svc => svc.DoSomething("some-name"),
                        new() { CancellationToken = cancelSource.Token });
#pragma warning disable CA1849, VSTHRD103
                cancelSource.Cancel();
#pragma warning restore CA1849, VSTHRD103
                await handle.GetResultAsync();
            }));

        Assert.NotNull(capturedHandler);
        Assert.True(capturedHandler.CancelCallCount > 0);
        Assert.Equal(workflowId, capturedHandler.CapturedWorkflowId);
        var info = Assert.IsType<NexusOperationInfo>(capturedHandler.CapturedInfo);
        Assert.Equal("StringService", info.Service);
        Assert.Equal("DoSomething", info.Operation);
        Assert.Null(info.RequestId);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_StartWorkflowByName_Succeeds()
    {
        // Use the by-name overload of TemporalNexusClient.StartWorkflowAsync
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                    await client.StartWorkflowAsync<string>(
                        "SimpleWorkflow",
                        new object?[] { input },
                        new() { Id = $"wf-{Guid.NewGuid()}" }))).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("by-name"));
            Assert.Equal("Hello from workflow, by-name", result);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_ConflictPolicy_UseExisting()
    {
        // Two operations with the same workflow ID + UseExisting policy attach to the same
        // workflow; both observe the first input. Exercises the OnConflictOptions plumbing in
        // NexusWorkflowStartHelper.
        var workflowId = $"wf-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                    await client.StartWorkflowAsync(
                        (WaitForSignalWorkflow wf) => wf.RunAsync(input),
                        new()
                        {
                            Id = workflowId,
                            IdConflictPolicy = WorkflowIdConflictPolicy.UseExisting,
                        }))).
            AddWorkflow<WaitForSignalWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var results = new List<string>();
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<IStringService>(endpoint);
            var handle1 = await client.StartNexusOperationAsync(svc => svc.DoSomething("name1"));
            var handle2 = await client.StartNexusOperationAsync(svc => svc.DoSomething("name2"));
            await Workflow.GetExternalWorkflowHandle<WaitForSignalWorkflow>(workflowId).
                SignalAsync(wf => wf.SignalAsync());
            results.Add(await handle1.GetResultAsync());
            results.Add(await handle2.GetResultAsync());
        });
        Assert.Equal(new List<string> { "Hello, name1!", "Hello, name1!" }, results);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_NoInputOverload_Succeeds()
    {
        // Exercise the no-input [TemporalOperation] path (2-arg method signature)
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationNoInputStringService(
                client =>
                    Task.FromResult(TemporalOperationResult<string>.SyncResult("hello-no-input"))));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<INoInputService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoIt());
            Assert.Equal("hello-no-input", result);
        });
    }

    public static class ActivityStubs
    {
        private static volatile TaskCompletionSource? waitForCancelReached;

        public static TaskCompletionSource? WaitForCancelReached
        {
            get => waitForCancelReached;
            set => waitForCancelReached = value;
        }

        [Activity]
        public static Task<string> EchoAsync(string input) =>
            Task.FromResult($"echo-activity:{input}");

        public static ConcurrentDictionary<string, int> EchoRunCounts { get; } = new();

        [Activity]
        public static Task<string> CountingEchoAsync(string input)
        {
            EchoRunCounts.AddOrUpdate(input, 1, (_, count) => count + 1);
            return Task.FromResult($"echo-activity:{input}");
        }

        [Activity]
        public static async Task WaitForCancelAsync()
        {
            var ctx = ActivityExecutionContext.Current;
            waitForCancelReached?.TrySetResult();
            while (!ctx.CancellationToken.IsCancellationRequested)
            {
                ctx.Heartbeat();
                await Task.Delay(100, ctx.CancellationToken);
            }
            ctx.CancellationToken.ThrowIfCancellationRequested();
        }
    }

    [Fact]
    public async Task StartActivityAsync_RawActivityStartFromSyncHandler_TwoActivitiesBothSucceed()
    {
        await RunRawActivityStartTwoActivitiesAsync();
    }

    [Fact]
    public async Task StartActivityAsync_RawActivityStartFromSyncHandler_ActivitiesCarryInboundLink()
    {
        var (activityIds, callerWorkflowId) = await RunRawActivityStartTwoActivitiesAsync();
        foreach (var activityId in activityIds)
        {
            var desc = await Client.GetActivityHandle(activityId).DescribeAsync();
            var link = Assert.Single(desc.RawInfo.Links);
            Assert.Equal(callerWorkflowId, link.WorkflowEvent.WorkflowId);
            Assert.Equal(
                Api.Enums.V1.EventType.NexusOperationScheduled,
                link.WorkflowEvent.EventRef.EventType);
        }
    }

    [Fact]
    public async Task StartActivityAsync_RawActivityStartFromSyncHandler_PreservesCallerSuppliedLinks()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, input) =>
                {
                    var client = NexusOperationExecutionContext.Current.TemporalClient;
                    var callerLink = new Link
                    {
                        WorkflowEvent = new()
                        {
                            Namespace = "caller-supplied-namespace",
                            WorkflowId = "caller-supplied-workflow-id",
                            RunId = Guid.NewGuid().ToString(),
                            EventRef = new()
                            {
                                EventId = 1,
                                EventType = Api.Enums.V1.EventType.WorkflowExecutionStarted,
                            },
                        },
                    };
                    var handle = await client.StartActivityAsync<string>(
                        () => ActivityStubs.EchoAsync(input),
                        new()
                        {
                            Id = $"act-{Guid.NewGuid()}",
                            TaskQueue = NexusOperationExecutionContext.Current.Info.TaskQueue,
                            ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                            Links = new[] { callerLink },
                        });
                    return handle.Id;
                }))).
            AddActivity(ActivityStubs.EchoAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        string? activityId = null;
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            activityId = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("hello"));
        });

        var desc = await Client.GetActivityHandle(activityId!).DescribeAsync();
        Assert.Equal(2, desc.RawInfo.Links.Count);
        Assert.Contains(
            desc.RawInfo.Links,
            l => l.WorkflowEvent.WorkflowId == "caller-supplied-workflow-id");
        Assert.Contains(
            desc.RawInfo.Links,
            l => l.WorkflowEvent.EventRef.EventType == Api.Enums.V1.EventType.NexusOperationScheduled);
    }

    [Fact]
    public async Task StartActivityAsync_RawActivityStartUseExistingWithoutInboundLinks_Succeeds()
    {
        var activityId = $"act-{Guid.NewGuid()}";
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, input) =>
                {
                    var client = NexusOperationExecutionContext.Current.TemporalClient;
                    await client.StartActivityAsync(
                        "WaitForCancel",
                        Array.Empty<object?>(),
                        new()
                        {
                            Id = input,
                            TaskQueue = NexusOperationExecutionContext.Current.Info.TaskQueue,
                            ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                            IdConflictPolicy = ActivityIdConflictPolicy.UseExisting,
                        });
                    return "attached";
                }))).
            AddActivity(ActivityStubs.WaitForCancelAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        using var worker = new TemporalWorker(Client, workerOptions);
        await worker.ExecuteAsync(async () =>
        {
            var existingHandle = await Client.StartActivityAsync(
                "WaitForCancel",
                Array.Empty<object?>(),
                new()
                {
                    Id = activityId,
                    TaskQueue = workerOptions.TaskQueue!,
                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                    HeartbeatTimeout = TimeSpan.FromSeconds(10),
                });

            var result = await Client.CreateNexusClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync<string>(
                    svc => svc.DoSomething(activityId),
                    new($"op-{Guid.NewGuid()}") { ScheduleToCloseTimeout = TimeSpan.FromMinutes(5) });
            Assert.Equal("attached", result);

            await existingHandle.CancelAsync();
        });
    }

    [Fact]
    public async Task StartActivityAsync_RawActivityStartUseExistingWithCallerSuppliedLinksOnly_AttachesCallerLinks()
    {
        var activityId = $"act-{Guid.NewGuid()}";
        var callerLink = new Link
        {
            WorkflowEvent = new()
            {
                Namespace = "caller-supplied-namespace",
                WorkflowId = "caller-supplied-workflow-id",
                RunId = Guid.NewGuid().ToString(),
                EventRef = new()
                {
                    EventId = 1,
                    EventType = Api.Enums.V1.EventType.WorkflowExecutionStarted,
                },
            },
        };
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, input) =>
                {
                    var client = NexusOperationExecutionContext.Current.TemporalClient;
                    await client.StartActivityAsync(
                        "WaitForCancel",
                        Array.Empty<object?>(),
                        new()
                        {
                            Id = input,
                            TaskQueue = NexusOperationExecutionContext.Current.Info.TaskQueue,
                            ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                            IdConflictPolicy = ActivityIdConflictPolicy.UseExisting,
                            Links = new[] { callerLink },
                        });
                    return "attached";
                }))).
            AddActivity(ActivityStubs.WaitForCancelAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        using var worker = new TemporalWorker(Client, workerOptions);
        await worker.ExecuteAsync(async () =>
        {
            var existingHandle = await Client.StartActivityAsync(
                "WaitForCancel",
                Array.Empty<object?>(),
                new()
                {
                    Id = activityId,
                    TaskQueue = workerOptions.TaskQueue!,
                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                    HeartbeatTimeout = TimeSpan.FromSeconds(10),
                });

            var result = await Client.CreateNexusClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync<string>(
                    svc => svc.DoSomething(activityId),
                    new($"op-{Guid.NewGuid()}") { ScheduleToCloseTimeout = TimeSpan.FromMinutes(5) });
            Assert.Equal("attached", result);

            var desc = await existingHandle.DescribeAsync();
            Assert.Contains(
                desc.RawInfo.Links,
                l => l.WorkflowEvent?.WorkflowId == "caller-supplied-workflow-id");

            await existingHandle.CancelAsync();
        });
    }

    [Fact]
    public async Task StartActivityAsync_RawActivityStartFromSyncHandler_DedupsAcrossRedelivery()
    {
        var activityKey = $"redelivery-{Guid.NewGuid()}";
        var invocationCount = 0;
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, input) =>
                {
                    var attempt = Interlocked.Increment(ref invocationCount);
                    var client = NexusOperationExecutionContext.Current.TemporalClient;
                    var handle = await client.StartActivityAsync<string>(
                        () => ActivityStubs.CountingEchoAsync(input),
                        new()
                        {
                            Id = $"act-{input}",
                            TaskQueue = NexusOperationExecutionContext.Current.Info.TaskQueue,
                            ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                        });
                    var result = await handle.GetResultAsync();
                    if (attempt == 1)
                    {
                        // Forces a real server-driven redelivery of this StartOperation task.
                        throw new InvalidOperationException("Simulated failure to force redelivery");
                    }
                    return result;
                }))).
            AddActivity(ActivityStubs.CountingEchoAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        using var worker = new TemporalWorker(Client, workerOptions);
        await worker.ExecuteAsync(async () =>
        {
            var result = await Client.CreateNexusClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync<string>(
                    svc => svc.DoSomething(activityKey),
                    new($"op-{Guid.NewGuid()}")
                    {
                        ScheduleToCloseTimeout = TimeSpan.FromMinutes(3),
                        Rpc = new() { Timeout = TimeSpan.FromMinutes(3) },
                    });
            Assert.Equal($"echo-activity:{activityKey}", result);
        });

        Assert.Equal(1, ActivityStubs.EchoRunCounts.GetValueOrDefault(activityKey));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_StartActivity_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                TemporalOperationHandler.FromHandleFactory<string, string>(
                    async (client, input) =>
                        await client.StartActivityAsync<string>(
                            () => ActivityStubs.EchoAsync(input),
                            new()
                            {
                                Id = $"echo-{input}",
                                ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                            })))).
            AddActivity(ActivityStubs.EchoAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var handle = await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("echo-activity:some-name", result);
        });

        // TODO(quinn): re-enable once dev-server supports activity links
        // // Outbound link on the start event points to the activity
        // var startEvent = Assert.Single(
        //     (await handle.FetchHistoryAsync()).Events,
        //     evt => evt.NexusOperationStartedEventAttributes != null);
        // var link = Assert.Single(startEvent.Links);
        // Assert.NotNull(link.Activity);
        // Assert.False(string.IsNullOrEmpty(link.Activity.ActivityId));
        // Assert.False(string.IsNullOrEmpty(link.Activity.RunId));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_StartActivityByName_Succeeds()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                TemporalOperationHandler.FromHandleFactory<string, string>(
                    async (client, input) =>
                        await client.StartActivityAsync<string>(
                            "Echo",
                            new object?[] { input },
                            new()
                            {
                                Id = $"echo-byname-{input}",
                                ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                            })))).
            AddActivity(ActivityStubs.EchoAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("by-name"));
            Assert.Equal("echo-activity:by-name", result);
        });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_CancelActivity_CancelsUnderlying()
    {
        ActivityStubs.WaitForCancelReached = new TaskCompletionSource();
        try
        {
            var activityId = $"act-{Guid.NewGuid()}";
            var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddNexusService(new HandlerFactoryStringService(() =>
                    TemporalOperationHandler.FromHandleFactory<string, string>(
                        async (client, input) =>
                            await client.StartActivityAsync<string>(
                                "WaitForCancel",
                                Array.Empty<object?>(),
                                new()
                                {
                                    Id = activityId,
                                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                                    HeartbeatTimeout = TimeSpan.FromSeconds(10),
                                })))).
                AddActivity(ActivityStubs.WaitForCancelAsync);
            var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

            var wfExc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
                RunInWorkflowAsync(workerOptions, async () =>
                {
                    using var cancelSource = new CancellationTokenSource();
                    var handle = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        StartNexusOperationAsync(
                            svc => svc.DoSomething("some-name"),
                            new() { CancellationToken = cancelSource.Token });
#pragma warning disable CA1849, VSTHRD103 // https://github.com/temporalio/sdk-dotnet/issues/327
                    cancelSource.Cancel();
#pragma warning restore CA1849, VSTHRD103
                    await handle.GetResultAsync();
                }));
            var nexusExc = Assert.IsType<NexusOperationFailureException>(wfExc.InnerException);
            Assert.IsType<CanceledFailureException>(nexusExc.InnerException);

            // Underlying activity was canceled by the default CancelActivityExecutionAsync
            await AssertMore.EventuallyAsync(async () =>
            {
                var desc = await Client.GetActivityHandle(activityId).DescribeAsync();
                Assert.Equal(Api.Enums.V1.ActivityExecutionStatus.Canceled, desc.Status);
            });
        }
        finally
        {
            ActivityStubs.WaitForCancelReached = null;
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandler_CancelActivityOverride_Invoked()
    {
        ActivityStubs.WaitForCancelReached = new TaskCompletionSource();
        try
        {
            var activityId = $"act-{Guid.NewGuid()}";
            CancelActivityOverrideHandler? capturedHandler = null;
            var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
                AddNexusService(new HandlerFactoryStringService(() =>
                {
                    capturedHandler ??= new CancelActivityOverrideHandler(
                        async (client, input) =>
                            await client.StartActivityAsync<string>(
                                "WaitForCancel",
                                Array.Empty<object?>(),
                                new()
                                {
                                    Id = activityId,
                                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(2),
                                    HeartbeatTimeout = TimeSpan.FromSeconds(10),
                                }));
                    return capturedHandler;
                })).
                AddActivity(ActivityStubs.WaitForCancelAsync);
            var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

            await Assert.ThrowsAsync<WorkflowFailedException>(() =>
                RunInWorkflowAsync(workerOptions, async () =>
                {
                    using var cancelSource = new CancellationTokenSource();
                    var handle = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                        StartNexusOperationAsync(
                            svc => svc.DoSomething("some-name"),
                            new() { CancellationToken = cancelSource.Token });
#pragma warning disable CA1849, VSTHRD103
                    cancelSource.Cancel();
#pragma warning restore CA1849, VSTHRD103
                    await handle.GetResultAsync();
                }));

            Assert.NotNull(capturedHandler);
            Assert.True(capturedHandler!.CancelCallCount > 0);
            Assert.Equal(activityId, capturedHandler.CapturedActivityId);
        }
        finally
        {
            ActivityStubs.WaitForCancelReached = null;
        }
    }

    private class CancelActivityOverrideHandler : TemporalOperationHandler<string, string>
    {
        public CancelActivityOverrideHandler(
            Func<ITemporalNexusClient, string,
                Task<TemporalOperationResult<string>>> startFunc)
            : base(startFunc)
        {
        }

        public int CancelCallCount { get; private set; }

        public string? CapturedActivityId { get; private set; }

        protected override Task CancelActivityExecutionAsync(CancelActivityExecutionInput input)
        {
            CancelCallCount++;
            CapturedActivityId = input.ActivityId;
            return base.CancelActivityExecutionAsync(input);
        }
    }

    [NexusService]
    public interface INoInputService
    {
        [NexusOperation]
        string DoIt();
    }

    public record DirectGreeting(string Message);

    [NexusService]
    public interface IDirectResultService
    {
        [NexusOperation]
        List<DirectGreeting>? Greet(string input);
    }

    [NexusServiceHandler(typeof(IDirectResultService))]
    public class DirectResultService
    {
        [TemporalOperation]
        public async Task<List<DirectGreeting>?> GreetAsync(ITemporalNexusClient client, string input)
        {
            await Task.Yield();
            return input.Length == 0 ? null : new() { new($"Hello, {input}") };
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_DirectReturnSerializesPayload()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new DirectResultService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        var handle = await RunInWorkflowAsync(workerOptions, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<IDirectResultService>(endpoint);
            var result = await client.ExecuteNexusOperationAsync(svc => svc.Greet("world"));
            Assert.Equal(new DirectGreeting("Hello, world"), Assert.Single(result!));
            Assert.Null(await client.ExecuteNexusOperationAsync(svc => svc.Greet(string.Empty)));
        });

        var events = (await handle.FetchHistoryAsync()).Events;
        Assert.Equal(2, events.Count(evt => evt.NexusOperationCompletedEventAttributes != null));
        Assert.DoesNotContain(events, evt => evt.NexusOperationStartedEventAttributes != null);
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class DirectSyncResultService
    {
        [TemporalOperation]
        public string DoSomething(ITemporalNexusClient client, string input) =>
            input == "fail" ?
                throw new HandlerException(HandlerErrorType.BadRequest, "direct handler failure") :
                $"Hello, {input}";
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class DirectTaskResultService
    {
        // Keep this method non-async to exercise a failure before any Task is returned.
        [TemporalOperation]
        public Task<string> DoSomething(ITemporalNexusClient client, string input) =>
            input == "fail" ?
                throw new HandlerException(HandlerErrorType.BadRequest, "direct handler failure") :
                Task.FromResult($"Hello, {input}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_DirectReturnAndSynchronousFailure(
        bool returnsTask)
    {
        object serviceHandler = returnsTask ? new DirectTaskResultService() : new DirectSyncResultService();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(serviceHandler);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<IStringService>(endpoint);
            Assert.Equal("Hello, world", await client.ExecuteNexusOperationAsync(svc => svc.DoSomething("world")));
            var failure = await Assert.ThrowsAsync<NexusOperationFailureException>(() =>
                client.ExecuteNexusOperationAsync(svc => svc.DoSomething("fail")));
            var handlerFailure = Assert.IsType<HandlerException>(failure.InnerException);
            Assert.Equal(HandlerErrorType.BadRequest, handlerFailure.ErrorType);
            Assert.Contains("direct handler failure", handlerFailure.Message);
        });
    }

    [NexusServiceHandler(typeof(INoInputService))]
    public class TemporalOperationNoInputStringService
    {
        private readonly Func<ITemporalNexusClient,
            Task<TemporalOperationResult<string>>> startFunc;

        public TemporalOperationNoInputStringService(
            Func<ITemporalNexusClient,
                Task<TemporalOperationResult<string>>> startFunc) =>
            this.startFunc = startFunc;

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoIt(
            ITemporalNexusClient client) =>
            startFunc(client);
    }

    [NexusServiceHandler(typeof(INoInputService))]
    public class HandlerFactoryNoInputService
    {
        private readonly Func<IOperationHandler<NoValue, string>> handlerFactory;

        public HandlerFactoryNoInputService(Func<IOperationHandler<NoValue, string>> handlerFactory) =>
            this.handlerFactory = handlerFactory;

        [NexusOperationHandler]
        public IOperationHandler<NoValue, string> DoIt() => handlerFactory();
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class TemporalOperationAttrService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoSomething(
            ITemporalNexusClient client, string input) =>
            client.StartWorkflowAsync(
                (SimpleWorkflow wf) => wf.RunAsync(input),
                new() { Id = $"wf-{Guid.NewGuid()}" });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_WorkflowStart()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrService()).
            AddWorkflow<SimpleWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("world"));
            Assert.Equal("Hello from workflow, world", result);
        });
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class TemporalOperationAttrSyncService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoSomething(
            ITemporalNexusClient client, string input) =>
            Task.FromResult(TemporalOperationResult<string>.SyncResult($"sync: {input}"));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_SyncResult()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrSyncService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("hi"));
            Assert.Equal("sync: hi", result);
        });
    }

    [NexusServiceHandler(typeof(INoInputService))]
    public class TemporalOperationAttrNoInputService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoIt(
            ITemporalNexusClient client) =>
            Task.FromResult(TemporalOperationResult<string>.SyncResult("no-input-result"));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_NoInput()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrNoInputService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<INoInputService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoIt());
            Assert.Equal("no-input-result", result);
        });
    }

    [NexusServiceHandler(typeof(IVoidService))]
    public class TemporalOperationAttrVoidService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<NoValue>> NoReturn(
            ITemporalNexusClient client, string param) =>
            client.StartWorkflowAsync(
                (NoReturnWorkflow wf) => wf.RunAsync(param),
                new() { Id = $"wf-{Guid.NewGuid()}" });

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> NoParam(
            ITemporalNexusClient client) =>
            client.StartWorkflowAsync(
                (NoParamWorkflow wf) => wf.RunAsync(),
                new() { Id = $"wf-{Guid.NewGuid()}" });

        [TemporalOperation]
        public Task<TemporalOperationResult<NoValue>> NoReturnOrParam(
            ITemporalNexusClient client) =>
            client.StartWorkflowAsync(
                (NoReturnOrParamWorkflow wf) => wf.RunAsync(),
                new() { Id = $"wf-{Guid.NewGuid()}" });
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_VoidTypes()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrVoidService()).
            AddWorkflow<NoReturnWorkflow>().
            AddWorkflow<NoParamWorkflow>().
            AddWorkflow<NoReturnOrParamWorkflow>();
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<IVoidService>(endpoint);
            await client.ExecuteNexusOperationAsync(svc => svc.NoReturn("some-param"));
            Assert.Equal("done", await client.ExecuteNexusOperationAsync(svc => svc.NoParam()));
            await client.ExecuteNexusOperationAsync(svc => svc.NoReturnOrParam());
        });
    }

    [NexusService]
    public interface ITwoOpService
    {
        [NexusOperation]
        string ViaTemporalAttr(string name);

        [NexusOperation]
        string ViaHandlerFactory(string name);
    }

    [NexusServiceHandler(typeof(IVoidService))]
    public class TemporalOperationDirectVoidService
    {
        public ConcurrentQueue<string> Calls { get; } = new();

        [TemporalOperation]
        public void NoReturn(ITemporalNexusClient client, string input) => Calls.Enqueue(input);

        [TemporalOperation]
        public string NoParam(ITemporalNexusClient client) => "no-input";

        [TemporalOperation]
        public async Task NoReturnOrParam(ITemporalNexusClient client)
        {
            await Task.Yield();
            Calls.Enqueue("no-result");
        }
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_DirectVoidAndTask()
    {
        var service = new TemporalOperationDirectVoidService();
        var options = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").AddNexusService(service);
        var endpoint = await CreateNexusEndpointAsync(options.TaskQueue!);
        await RunInWorkflowAsync(options, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<IVoidService>(endpoint);
            await client.ExecuteNexusOperationAsync(svc => svc.NoReturn("input"));
            Assert.Equal("no-input", await client.ExecuteNexusOperationAsync(svc => svc.NoParam()));
            await client.ExecuteNexusOperationAsync(svc => svc.NoReturnOrParam());
        });

        Assert.Equal(new[] { "input", "no-result" }, service.Calls);
    }

    [NexusServiceHandler(typeof(ITwoOpService))]
    public class MixedAttributesService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<string>> ViaTemporalAttr(
            ITemporalNexusClient client, string input) =>
            Task.FromResult(TemporalOperationResult<string>.SyncResult($"temporal: {input}"));

        [NexusOperationHandler]
        public IOperationHandler<string, string> ViaHandlerFactory() =>
            OperationHandler.Sync<string, string>((ctx, name) => $"factory: {name}");
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_MixedWithHandlerFactory()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new MixedAttributesService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var client = Workflow.CreateNexusWorkflowClient<ITwoOpService>(endpoint);
            Assert.Equal(
                "temporal: hi",
                await client.ExecuteNexusOperationAsync(svc => svc.ViaTemporalAttr("hi")));
            Assert.Equal(
                "factory: hi",
                await client.ExecuteNexusOperationAsync(svc => svc.ViaHandlerFactory("hi")));
        });
    }

    [NexusService]
    public interface IGenericInputService
    {
        [NexusOperation]
        int Sum(List<int> values);
    }

    [NexusServiceHandler(typeof(IGenericInputService))]
    public class TemporalOperationAttrGenericInputService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<int>> Sum(
            ITemporalNexusClient client, List<int> values) =>
            Task.FromResult(TemporalOperationResult<int>.SyncResult(values.Sum()));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_CompositeGenericInput()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrGenericInputService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IGenericInputService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.Sum(new List<int> { 1, 2, 3 }));
            Assert.Equal(6, result);
        });
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class TemporalOperationAttrFieldService
    {
        private readonly string prefix;

        public TemporalOperationAttrFieldService(string prefix) => this.prefix = prefix;

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoSomething(
            ITemporalNexusClient client, string input) =>
            Task.FromResult(TemporalOperationResult<string>.SyncResult($"{prefix}: {input}"));
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_BindsToInstance()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrFieldService("hello"));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("world"));
            Assert.Equal("hello: world", result);
        });
    }

    [NexusServiceHandler(typeof(IStringService))]
    public class TemporalOperationAttrThrowingService
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<string>> DoSomething(
            ITemporalNexusClient client, string input) =>
            throw new HandlerException(HandlerErrorType.BadRequest, $"boom: {input}");
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_TemporalOperationAttribute_ExceptionPropagatesUnwrapped()
    {
        // Compiled Expression call should propagate the user exception directly (no
        // TargetInvocationException wrapping the way MethodInfo.Invoke would). We use a
        // non-retryable HandlerException so the failure surfaces immediately rather than
        // triggering Nexus operation retries.
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationAttrThrowingService());
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        var wfExc = await Assert.ThrowsAsync<WorkflowFailedException>(() =>
            RunInWorkflowAsync(workerOptions, () =>
                Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("hi"))));
        var nexusExc = Assert.IsType<NexusOperationFailureException>(wfExc.InnerException);
        var handlerExc = Assert.IsType<HandlerException>(nexusExc.InnerException);
        Assert.Contains("boom: hi", handlerExc.Message);
        Assert.DoesNotContain("TargetInvocationException", handlerExc.Message);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExecuteNexusOperationAsync_GenericHandlerSignal_DedupedAcrossHandlerRetry(
        bool signalWithStart, bool replaceSignalOptions)
    {
        // The handler fails after signaling so the Nexus task is redelivered. Both attempts must
        // signal with the operation's request ID so the server delivers the signal only once.
        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var targetWorkflowId = $"target-{Guid.NewGuid()}";
        if (!signalWithStart)
        {
            await Client.StartWorkflowAsync(
                (WaitForSignalWorkflow wf) => wf.RunAsync("target"),
                new(targetWorkflowId, targetTaskQueue));
        }
        var attempts = 0;
        var requestIds = new ConcurrentQueue<string?>();
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                {
                    requestIds.Enqueue(NexusOperationExecutionContext.Current.Info.RequestId);
                    if (signalWithStart)
                    {
                        var options = new WorkflowOptions(targetWorkflowId, targetTaskQueue);
                        options.SignalWithStart((WaitForSignalWorkflow wf) => wf.SignalAsync());
                        await client.TemporalClient.StartWorkflowAsync(
                            (WaitForSignalWorkflow wf) => wf.RunAsync("target"), options);
                    }
                    else
                    {
                        await client.TemporalClient.GetWorkflowHandle<WaitForSignalWorkflow>(
                            targetWorkflowId).SignalAsync(wf => wf.SignalAsync());
                    }
                    if (++attempts == 1)
                    {
                        throw new HandlerException(
                            HandlerErrorType.Internal, "force handler redelivery after signaling");
                    }
                    return TemporalOperationResult<string>.SyncResult($"signaled-{input}");
                }));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);
        var clientOptions = (TemporalClientOptions)Client.Options.Clone();
        if (replaceSignalOptions)
        {
            clientOptions.Interceptors = new[] { new ReplaceSignalOptionsInterceptor() };
        }

        await RunInWorkflowAsync<object?>(
            workerOptions,
            async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
                Assert.Equal("signaled-some-name", result);
                return null;
            },
            client: new TemporalClient(Client.Connection, clientOptions));

        Assert.Equal(2, attempts);
        Assert.Collection(
            requestIds,
            firstAttempt => Assert.False(string.IsNullOrEmpty(firstAttempt)),
            retry => Assert.Equal(requestIds.First(), retry));
        Assert.Single(
            (await Client.GetWorkflowHandle(targetWorkflowId).FetchHistoryAsync()).Events,
            evt => evt.WorkflowExecutionSignaledEventAttributes != null);
    }

    [Fact]
    public async Task ExecuteNexusOperationAsync_GenericHandlerSecondSignal_Rejected()
    {
        // Every signal in an invocation carries the operation's request ID, so a second one could
        // be deduped against the first and reported as delivered without reaching the workflow.
        var targetTaskQueue = $"tq-target-{Guid.NewGuid()}";
        var targetWorkflowId = $"target-{Guid.NewGuid()}";
        var otherWorkflowId = $"other-{Guid.NewGuid()}";
        foreach (var id in new[] { targetWorkflowId, otherWorkflowId })
        {
            await Client.StartWorkflowAsync(
                (WaitForSignalWorkflow wf) => wf.RunAsync("target"), new(id, targetTaskQueue));
        }
        Exception? missingSignalExc = null;
        Exception? secondSignalExc = null;
        Exception? signalWithStartExc = null;
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new TemporalOperationStringService(
                async (client, input) =>
                {
                    // A failed signal must not use up the invocation's only signal.
                    missingSignalExc = await Record.ExceptionAsync(() =>
                        client.TemporalClient.GetWorkflowHandle<WaitForSignalWorkflow>(
                            $"missing-{Guid.NewGuid()}").SignalAsync(wf => wf.SignalAsync()));
                    await client.TemporalClient.GetWorkflowHandle<WaitForSignalWorkflow>(
                        targetWorkflowId).SignalAsync(wf => wf.SignalAsync());
                    secondSignalExc = await Record.ExceptionAsync(() =>
                        client.TemporalClient.GetWorkflowHandle<WaitForSignalWorkflow>(
                            otherWorkflowId).SignalAsync(wf => wf.SignalAsync()));
                    var options = new WorkflowOptions(otherWorkflowId, targetTaskQueue);
                    options.SignalWithStart((WaitForSignalWorkflow wf) => wf.SignalAsync());
                    signalWithStartExc = await Record.ExceptionAsync(() =>
                        client.TemporalClient.StartWorkflowAsync(
                            (WaitForSignalWorkflow wf) => wf.RunAsync("target"), options));
                    // The operation context's client is not scoped to the invocation, so it can
                    // still signal, even the workflow that already got the scoped signal.
                    await NexusOperationExecutionContext.Current.TemporalClient.
                        GetWorkflowHandle<WaitForSignalWorkflow>(targetWorkflowId).
                        SignalAsync(wf => wf.SignalAsync());
                    return TemporalOperationResult<string>.SyncResult($"signaled-{input}");
                }));
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        await RunInWorkflowAsync(workerOptions, async () =>
        {
            var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                ExecuteNexusOperationAsync(svc => svc.DoSomething("some-name"));
            Assert.Equal("signaled-some-name", result);
        });

        Assert.IsType<RpcException>(missingSignalExc);
        // The context client's signal must not share the operation's request ID, or the server
        // would have silently deduplicated it against the scoped signal.
        Assert.Equal(
            2,
            (await Client.GetWorkflowHandle(targetWorkflowId).FetchHistoryAsync()).Events.
                Count(evt => evt.WorkflowExecutionSignaledEventAttributes != null));
        foreach (var exc in new[] { secondSignalExc, signalWithStartExc })
        {
            Assert.Equal(HandlerErrorType.BadRequest, Assert.IsType<HandlerException>(exc).ErrorType);
            Assert.Contains("only one signal can be sent per Nexus Operation invocation", exc.Message);
        }
    }

    // Replaces rather than clones the options, which would drop the internal request ID if the
    // Nexus signal interceptor ran outside of this one.
    private sealed class ReplaceSignalOptionsInterceptor : IClientInterceptor
    {
        public ClientOutboundInterceptor InterceptClient(ClientOutboundInterceptor nextInterceptor) =>
            new Outbound(nextInterceptor);

        private sealed class Outbound : ClientOutboundInterceptor
        {
            public Outbound(ClientOutboundInterceptor next)
                : base(next)
            {
            }

            public override Task SignalWorkflowAsync(SignalWorkflowInput input) =>
                base.SignalWorkflowAsync(
                    input with { Options = new WorkflowSignalOptions { Rpc = input.Options?.Rpc } });
        }
    }

    private class CancelOverrideHandler : TemporalOperationHandler<string, string>
    {
        public CancelOverrideHandler(
            Func<ITemporalNexusClient, string,
                Task<TemporalOperationResult<string>>> startFunc)
            : base(startFunc)
        {
        }

        public int CancelCallCount { get; private set; }

        public string? CapturedWorkflowId { get; private set; }

        public NexusOperationInfo? CapturedInfo { get; private set; }

        protected override Task CancelWorkflowRunAsync(CancelWorkflowRunInput input)
        {
            CancelCallCount++;
            CapturedWorkflowId = input.WorkflowId;
            CapturedInfo = NexusOperationExecutionContext.Current.Info;
            return base.CancelWorkflowRunAsync(input);
        }
    }

    private async Task<string> CreateNexusEndpointAsync(string taskQueue)
    {
        var name = $"nexus-endpoint-{taskQueue}";
        await Env.TestEnv.CreateNexusEndpointAsync(name, taskQueue);
        return name;
    }

    private async Task<(string[] ActivityIds, string CallerWorkflowId)>
        RunRawActivityStartTwoActivitiesAsync()
    {
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}").
            AddNexusService(new HandlerFactoryStringService(() =>
                OperationHandler.Sync<string, string>(async (ctx, input) =>
                {
                    var client = NexusOperationExecutionContext.Current.TemporalClient;
                    var taskQueue = NexusOperationExecutionContext.Current.Info.TaskQueue;
                    var first = await client.StartActivityAsync<string>(
                        () => ActivityStubs.EchoAsync($"{input}-a"),
                        new()
                        {
                            Id = $"act-a-{Guid.NewGuid()}",
                            TaskQueue = taskQueue,
                            ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                        });
                    var second = await client.StartActivityAsync<string>(
                        () => ActivityStubs.EchoAsync($"{input}-b"),
                        new()
                        {
                            Id = $"act-b-{Guid.NewGuid()}",
                            TaskQueue = taskQueue,
                            ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                        });
                    return $"{first.Id}|{second.Id}|{await first.GetResultAsync()}|" +
                        $"{await second.GetResultAsync()}";
                }))).
            AddActivity(ActivityStubs.EchoAsync);
        var endpoint = await CreateNexusEndpointAsync(workerOptions.TaskQueue!);

        var callerWorkflowId = $"caller-{Guid.NewGuid()}";
        string[]? activityIds = null;
        await RunInWorkflowAsync(
            workerOptions,
            async () =>
            {
                var result = await Workflow.CreateNexusWorkflowClient<IStringService>(endpoint).
                    ExecuteNexusOperationAsync(svc => svc.DoSomething("hello"));
                var parts = result.Split('|');
                Assert.Equal("echo-activity:hello-a|echo-activity:hello-b", $"{parts[2]}|{parts[3]}");
                activityIds = new[] { parts[0], parts[1] };
            },
            callerWorkflowId: callerWorkflowId);
        return (activityIds!, callerWorkflowId);
    }

    [Workflow]
    public class CustomFuncWorkflow
    {
        private readonly Func<Task<object?>> func;

        public CustomFuncWorkflow(Func<Task<object?>> func) => this.func = func;

        [WorkflowRun]
        public Task<object?> RunAsync() => func();
    }

    private async Task<WorkflowHandle> RunInWorkflowAsync(
        TemporalWorkerOptions workerOptions,
        Func<Task> inWorkflowFunc,
        Func<WorkflowHandle, Task>? beforeGetResultFunc = null,
        Func<WorkflowHandle, Task>? checkResultFunc = null,
        string? callerWorkflowId = null) =>
        await RunInWorkflowAsync<object?>(
            workerOptions,
            async () =>
            {
                await inWorkflowFunc();
                return null;
            },
            beforeGetResultFunc,
            checkResultFunc,
            callerWorkflowId);

    private async Task<WorkflowHandle<CustomFuncWorkflow, TResult>> RunInWorkflowAsync<TResult>(
        TemporalWorkerOptions workerOptions,
        Func<Task<TResult>> inWorkflowFunc,
        Func<WorkflowHandle<CustomFuncWorkflow, TResult>, Task>? beforeGetResultFunc = null,
        Func<WorkflowHandle<CustomFuncWorkflow, TResult>, Task>? checkResultFunc = null,
        string? callerWorkflowId = null,
        TemporalClient? client = null)
    {
        client ??= (TemporalClient)Client;
        workerOptions = (TemporalWorkerOptions)workerOptions.Clone();
        // We want xUnit assertions to fail the workflow
        workerOptions.Interceptors = (workerOptions.Interceptors ?? Array.Empty<IWorkerInterceptor>()).
            Append(new XunitExceptionInterceptor()).ToList();
        workerOptions.AddWorkflow(WorkflowDefinition.Create(
            typeof(CustomFuncWorkflow),
            null,
            _args => new CustomFuncWorkflow(async () => await inWorkflowFunc())));
        using var worker = new TemporalWorker(client, workerOptions);
        return await worker.ExecuteAsync(async () =>
        {
            var untypedHandle = await client.StartWorkflowAsync(
                (CustomFuncWorkflow wf) => wf.RunAsync(),
                new(callerWorkflowId ?? $"wf-{Guid.NewGuid()}", workerOptions.TaskQueue!));
            var handle = new WorkflowHandle<CustomFuncWorkflow, TResult>(
                Client: client,
                Id: untypedHandle.Id,
                RunId: untypedHandle.RunId,
                ResultRunId: untypedHandle.ResultRunId,
                FirstExecutionRunId: untypedHandle.FirstExecutionRunId);
            if (beforeGetResultFunc is { } beforeFunc)
            {
                await beforeFunc(handle);
            }
            if (checkResultFunc is { } checkFunc)
            {
                await checkFunc(handle);
            }
            else
            {
                await handle.GetResultAsync();
            }
            return handle;
        });
    }
}
