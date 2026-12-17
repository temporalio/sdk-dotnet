namespace Temporalio.Tests.Worker;

using System.Collections.Concurrent;
using System.Threading;
using Google.Protobuf;
using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Activities;
using Temporalio.Api.Common.V1;
using Temporalio.Api.History.V1;
using Temporalio.Bridge.Api.WorkflowCommands;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Nexus;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;

// These tests pin the storage target attached at each outbound offload site. Round-trip offload
// and retrieval are covered by ExternalStorageEndToEndTests; here the driver records the target it
// was given per payload so each site's target kind and fields can be asserted against the spec.
public class ExternalStorageTargetTests : WorkflowEnvironmentTestBase
{
    private static readonly IStorageDriverTargetInfo.Workflow CurrentWorkflow =
        new("ns", "wf", "run", "WorkflowType");

    // Keyed by activity ID, since each test parks its own activity
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<byte[]>> ParkedNexusActivities = new();

    public ExternalStorageTargetTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [Workflow]
    public class TargetResultWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input) => $"result: {input}";
    }

    [Workflow]
    public class TargetActivityWorkflow
    {
        [Activity]
        public static string Echo(string input) => $"activity: {input}";

        [WorkflowRun]
        public async Task<string> RunAsync(string input) =>
            await Workflow.ExecuteActivityAsync(
                () => Echo(input),
                new() { StartToCloseTimeout = TimeSpan.FromSeconds(10) });
    }

    [Workflow]
    public class TargetSignalWorkflow
    {
        private string? received;

        [WorkflowRun]
        public async Task<string> RunAsync()
        {
            await Workflow.WaitConditionAsync(() => received != null);
            return received!;
        }

        [WorkflowSignal]
        public async Task SubmitAsync(string value) => received = value;
    }

    [Activity]
    public static Task<string> StandaloneEcho(string input) => Task.FromResult($"standalone: {input}");

    [Workflow]
    public class ParkWorkflow
    {
        internal const string ActivityId = "park-act";

        [WorkflowRun]
        public async Task<string> RunAsync(string input) =>
            await Workflow.ExecuteActivityAsync<string>(
                "Park",
                new object?[] { input },
                new() { StartToCloseTimeout = TimeSpan.FromMinutes(1), ActivityId = ActivityId });
    }

    [Workflow]
    public class TargetChildWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input) => $"child: {input}";
    }

    [Workflow]
    public class TargetParentWorkflow
    {
        internal const string ChildId = "target-child";

        [WorkflowRun]
        public async Task<string> RunAsync(string input) =>
            await Workflow.ExecuteChildWorkflowAsync(
                (TargetChildWorkflow wf) => wf.RunAsync(input),
                new() { Id = ChildId });
    }

    [Workflow]
    public class TargetContinueWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input)
        {
            if (Workflow.Info.ContinuedRunId != null)
            {
                return $"continued: {input}";
            }

            throw Workflow.CreateContinueAsNewException(
                (TargetContinueWorkflow wf) => wf.RunAsync(input));
        }
    }

    [NexusService]
    public interface ITargetNexusService
    {
        [NexusOperation]
        string Echo(string input);

        [NexusOperation]
        string FailOperation(string input);

        [NexusOperation]
        string FailHandler(string input);

        [NexusOperation]
        string StartWorkflow(string workflowId);

        [NexusOperation]
        string StartActivity(TargetNexusActivityInput input);

        [NexusOperation]
        string UpdateWorkflow(string workflowId);
    }

    public record TargetNexusActivityInput(string ActivityId, bool Park);

    [NexusServiceHandler(typeof(ITargetNexusService))]
    public class TargetNexusServiceHandler
    {
        [NexusOperationHandler]
        public IOperationHandler<string, string> Echo() =>
            OperationHandler.Sync<string, string>((context, input) => $"nexus: {input}");

        // The details give the failure a payload to store.
        [NexusOperationHandler]
        public IOperationHandler<string, string> FailOperation() =>
            OperationHandler.Sync<string, string>(string (context, input) =>
                throw OperationException.CreateFailed(
                    "operation failed",
                    new ApplicationFailureException("cause", details: new object?[] { input })));

        [NexusOperationHandler]
        public IOperationHandler<string, string> FailHandler() =>
            OperationHandler.Sync<string, string>(string (context, input) =>
                throw new HandlerException(
                    HandlerErrorType.BadRequest,
                    "handler failed",
                    new ApplicationFailureException("cause", details: new object?[] { input })));

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> StartWorkflow(
            ITemporalNexusClient client, string workflowId) =>
            client.StartWorkflowAsync(
                (TargetResultWorkflow wf) => wf.RunAsync("nexus"), new() { Id = workflowId });

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> StartActivity(
            ITemporalNexusClient client, TargetNexusActivityInput input) =>
            client.StartActivityAsync(
                () => NexusActivity(input.Park),
                new() { Id = input.ActivityId, StartToCloseTimeout = TimeSpan.FromMinutes(1) });

        [TemporalOperation]
        public Task<TemporalOperationResult<string>> UpdateWorkflow(
            ITemporalNexusClient client, string workflowId) =>
            client.StartWorkflowUpdateAsync(
                workflowId,
                (TargetUpdateWorkflow wf) => wf.UpdateAsync(),
                new($"{workflowId}-update", WorkflowUpdateStage.Accepted));
    }

    [Workflow]
    public class TargetNexusCallerWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string endpoint) =>
            await Workflow.CreateNexusWorkflowClient<ITargetNexusService>(endpoint)
                .ExecuteNexusOperationAsync(svc => svc.Echo("hi"), new() { Summary = "summary" });
    }

    [Workflow]
    public class TargetUpdateWorkflow
    {
        private bool finished;

        [WorkflowRun]
        public Task RunAsync() => Workflow.WaitConditionAsync(() => finished);

        [WorkflowSignal]
        public async Task FinishAsync() => finished = true;

        [WorkflowUpdate]
        public async Task<string> UpdateAsync() => "updated";
    }

    [Activity]
    public static async Task<string> NexusActivity(bool park)
    {
        if (park)
        {
            var info = ActivityExecutionContext.Current.Info;
            ParkedNexusActivities.GetOrAdd(
                info.ActivityId,
                _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult(info.TaskToken);
            throw new CompleteAsyncException();
        }
        return "nexus activity";
    }

    [Fact]
    public async Task ClientStartInput_TargetsWorkflowWithTypeButNoRun()
    {
        var (client, driver) = ClientWithCapture();

        // No worker polls this queue, so the client is the only possible offloader of the input.
        var workflowId = $"workflow-{Guid.NewGuid()}";
        var handle = await client.StartWorkflowAsync(
            (TargetResultWorkflow wf) => wf.RunAsync("hi"),
            new(id: workflowId, taskQueue: $"tq-{Guid.NewGuid()}"));

        try
        {
            var started = await FirstEventAsync(
                handle, e => e.WorkflowExecutionStartedEventAttributes != null);
            var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                driver.TargetFor(started.WorkflowExecutionStartedEventAttributes.Input));
            Assert.Equal(client.Options.Namespace, target.Namespace);
            Assert.Equal(workflowId, target.WorkflowId);
            Assert.Null(target.RunId);
            Assert.Equal("TargetResultWorkflow", target.WorkflowType);
        }
        finally
        {
            await handle.TerminateAsync();
        }
    }

    [Fact]
    public async Task ClientStartMemo_TargetsWorkflowWithTypeButNoRun()
    {
        var (client, driver) = ClientWithCapture();

        var workflowId = $"workflow-{Guid.NewGuid()}";
        var handle = await client.StartWorkflowAsync(
            (TargetResultWorkflow wf) => wf.RunAsync("hi"),
            new(id: workflowId, taskQueue: $"tq-{Guid.NewGuid()}")
            {
                Memo = new Dictionary<string, object> { ["key"] = "memo-value" },
            });

        try
        {
            var started = await FirstEventAsync(
                handle, e => e.WorkflowExecutionStartedEventAttributes != null);
            var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                driver.TargetFor(started.WorkflowExecutionStartedEventAttributes.Memo.Fields["key"]));
            Assert.Equal(client.Options.Namespace, target.Namespace);
            Assert.Equal(workflowId, target.WorkflowId);
            Assert.Null(target.RunId);
            Assert.Equal("TargetResultWorkflow", target.WorkflowType);
        }
        finally
        {
            await handle.TerminateAsync();
        }
    }

    [Fact]
    public async Task ClientSignalInput_TargetsWorkflowWithRunButNoType()
    {
        var (client, driver) = ClientWithCapture();

        var workflowId = $"workflow-{Guid.NewGuid()}";
        var handle = await client.StartWorkflowAsync(
            (TargetSignalWorkflow wf) => wf.RunAsync(),
            new(id: workflowId, taskQueue: $"tq-{Guid.NewGuid()}"));

        try
        {
            await handle.SignalAsync(wf => wf.SubmitAsync("signaled"));

            var signaled = await FirstEventAsync(
                handle, e => e.WorkflowExecutionSignaledEventAttributes != null);
            var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                driver.TargetFor(signaled.WorkflowExecutionSignaledEventAttributes.Input));
            Assert.Equal(client.Options.Namespace, target.Namespace);
            Assert.Equal(workflowId, target.WorkflowId);
            Assert.Equal(handle.RunId, target.RunId);
            Assert.Null(target.WorkflowType);
        }
        finally
        {
            await handle.TerminateAsync();
        }
    }

    [Fact]
    public async Task WorkerActivityResult_TargetsOwningWorkflowWithAllFields()
    {
        var (client, driver) = ClientWithCapture();
        await ExecuteWorkerAsync<TargetActivityWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (TargetActivityWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("activity: hi", await handle.GetResultAsync());

                // The activity result is offloaded by the activity worker against the owning
                // workflow, so the target carries all four workflow fields.
                var completed = await FirstEventAsync(
                    handle, e => e.ActivityTaskCompletedEventAttributes != null);
                var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                    driver.TargetFor(completed.ActivityTaskCompletedEventAttributes.Result));
                Assert.Equal(client.Options.Namespace, target.Namespace);
                Assert.Equal(handle.Id, target.WorkflowId);
                Assert.Equal(handle.ResultRunId, target.RunId);
                Assert.Equal("TargetActivityWorkflow", target.WorkflowType);
            },
            new TemporalWorkerOptions().AddActivity(TargetActivityWorkflow.Echo));
    }

    [Fact]
    public async Task WorkflowActivityInput_TargetsOwningWorkflowWithAllFields()
    {
        var (client, driver) = ClientWithCapture();
        await ExecuteWorkerAsync<TargetActivityWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (TargetActivityWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("activity: hi", await handle.GetResultAsync());

                // The activity's input rides the scheduling command on the workflow task
                // completion, which keeps the owning workflow as its target.
                var scheduled = await FirstEventAsync(
                    handle, e => e.ActivityTaskScheduledEventAttributes != null);
                var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                    driver.TargetFor(scheduled.ActivityTaskScheduledEventAttributes.Input));
                Assert.Equal(client.Options.Namespace, target.Namespace);
                Assert.Equal(handle.Id, target.WorkflowId);
                Assert.Equal(handle.ResultRunId, target.RunId);
                Assert.Equal("TargetActivityWorkflow", target.WorkflowType);
            },
            new TemporalWorkerOptions().AddActivity(TargetActivityWorkflow.Echo));
    }

    [Fact]
    public async Task ChildWorkflowStart_TargetsChildWithTypeButNoRun()
    {
        var (client, driver) = ClientWithCapture();
        await ExecuteWorkerAsync<TargetParentWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (TargetParentWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("child: hi", await handle.GetResultAsync());

                // The child's input names the child being started; the server has not assigned it
                // a run yet.
                var initiated = await FirstEventAsync(
                    handle, e => e.StartChildWorkflowExecutionInitiatedEventAttributes != null);
                var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                    driver.TargetFor(
                        initiated.StartChildWorkflowExecutionInitiatedEventAttributes.Input));
                Assert.Equal(client.Options.Namespace, target.Namespace);
                Assert.Equal(TargetParentWorkflow.ChildId, target.WorkflowId);
                Assert.Null(target.RunId);
                Assert.Equal("TargetChildWorkflow", target.WorkflowType);
            },
            new TemporalWorkerOptions().AddWorkflow<TargetChildWorkflow>());
    }

    [Fact]
    public async Task ChildWorkflowResult_TargetsParent()
    {
        var (client, driver) = ClientWithCapture();
        await ExecuteWorkerAsync<TargetParentWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (TargetParentWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("child: hi", await handle.GetResultAsync());

                // The child's result is read by its parent, so the child's worker offloads it
                // against the parent rather than the child itself.
                var childHandle = client.GetWorkflowHandle(TargetParentWorkflow.ChildId);
                var completed = await FirstEventAsync(
                    childHandle, e => e.WorkflowExecutionCompletedEventAttributes != null);
                var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                    driver.TargetFor(completed.WorkflowExecutionCompletedEventAttributes.Result));
                Assert.Equal(client.Options.Namespace, target.Namespace);
                Assert.Equal(handle.Id, target.WorkflowId);
                Assert.Equal(handle.ResultRunId, target.RunId);
                Assert.Null(target.WorkflowType);
            },
            new TemporalWorkerOptions().AddWorkflow<TargetChildWorkflow>());
    }

    [Fact]
    public async Task ContinueAsNewArg_TargetsSameWorkflowWithTypeButNoRun()
    {
        var (client, driver) = ClientWithCapture();
        await ExecuteWorkerAsync<TargetContinueWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (TargetContinueWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
            Assert.Equal("continued: hi", await handle.GetResultAsync());

            // The continue-as-new arg names the same workflow id and new type, with no run yet.
            var firstRun = handle with { RunId = handle.FirstExecutionRunId };
            var continued = await FirstEventAsync(
                firstRun, e => e.WorkflowExecutionContinuedAsNewEventAttributes != null);
            var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(
                driver.TargetFor(continued.WorkflowExecutionContinuedAsNewEventAttributes.Input));
            Assert.Equal(client.Options.Namespace, target.Namespace);
            Assert.Equal(handle.Id, target.WorkflowId);
            Assert.Null(target.RunId);
            Assert.Equal("TargetContinueWorkflow", target.WorkflowType);
        });
    }

    [Fact]
    public async Task StandaloneActivityResult_TargetsActivityWithAllFields()
    {
        var (client, driver) = ClientWithCapture();
        var taskQueue = $"tq-{Guid.NewGuid()}";
        var activityId = $"act-{Guid.NewGuid()}";
        var options = new TemporalWorkerOptions(taskQueue).AddActivity(StandaloneEcho);
        options.Interceptors ??= new[] { new XunitExceptionInterceptor() };
        using var worker = new TemporalWorker(client, options);
        await worker.ExecuteAsync(async () =>
        {
            var result = await client.ExecuteActivityAsync(
                () => StandaloneEcho("hi"),
                new(activityId, taskQueue)
                {
                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                });
            Assert.Equal("standalone: hi", result);
        });

        // The worker offloads the result against the standalone activity itself, with the run id
        // threaded from the task start. (The client-side arg offload does not yet know the run id.)
        Assert.Contains(
            driver.RecordedTargets,
            t => t is IStorageDriverTargetInfo.Activity activity &&
                activity.Namespace == client.Options.Namespace &&
                activity.ActivityId == activityId &&
                activity.ActivityType == "StandaloneEcho" &&
                !string.IsNullOrEmpty(activity.RunId));
    }

    [Fact]
    public async Task AsyncActivityCompleteById_TargetsSchedulingWorkflow()
    {
        var (client, driver) = ClientWithCapture();
        await RunParkedActivityAsync(client, async (reference, completeWith) =>
        {
            var before = driver.RecordedTargets.Length;
            await client.GetAsyncActivityHandle(
                reference.WorkflowId, reference.RunId, reference.ActivityId)
                .CompleteAsync(completeWith);

            // The id reference names the scheduling workflow, so the result is offloaded against it
            // (with no workflow type, which the reference does not carry).
            var completionTarget = Assert.Single(driver.RecordedTargets.Skip(before));
            var target = Assert.IsType<IStorageDriverTargetInfo.Workflow>(completionTarget);
            Assert.Equal(client.Options.Namespace, target.Namespace);
            Assert.Equal(reference.WorkflowId, target.WorkflowId);
            Assert.Equal(reference.RunId, target.RunId);
            Assert.Null(target.WorkflowType);
        });
    }

    [Fact]
    public async Task ClientAndWorkerStores_CarryTheirNamespace()
    {
        var (client, driver) = ClientWithCapture();
        await ExecuteWorkerAsync<TargetActivityWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (TargetActivityWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("activity: hi", await handle.GetResultAsync());

                Assert.NotEmpty(driver.RecordedNamespaces);
                Assert.All(
                    driver.RecordedNamespaces, ns => Assert.Equal(client.Options.Namespace, ns));
            },
            new TemporalWorkerOptions().AddActivity(TargetActivityWorkflow.Echo));
    }

    [Fact]
    public async Task AsyncActivityCompleteByTaskToken_CarriesClientNamespace()
    {
        var (client, driver) = ClientWithCapture();
        await RunParkedActivityAsync(client, async (reference, completeWith) =>
        {
            var before = driver.RecordedNamespaces.Length;
            await client.GetAsyncActivityHandle(reference.TaskToken).CompleteAsync(completeWith);

            Assert.Equal(
                client.Options.Namespace,
                Assert.Single(driver.RecordedNamespaces.Skip(before)));
        });
    }

    [Fact]
    public async Task AsyncActivityCompleteByTaskToken_HasNoTarget()
    {
        var (client, driver) = ClientWithCapture();
        await RunParkedActivityAsync(client, async (reference, completeWith) =>
        {
            var before = driver.RecordedTargets.Length;
            await client.GetAsyncActivityHandle(reference.TaskToken).CompleteAsync(completeWith);

            // A task token carries no execution identity, so the result is offloaded without a
            // target.
            Assert.Null(Assert.Single(driver.RecordedTargets.Skip(before)));
        });
    }

    // The failure goes back to the Nexus caller, but the activity's next attempt reads the last
    // heartbeat details. The failure is non-retryable so that no next attempt has to be completed.
    [Fact]
    public async Task AsyncActivityFailWithNexusContext_KeepsHeartbeatDetailsWithTheActivity()
    {
        var (client, driver) = ClientWithCapture();
        var reached = new TaskCompletionSource<ActivityInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        [Activity("Park")]
        string Park(string input)
        {
            reached.SetResult(ActivityExecutionContext.Current.Info);
            throw new CompleteAsyncException();
        }

        var taskQueue = $"tq-{Guid.NewGuid()}";
        using var worker = new TemporalWorker(
            client,
            new TemporalWorkerOptions(taskQueue).AddWorkflow<ParkWorkflow>().AddActivity(Park));
        await worker.ExecuteAsync(async () =>
        {
            var handle = await client.StartWorkflowAsync(
                (ParkWorkflow wf) => wf.RunAsync("hi"),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue));
            var info = await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var before = driver.RecordedTargets.Length;
            await client.GetAsyncActivityHandle(info.WorkflowId!, info.WorkflowRunId!, info.ActivityId)
                .WithSerializationContext(new ISerializationContext.Nexus("endpoint", "service", "operation"))
                .FailAsync(
                    new ApplicationFailureException(
                        "failed", nonRetryable: true, details: new[] { "failure details" }),
                    new() { LastHeartbeatDetails = new[] { "beat" } });

            var recorded = driver.RecordedTargets.Skip(before).Take(2).ToArray();
            Assert.Contains(new IStorageDriverTargetInfo.Nexus("endpoint", "service", "operation"), recorded);
            Assert.Contains(
                new IStorageDriverTargetInfo.Workflow(
                    client.Options.Namespace, info.WorkflowId!, info.WorkflowRunId, WorkflowType: null),
                recorded);
            await Assert.ThrowsAsync<WorkflowFailedException>(() => handle.GetResultAsync());
        });
    }

    [Fact]
    public async Task ScheduleAction_TargetsStartedWorkflowButOwnMemoHasNoTarget()
    {
        var (client, driver) = ClientWithCapture();
        var scheduleId = $"schedule-{Guid.NewGuid()}";
        var workflowId = $"workflow-{Guid.NewGuid()}";
        var action = ScheduleActionStartWorkflow.Create(
            "TargetResultWorkflow",
            new object?[] { "hi" },
            new(id: workflowId, taskQueue: $"tq-{Guid.NewGuid()}"));
        var schedule = new Schedule(
            Action: action,
            Spec: new() { Calendars = new List<ScheduleCalendarSpec> { new() } })
        {
            State = new() { Paused = true },
        };
        var scheduleOptions = new ScheduleOptions
        {
            Memo = new Dictionary<string, object> { ["scheduleMemo"] = "own" },
        };

        var handle = await client.CreateScheduleAsync(scheduleId, schedule, scheduleOptions);
        try
        {
            // The action's payloads name the workflow the schedule will start.
            Assert.Contains(
                driver.RecordedTargets,
                t => t is IStorageDriverTargetInfo.Workflow w &&
                    w.Namespace == client.Options.Namespace &&
                    w.WorkflowId == workflowId &&
                    w.RunId == null &&
                    w.WorkflowType == "TargetResultWorkflow");

            // The schedule's own memo is read by the internal scheduler workflow, which the SDK
            // cannot name, so it is offloaded without a target. It is the only untargeted offload
            // here, since every action payload names the started workflow.
            Assert.Contains(driver.RecordedTargets, t => t == null);
        }
        finally
        {
            await handle.DeleteAsync();
        }
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.NeedsCloudAdaptation,
        "Requires Cloud Nexus endpoint setup and cleanup.")]
    public async Task WorkflowNexusOperation_TargetsTheOperationButNotItsSummary()
    {
        await RunNexusAsync(async (client, driver, endpoint, taskQueue) =>
        {
            var handle = await client.StartWorkflowAsync(
                (TargetNexusCallerWorkflow wf) => wf.RunAsync(endpoint),
                new($"workflow-{Guid.NewGuid()}", taskQueue));
            Assert.Equal("nexus: hi", await handle.GetResultAsync());

            var operation = new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", "Echo");
            var scheduled = await FirstEventAsync(
                handle, e => e.NexusOperationScheduledEventAttributes != null);
            Assert.Equal(operation, driver.TargetFor(scheduled.NexusOperationScheduledEventAttributes.Input));
            Assert.Equal(
                new IStorageDriverTargetInfo.Workflow(
                    client.Options.Namespace, handle.Id, handle.ResultRunId, "TargetNexusCallerWorkflow"),
                driver.TargetFor(scheduled.UserMetadata.Summary));
            var completed = await FirstEventAsync(
                handle, e => e.NexusOperationCompletedEventAttributes != null);
            Assert.Equal(operation, driver.TargetFor(completed.NexusOperationCompletedEventAttributes.Result));
        });
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Requires a Cloud namespace with Standalone Nexus Operations enabled.")]
    public async Task NexusClientOperation_TargetsTheOperation()
    {
        await RunNexusAsync(async (client, driver, endpoint, _) =>
        {
            var options = OperationOptions();
            options.Summary = "summary";
            Assert.Equal(
                "nexus: hi",
                await client.CreateNexusClient<ITargetNexusService>(endpoint).ExecuteNexusOperationAsync(
                    svc => svc.Echo("hi"), options));

            // The input and summary the client stores, and the result the handler stores
            var operation = new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", "Echo");
            Assert.Equal(new[] { operation, operation, operation }, driver.RecordedTargets);
        });
    }

    [Theory]
    [InlineData(nameof(ITargetNexusService.FailOperation))]
    [InlineData(nameof(ITargetNexusService.FailHandler))]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Requires a Cloud namespace with Standalone Nexus Operations enabled.")]
    public async Task NexusHandlerFailure_TargetsTheOperation(string operationName)
    {
        await RunNexusAsync(async (client, driver, endpoint, _) =>
        {
            var nexusClient = client.CreateNexusClient<ITargetNexusService>(endpoint);
            await Assert.ThrowsAsync<NexusOperationFailedException>(() =>
                operationName == nameof(ITargetNexusService.FailOperation) ?
                    nexusClient.ExecuteNexusOperationAsync(svc => svc.FailOperation("detail"), OperationOptions()) :
                    nexusClient.ExecuteNexusOperationAsync(svc => svc.FailHandler("detail"), OperationOptions()));

            // The input the client stores, and the failure detail the handler stores
            var operation = new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", operationName);
            Assert.Equal(new[] { operation, operation }, driver.RecordedTargets);
        });
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Requires a Cloud namespace with Standalone Nexus Operations enabled.")]
    public async Task NexusStartedWorkflowResult_TargetsTheOperation()
    {
        await RunNexusAsync(async (client, driver, endpoint, _) =>
        {
            var workflowId = $"workflow-{Guid.NewGuid()}";
            Assert.Equal(
                "result: nexus",
                await client.CreateNexusClient<ITargetNexusService>(endpoint).ExecuteNexusOperationAsync(
                    svc => svc.StartWorkflow(workflowId), OperationOptions()));

            var handle = client.GetWorkflowHandle(workflowId);
            var completed = await FirstEventAsync(
                handle, e => e.WorkflowExecutionCompletedEventAttributes != null);
            Assert.Equal(
                new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", "StartWorkflow"),
                driver.TargetFor(completed.WorkflowExecutionCompletedEventAttributes.Result));
        });
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Requires a Cloud namespace with Standalone Nexus Operations and Activities enabled.")]
    public async Task NexusStartedActivityResult_TargetsTheOperation()
    {
        await RunNexusAsync(async (client, driver, endpoint, _) =>
        {
            var activityId = $"act-{Guid.NewGuid()}";
            Assert.Equal(
                "nexus activity",
                await client.CreateNexusClient<ITargetNexusService>(endpoint).ExecuteNexusOperationAsync(
                    svc => svc.StartActivity(new(activityId, Park: false)), OperationOptions()));

            var described = await client.Connection.WorkflowService.DescribeActivityExecutionAsync(new()
            {
                Namespace = client.Options.Namespace,
                ActivityId = activityId,
                IncludeOutcome = true,
            });
            Assert.Equal(
                new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", "StartActivity"),
                driver.TargetFor(described.Outcome.Result));
        });
    }

    // Completing the activity with the operation's context stores the result for the operation,
    // even though the default converter ignores the context. Heartbeat details keep their target,
    // which a task token has none of.
    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Requires a Cloud namespace with Standalone Nexus Operations and Activities enabled.")]
    public async Task NexusStartedAsyncActivityCompletion_TargetsTheOperation()
    {
        await RunNexusAsync(async (client, driver, endpoint, _) =>
        {
            var activityId = $"act-{Guid.NewGuid()}";
            var operation = await client.CreateNexusClient<ITargetNexusService>(endpoint).StartNexusOperationAsync(
                svc => svc.StartActivity(new(activityId, Park: true)), OperationOptions());
            var taskToken = await ParkedNexusActivities.GetOrAdd(
                activityId,
                _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task.WaitAsync(TimeSpan.FromSeconds(30));
            var asyncHandle = client.GetAsyncActivityHandle(taskToken).WithSerializationContext(
                new ISerializationContext.Nexus(endpoint, "TargetNexusService", "StartActivity"));

            var before = driver.RecordedTargets.Length;
            await asyncHandle.HeartbeatAsync(new() { Details = new[] { "beat" } });
            Assert.Null(Assert.Single(driver.RecordedTargets.Skip(before)));

            before = driver.RecordedTargets.Length;
            await asyncHandle.CompleteAsync("async value");
            Assert.Equal(
                new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", "StartActivity"),
                Assert.Single(driver.RecordedTargets.Skip(before)));
            Assert.Equal("async value", await operation.GetResultAsync());
        });
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Requires a Cloud namespace with Standalone Nexus Operations enabled.")]
    public async Task NexusSentUpdateOutcome_TargetsTheOperation()
    {
        await RunNexusAsync(async (client, driver, endpoint, taskQueue) =>
        {
            var handle = await client.StartWorkflowAsync(
                (TargetUpdateWorkflow wf) => wf.RunAsync(), new($"workflow-{Guid.NewGuid()}", taskQueue));
            Assert.Equal(
                "updated",
                await client.CreateNexusClient<ITargetNexusService>(endpoint).ExecuteNexusOperationAsync(
                    svc => svc.UpdateWorkflow(handle.Id), OperationOptions()));
            await handle.SignalAsync(wf => wf.FinishAsync());
            await handle.GetResultAsync();

            var completed = await FirstEventAsync(
                handle, e => e.WorkflowExecutionUpdateCompletedEventAttributes != null);
            Assert.Equal(
                new IStorageDriverTargetInfo.Nexus(endpoint, "TargetNexusService", "UpdateWorkflow"),
                driver.TargetFor(completed.WorkflowExecutionUpdateCompletedEventAttributes.Outcome.Success));
        });
    }

    // The command-to-target switch lists every command variant and throws on an unclassified one.
    // The compiler cannot enforce that over the generated oneof, so this exercises every variant to
    // catch a newly added command that nobody classified, rather than waiting for it to throw in a
    // running worker.
    [Fact]
    public void StorageTargetsForCommand_ClassifiesEveryCommandVariant()
    {
        var currentWorkflow = new IStorageDriverTargetInfo.Workflow("ns", "wf", "run", "WorkflowType");
        var parent = new WorkflowInfo.ParentInfo("parent-ns", "parent-run", "parent-wf");
        foreach (var variant in Enum.GetValues<WorkflowCommand.VariantOneofCase>())
        {
            // The unset variant carries no command to classify.
            if (variant == WorkflowCommand.VariantOneofCase.None)
            {
                continue;
            }

            var command = CommandWithVariant(variant);
            try
            {
                WorkflowWorker.StorageTargetsForCommand(command, currentWorkflow, parent, instance: null);
            }
            catch (InvalidOperationException e)
            {
                // Reaching the switch's fail-loud arm means the variant is unclassified.
                Assert.Fail($"Command variant {variant} is not classified: {e.Message}");
            }
        }
    }

    // The signal-target switch lists every target variant and throws on an unhandled one. As with
    // the command switch, this exercises every variant so a newly added target that nobody
    // classified fails here rather than in a running worker.
    [Fact]
    public void StorageTargetForSignalExternal_TargetsEverySignalVariant()
    {
        var currentWorkflow = new IStorageDriverTargetInfo.Workflow("ns", "wf", "run", "WorkflowType");
        foreach (var target in Enum.GetValues<SignalExternalWorkflowExecution.TargetOneofCase>())
        {
            // The unset target addresses no execution, so it alone has no target to assert.
            if (target == SignalExternalWorkflowExecution.TargetOneofCase.None)
            {
                continue;
            }

            var signal = SignalWithTarget(target);
            try
            {
                Assert.NotNull(
                    WorkflowWorker.StorageTargetForSignalExternal(signal, currentWorkflow));
            }
            catch (InvalidOperationException e)
            {
                // Reaching the switch's fail-loud arm means the target is unhandled.
                Assert.Fail($"Signal target {target} is not handled: {e.Message}");
            }
        }
    }

    // Each command stores under its own target, and all of a completion's commands share one
    // concurrency limit. The driver holds every store until two are in flight at once, which only
    // happens if both commands are stored in the same pass.
    [Fact]
    public async Task StoreCompletionPayloads_StoresAllCommandsInOnePassUnderEachTarget()
    {
        var driver = new HoldUntilConcurrentDriver(2);
        var storage = new ExternalStorage(driver)
        {
            PayloadSizeThreshold = 1,
            Concurrency = ExternalStorageConcurrency.Default with { MaxOperationsPerMessage = 2 },
        };
        var currentWorkflow = new IStorageDriverTargetInfo.Workflow("ns", "wf", "run", "WorkflowType");
        var comp = new Bridge.Api.WorkflowCompletion.WorkflowActivationCompletion
        {
            RunId = "run",
            Successful = new()
            {
                Commands =
                {
                    new WorkflowCommand
                    {
                        StartChildWorkflowExecution = new()
                        {
                            Namespace = "child-ns",
                            WorkflowId = "child",
                            WorkflowType = "ChildType",
                            Input = { new Payload { Data = ByteString.CopyFromUtf8("child") } },
                        },
                    },
                    new WorkflowCommand
                    {
                        ScheduleActivity = new()
                        {
                            Arguments = { new Payload { Data = ByteString.CopyFromUtf8("activity") } },
                        },
                    },
                },
            },
        };

        await WorkflowWorker.StoreCompletionPayloadsAsync(
            ExternalStorageRunner.Create(storage, "ns", payloadCache: null),
            comp,
            currentWorkflow,
            parent: null,
            instance: null,
            codecContext: null,
            new StorageOperationMetricsBuilder()).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            new IStorageDriverTargetInfo.Workflow("child-ns", "child", RunId: null, "ChildType"),
            driver.Targets["child"]);
        Assert.Equal(currentWorkflow, driver.Targets["activity"]);
    }

    // The derive gives each message directly in a command the target for its user metadata, its
    // event group markers or its variant. This fails for a field of any other kind until it is
    // given a target of its own.
    [Fact]
    public void WorkflowCommand_HoldsOnlyUserMetadataEventGroupMarkersAndVariants()
    {
        var variant = Assert.Single(WorkflowCommand.Descriptor.Oneofs);
        Assert.All(
            WorkflowCommand.Descriptor.Fields.InDeclarationOrder(),
            field => Assert.True(
                field.FieldNumber == WorkflowCommand.UserMetadataFieldNumber ||
                field.FieldNumber == WorkflowCommand.EventGroupMarkersFieldNumber ||
                field.ContainingOneof == variant,
                $"Workflow command field {field.Name} has no storage target"));
    }

    // Only a child start's summary goes with its variant, because the server copies it into the
    // child; every other summary, and every event group marker, stays with the current workflow.
    [Fact]
    public async Task StoreCompletionPayloads_KeepsSummariesAndEventGroupMarkersWithTheCurrentWorkflow()
    {
        var parent = new WorkflowInfo.ParentInfo("parent-ns", "parent-run", "parent-wf");
        var targets = await StoreCompletionTargetsAsync(
            new[]
            {
                WithMetadata("child", new()
                {
                    StartChildWorkflowExecution = new()
                    {
                        Namespace = "ns",
                        WorkflowId = "child",
                        WorkflowType = "ChildType",
                        Input = { DataPayload("child input") },
                    },
                }),
                WithMetadata("signal", new()
                {
                    SignalExternalWorkflowExecution = new()
                    {
                        WorkflowExecution = new() { Namespace = "ns", WorkflowId = "other" },
                        Args = { DataPayload("signal args") },
                    },
                }),
                WithMetadata("continue", new()
                {
                    ContinueAsNewWorkflowExecution = new() { Arguments = { DataPayload("continue args") } },
                }),
                WithMetadata("complete", new()
                {
                    CompleteWorkflowExecution = new() { Result = DataPayload("complete result") },
                }),
                WithMetadata("nexus", new()
                {
                    ScheduleNexusOperation = new()
                    {
                        Endpoint = "endpoint",
                        Service = "service",
                        Operation = "operation",
                        Input = DataPayload("nexus input"),
                    },
                }),
                WithMetadata("activity", new()
                {
                    ScheduleActivity = new() { Arguments = { DataPayload("activity args") } },
                }),
            },
            parent);

        var child = new IStorageDriverTargetInfo.Workflow("ns", "child", RunId: null, "ChildType");
        var expected = new Dictionary<string, IStorageDriverTargetInfo?>
        {
            ["child summary"] = child,
            ["child input"] = child,
            ["signal args"] = new IStorageDriverTargetInfo.Workflow(
                "ns", "other", RunId: null, WorkflowType: null),
            ["continue args"] = CurrentWorkflow with { RunId = null, WorkflowType = null },
            ["complete result"] = new IStorageDriverTargetInfo.Workflow(
                "parent-ns", "parent-wf", "parent-run", WorkflowType: null),
            ["nexus input"] = new IStorageDriverTargetInfo.Nexus("endpoint", "service", "operation"),
            ["activity args"] = CurrentWorkflow,
        };
        foreach (var name in new[] { "child", "signal", "continue", "complete", "nexus", "activity" })
        {
            if (name != "child")
            {
                expected[$"{name} summary"] = CurrentWorkflow;
            }
            expected[$"{name} event group label"] = CurrentWorkflow;
        }
        Assert.Equal(expected, targets);
    }

    // No registered endpoint stands behind a System Nexus operation, so it goes to the target the
    // operation selected, or else stays with the current workflow.
    [Fact]
    public async Task StoreCompletionPayloads_TargetsTheScheduledNexusOperation()
    {
        var destination = new IStorageDriverTargetInfo.Workflow(
            "ns", "destination", RunId: null, "DestinationType");
        var instance = new NexusContextInstance();
        instance.PendingNexusStorageTargets[4] = destination;
        var targets = await StoreCompletionTargetsAsync(
            new WorkflowCommand[]
            {
                new()
                {
                    ScheduleNexusOperation = new()
                    {
                        Seq = 1,
                        Endpoint = "endpoint",
                        Service = "service",
                        Operation = "operation",
                        Input = DataPayload("endpoint input"),
                    },
                },
                new()
                {
                    ScheduleNexusOperation = new()
                    {
                        Seq = 2,
                        Service = "service",
                        Operation = "operation",
                        Input = DataPayload("no endpoint input"),
                    },
                },
                new()
                {
                    ScheduleNexusOperation = new()
                    {
                        Seq = 3,
                        Endpoint = SystemNexusPayloads.TemporalSystemEndpoint,
                        Service = "temporal.api.workflowservice.v1.WorkflowService",
                        Operation = "UntargetedOperation",
                        Input = DataPayload("untargeted system input"),
                    },
                },
                WithMetadata("system", new()
                {
                    ScheduleNexusOperation = new()
                    {
                        Seq = 4,
                        Endpoint = SystemNexusPayloads.TemporalSystemEndpoint,
                        Service = "temporal.api.workflowservice.v1.WorkflowService",
                        Operation = "SignalWithStartWorkflowExecution",
                        Input = DataPayload("system input"),
                    },
                }),
            },
            instance: instance);

        Assert.Equal(
            new IStorageDriverTargetInfo.Nexus("endpoint", "service", "operation"),
            targets["endpoint input"]);
        Assert.Equal(
            new IStorageDriverTargetInfo.Nexus(null, "service", "operation"),
            targets["no endpoint input"]);
        Assert.Equal(CurrentWorkflow, targets["untargeted system input"]);
        Assert.Equal(destination, targets["system input"]);
        Assert.Equal(CurrentWorkflow, targets["system summary"]);
        Assert.Equal(CurrentWorkflow, targets["system event group label"]);
    }

    // The parent shows that the Nexus caller still takes the result of a workflow it started.
    [Fact]
    public async Task StoreCompletionPayloads_TargetsTheNexusCallerWithANexusStartedWorkflowsResult()
    {
        var instance = new NexusContextInstance
        {
            NexusSerializationContext = new("endpoint", "service", "operation"),
        };
        var targets = await StoreCompletionTargetsAsync(
            new WorkflowCommand[]
            {
                new() { CompleteWorkflowExecution = new() { Result = DataPayload("result") } },
                new()
                {
                    FailWorkflowExecution = new()
                    {
                        Failure = new() { EncodedAttributes = DataPayload("failure") },
                    },
                },
                new()
                {
                    CancelWorkflowExecution = new()
                    {
                        Details = new() { Payloads_ = { DataPayload("cancel details") } },
                    },
                },
            },
            new WorkflowInfo.ParentInfo("parent-ns", "parent-run", "parent-wf"),
            instance);

        var nexus = new IStorageDriverTargetInfo.Nexus("endpoint", "service", "operation");
        Assert.Equal(nexus, targets["result"]);
        Assert.Equal(nexus, targets["failure"]);
        Assert.Equal(CurrentWorkflow, targets["cancel details"]);
    }

    [Fact]
    public async Task StoreCompletionPayloads_TargetsTheNexusCallerWithTheOutcomeOfItsUpdate()
    {
        var instance = new NexusContextInstance();
        instance.UpdateNexusContexts["nexus-completed"] = new("endpoint", "service", "operation");
        instance.UpdateNexusContexts["nexus-rejected"] = new("endpoint", "service", "operation");
        var targets = await StoreCompletionTargetsAsync(
            new WorkflowCommand[]
            {
                new()
                {
                    UpdateResponse = new()
                    {
                        ProtocolInstanceId = "nexus-completed",
                        Completed = DataPayload("nexus completed"),
                    },
                },
                new()
                {
                    UpdateResponse = new()
                    {
                        ProtocolInstanceId = "nexus-rejected",
                        Rejected = new() { EncodedAttributes = DataPayload("nexus rejected") },
                    },
                },
                new()
                {
                    UpdateResponse = new()
                    {
                        ProtocolInstanceId = "client",
                        Completed = DataPayload("client completed"),
                    },
                },
            },
            instance: instance);

        var nexus = new IStorageDriverTargetInfo.Nexus("endpoint", "service", "operation");
        Assert.Equal(nexus, targets["nexus completed"]);
        Assert.Equal(nexus, targets["nexus rejected"]);
        Assert.Equal(CurrentWorkflow, targets["client completed"]);
    }

    private static Payload DataPayload(string data) => new() { Data = ByteString.CopyFromUtf8(data) };

    private static WorkflowCommand WithMetadata(string name, WorkflowCommand command)
    {
        command.UserMetadata = new() { Summary = DataPayload($"{name} summary") };
        command.EventGroupMarkers.Add(new Api.Sdk.V1.EventGroupMarker
        {
            Label = new() { Id = name, Label_ = DataPayload($"{name} event group label") },
        });
        return command;
    }

    private static async Task<IDictionary<string, IStorageDriverTargetInfo?>> StoreCompletionTargetsAsync(
        IEnumerable<WorkflowCommand> commands,
        WorkflowInfo.ParentInfo? parent = null,
        IWorkflowInstance? instance = null)
    {
        // Every store is released as soon as it starts, so the driver only records.
        var driver = new HoldUntilConcurrentDriver(1);
        var comp = new Bridge.Api.WorkflowCompletion.WorkflowActivationCompletion
        {
            RunId = "run",
            Successful = new() { Commands = { commands } },
        };
        await WorkflowWorker.StoreCompletionPayloadsAsync(
            ExternalStorageRunner.Create(
                new ExternalStorage(driver) { PayloadSizeThreshold = 1 }, "ns", payloadCache: null),
            comp,
            CurrentWorkflow,
            parent,
            instance,
            codecContext: null,
            new StorageOperationMetricsBuilder()).WaitAsync(TimeSpan.FromSeconds(10));
        return new Dictionary<string, IStorageDriverTargetInfo?>(driver.Targets);
    }

    // Builds a command with the given variant selected. The oneof property shares the variant's
    // name, and setting it selects the variant.
    private static WorkflowCommand CommandWithVariant(WorkflowCommand.VariantOneofCase variant)
    {
        var property = typeof(WorkflowCommand).GetProperty(variant.ToString())
            ?? throw new InvalidOperationException($"No property for command variant {variant}");
        var message = Activator.CreateInstance(property.PropertyType)
            ?? throw new InvalidOperationException($"Could not build message for variant {variant}");
        var command = new WorkflowCommand();
        property.SetValue(command, message);
        return command;
    }

    // Builds a signal with the given target selected. The oneof property shares the target's name,
    // and setting it selects the target.
    private static SignalExternalWorkflowExecution SignalWithTarget(
        SignalExternalWorkflowExecution.TargetOneofCase target)
    {
        var property = typeof(SignalExternalWorkflowExecution).GetProperty(target.ToString())
            ?? throw new InvalidOperationException($"No property for signal target {target}");
        var value = property.PropertyType == typeof(string)
            ? "child"
            : Activator.CreateInstance(property.PropertyType)
                ?? throw new InvalidOperationException($"Could not build value for signal target {target}");
        var signal = new SignalExternalWorkflowExecution();
        property.SetValue(signal, value);
        return signal;
    }

    private static NexusOperationOptions OperationOptions() =>
        new($"op-{Guid.NewGuid()}") { ScheduleToCloseTimeout = TimeSpan.FromMinutes(1) };

    private static WorkflowOptions NewOptions(TemporalWorker worker) =>
        new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!);

    private static async Task<HistoryEvent> FirstEventAsync(
        WorkflowHandle handle, Func<HistoryEvent, bool> predicate)
    {
        await foreach (var evt in handle.FetchHistoryEventsAsync())
        {
            if (predicate(evt))
            {
                return evt;
            }
        }

        throw new InvalidOperationException("No matching history event found.");
    }

    [Workflow]
    public class SystemStorageTargetA
    {
        private readonly List<string> signals = new();

        [WorkflowRun]
        public async Task<IReadOnlyCollection<string>> RunAsync(string input)
        {
            await Workflow.WaitConditionAsync(() => signals.Count == 2);
            return new[] { input }.Concat(signals).ToArray();
        }

        [WorkflowSignal]
        public Task SignalAsync(string value)
        {
            signals.Add(value);
            return Task.CompletedTask;
        }
    }

    [Workflow]
    public class SystemStorageTargetB
    {
        private readonly List<string> signals = new();

        [WorkflowRun]
        public async Task<IReadOnlyCollection<string>> RunAsync(string input)
        {
            await Workflow.WaitConditionAsync(() => signals.Count == 2);
            return new[] { input }.Concat(signals).ToArray();
        }

        [WorkflowSignal]
        public Task SignalAsync(string value)
        {
            signals.Add(value);
            return Task.CompletedTask;
        }
    }

    [Workflow]
    public class SystemStorageCaller
    {
        [WorkflowRun]
        public async Task RunAsync(string[] ids)
        {
            for (var round = 0; round < 2; round++)
            {
                await Workflow.WhenAllAsync(new Task[]
                {
                    Workflow.SignalWithStartWorkflowAsync(
                        (SystemStorageTargetA wf) => wf.RunAsync("start-a"),
                        wf => wf.SignalAsync($"signal-a-{round}"),
                        new(ids[0])
                        {
                            TaskQueue = Workflow.Info.TaskQueue,
                            IdConflictPolicy = Api.Enums.V1.WorkflowIdConflictPolicy.UseExisting,
                        }),
                    Workflow.SignalWithStartWorkflowAsync(
                        (SystemStorageTargetB wf) => wf.RunAsync("start-b"),
                        wf => wf.SignalAsync($"signal-b-{round}"),
                        new(ids[1])
                        {
                            TaskQueue = Workflow.Info.TaskQueue,
                            IdConflictPolicy = Api.Enums.V1.WorkflowIdConflictPolicy.UseExisting,
                        }),
                });
            }
        }
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresLocalServer,
        "Requires System Nexus signal-with-start dynamic configuration.")]
    public async Task SystemNexus_ConcurrentDestinations_SelectTheirOwnStorageDriversAndReplay()
    {
        var ids = new[] { $"workflow-{Guid.NewGuid()}", $"workflow-{Guid.NewGuid()}" };
        var drivers = new[] { new TargetCapturingDriver("a"), new TargetCapturingDriver("b") };
        var selections = new ConcurrentQueue<StorageDriverSelectContext>();
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = DataConverter.Default with
        {
            ExternalStorage = new ExternalStorage(
                drivers,
                (context, payload) =>
                {
                    selections.Enqueue(context);
                    return context.Target is IStorageDriverTargetInfo.Workflow target ?
                        target.WorkflowId == ids[0] ? drivers[0] :
                        target.WorkflowId == ids[1] ? drivers[1] : null : null;
                })
            {
                PayloadSizeThreshold = 1,
            },
        };
        var client = new TemporalClient(Client.Connection, options);
        var workerOptions = new TemporalWorkerOptions($"tq-{Guid.NewGuid()}")
            .AddWorkflow<SystemStorageTargetA>()
            .AddWorkflow<SystemStorageTargetB>();
        await ExecuteWorkerAsync<SystemStorageCaller>(
            client,
            async worker =>
            {
                var caller = await client.StartWorkflowAsync(
                    (SystemStorageCaller wf) => wf.RunAsync(ids),
                    new(id: $"workflow-{Guid.NewGuid()}", taskQueue: worker.Options.TaskQueue!));
                await caller.GetResultAsync();
                var a = client.GetWorkflowHandle<SystemStorageTargetA, IReadOnlyCollection<string>>(ids[0]);
                var b = client.GetWorkflowHandle<SystemStorageTargetB, IReadOnlyCollection<string>>(ids[1]);
                Assert.Equal(new[] { "start-a", "signal-a-0", "signal-a-1" }, await a.GetResultAsync());
                Assert.Equal(new[] { "start-b", "signal-b-0", "signal-b-1" }, await b.GetResultAsync());
                for (var index = 0; index < drivers.Length; index++)
                {
                    var targets = drivers[index].RecordedTargets;
                    Assert.NotEmpty(targets);
                    Assert.All(targets, target =>
                    {
                        var workflow = Assert.IsType<IStorageDriverTargetInfo.Workflow>(target);
                        Assert.Equal(client.Options.Namespace, workflow.Namespace);
                        Assert.Equal(ids[index], workflow.WorkflowId);
                        Assert.Equal(index == 0 ? "SystemStorageTargetA" : "SystemStorageTargetB", workflow.WorkflowType);
                    });
                    Assert.Contains(targets, target => target is IStorageDriverTargetInfo.Workflow { RunId: null });
                    Assert.All(drivers[index].RecordedNamespaces, ns => Assert.Equal(client.Options.Namespace, ns));
                    Assert.True(drivers[index].RetrieveCount > 0);
                }
                Assert.All(selections, context => Assert.Equal(client.Options.Namespace, context.Namespace));
                var replayer = new WorkflowReplayer(
                    new WorkflowReplayerOptions
                    {
                        DataConverter = client.Options.DataConverter,
                        Namespace = client.Options.Namespace,
                    }.AddWorkflow<SystemStorageCaller>()
                        .AddWorkflow<SystemStorageTargetA>()
                        .AddWorkflow<SystemStorageTargetB>());
                foreach (var id in new[] { caller.Id }.Concat(ids))
                {
                    var replay = await replayer.ReplayWorkflowAsync(
                        await client.GetWorkflowHandle(id).FetchHistoryAsync());
                    Assert.Null(replay.ReplayFailure);
                }
            },
            workerOptions);
    }

    private (TemporalClient Client, TargetCapturingDriver Driver) ClientWithCapture()
    {
        var driver = new TargetCapturingDriver();
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = DataConverter.Default with
        {
            ExternalStorage = new ExternalStorage(driver) { PayloadSizeThreshold = 1 },
        };
        return (new TemporalClient(Client.Connection, options), driver);
    }

    private async Task RunNexusAsync(
        Func<TemporalClient, TargetCapturingDriver, string, string, Task> test)
    {
        var (client, driver) = ClientWithCapture();
        var taskQueue = $"tq-{Guid.NewGuid()}";
        var endpoint = $"nexus-endpoint-{taskQueue}";
        await Env.TestEnv.CreateNexusEndpointAsync(endpoint, taskQueue);
        var options = new TemporalWorkerOptions(taskQueue)
            .AddNexusService(new TargetNexusServiceHandler())
            .AddWorkflow<TargetNexusCallerWorkflow>()
            .AddWorkflow<TargetResultWorkflow>()
            .AddWorkflow<TargetUpdateWorkflow>()
            .AddActivity(NexusActivity);
        options.Interceptors ??= new[] { new XunitExceptionInterceptor() };
        using var worker = new TemporalWorker(client, options);
        await worker.ExecuteAsync(() => test(client, driver, endpoint, taskQueue));
    }

    private async Task ExecuteWorkerAsync<TWorkflow>(
        ITemporalClient client,
        Func<TemporalWorker, Task> action,
        TemporalWorkerOptions? options = null)
    {
        options ??= new();
        options.TaskQueue ??= $"tq-{Guid.NewGuid()}";
        options.AddWorkflow<TWorkflow>();
        options.Interceptors ??= new[] { new XunitExceptionInterceptor() };
        using var worker = new TemporalWorker(client, options);
        await worker.ExecuteAsync(() => action(worker));
    }

    // Runs a workflow whose activity parks for async completion, then hands the complete callback
    // the activity's identity plus the result string to complete it with, and asserts the result
    // round-trips back as the workflow result.
    private async Task RunParkedActivityAsync(
        TemporalClient client,
        Func<(string WorkflowId, string RunId, string ActivityId, byte[] TaskToken), string, Task>
            complete)
    {
        const string result = "completed: hi";
        var reached =
            new TaskCompletionSource<(string, string, string, byte[])>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        [Activity("Park")]
        string Park(string input)
        {
            var info = ActivityExecutionContext.Current.Info;
            reached.SetResult(
                (info.WorkflowId!, info.WorkflowRunId!, info.ActivityId, info.TaskToken));
            throw new CompleteAsyncException();
        }

        var taskQueue = $"tq-{Guid.NewGuid()}";
        var options = new TemporalWorkerOptions(taskQueue)
            .AddWorkflow<ParkWorkflow>()
            .AddActivity(Park);
        options.Interceptors ??= new[] { new XunitExceptionInterceptor() };
        using var worker = new TemporalWorker(client, options);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await client.StartWorkflowAsync(
                (ParkWorkflow wf) => wf.RunAsync("hi"),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue));
            var reference = await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await complete(reference, result);
            Assert.Equal(result, await handle.GetResultAsync());
        });
    }

    private sealed class TargetCapturingDriver : IStorageDriver
    {
        // Worker and client reach this concurrently, so all collections are thread-safe. Targets
        // are recorded both per claim key (to map a reference read from history back to its target)
        // and in store order (to inspect what a specific call, e.g. an async completion, offloaded).
        private readonly ConcurrentDictionary<string, Payload> stored = new();
        private readonly ConcurrentDictionary<string, IStorageDriverTargetInfo?> targets = new();
        private readonly ConcurrentQueue<IStorageDriverTargetInfo?> recorded = new();
        private readonly ConcurrentQueue<string?> recordedNamespaces = new();
        private int retrieveCount;

        public TargetCapturingDriver(string name = "mem") => Name = name;

        public string Name { get; }

        public string Type => "test.inmemory";

        public IStorageDriverTargetInfo?[] RecordedTargets => recorded.ToArray();

        public string?[] RecordedNamespaces => recordedNamespaces.ToArray();

        public int RetrieveCount => Volatile.Read(ref retrieveCount);

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken)
        {
            var claims = new List<StorageDriverClaim>();
            foreach (var payload in payloads)
            {
                var key = Guid.NewGuid().ToString();
                stored[key] = payload;
                targets[key] = context.Target;
                recorded.Enqueue(context.Target);
                recordedNamespaces.Enqueue(context.Namespace);
                claims.Add(new StorageDriverClaim(new Dictionary<string, string> { ["key"] = key }));
            }

            return Task.FromResult<IReadOnlyCollection<StorageDriverClaim>>(claims);
        }

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref retrieveCount);
            return Task.FromResult<IReadOnlyCollection<Payload>>(
                claims.Select(c => stored[c.ClaimData["key"]]).ToList());
        }

        // The target recorded when the given reference payload was offloaded.
        public IStorageDriverTargetInfo? TargetFor(Payload reference) =>
            TargetFor(ExternalStorageReferences.ParseReference(reference));

        // The target recorded for the single reference inside the given payloads.
        public IStorageDriverTargetInfo? TargetFor(Payloads references) =>
            TargetFor(Assert.Single(references.Payloads_));

        private IStorageDriverTargetInfo? TargetFor(Api.Sdk.V1.ExternalStorageReference reference) =>
            targets[reference.ClaimData["key"]];
    }

    // Supplies the Nexus contexts and targets a running workflow knows, which is all that storing
    // reads.
    private sealed class NexusContextInstance : IWorkflowInstance
    {
        public Dictionary<string, ISerializationContext.Nexus> UpdateNexusContexts { get; } = new();

        public Dictionary<uint, IStorageDriverTargetInfo> PendingNexusStorageTargets { get; } = new();

        public WorkflowInfo Info => throw new NotSupportedException();

        public ISerializationContext.Nexus? NexusSerializationContext { get; init; }

        public ISerializationContext.Activity? GetPendingActivitySerializationContext(uint seq) =>
            throw new NotSupportedException();

        public ISerializationContext.Workflow? GetPendingChildSerializationContext(uint seq) =>
            throw new NotSupportedException();

        public ISerializationContext.Workflow? GetPendingExternalCancelSerializationContext(uint seq) =>
            throw new NotSupportedException();

        public ISerializationContext.Workflow? GetPendingExternalSignalSerializationContext(uint seq) =>
            throw new NotSupportedException();

        public ISerializationContext? GetPendingNexusOperationSerializationContext(uint seq) =>
            throw new NotSupportedException();

        public ISerializationContext.Nexus? GetUpdateNexusSerializationContext(
            string protocolInstanceId) =>
            UpdateNexusContexts.TryGetValue(protocolInstanceId, out var context) ? context : null;

        public IStorageDriverTargetInfo? GetPendingNexusOperationStorageTarget(uint seq) =>
            PendingNexusStorageTargets.TryGetValue(seq, out var target) ? target : null;

        public Bridge.Api.WorkflowCompletion.WorkflowActivationCompletion Activate(
            Bridge.Api.WorkflowActivation.WorkflowActivation activation) =>
            throw new NotSupportedException();
    }

    // Records each stored payload's target by its data, and holds every store until the given
    // number of stores are in flight together.
    private sealed class HoldUntilConcurrentDriver : IStorageDriver
    {
        private readonly TaskCompletionSource released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int remaining;

        public HoldUntilConcurrentDriver(int concurrent) => remaining = concurrent;

        public string Name => "mem";

        public string Type => "test.holduntilconcurrent";

        public ConcurrentDictionary<string, IStorageDriverTargetInfo?> Targets { get; } = new();

        public async Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken)
        {
            foreach (var payload in payloads)
            {
                Targets[payload.Data.ToStringUtf8()] = context.Target;
            }

            if (Interlocked.Decrement(ref remaining) == 0)
            {
                released.TrySetResult();
            }

            await released.Task.ConfigureAwait(false);
            return payloads
                .Select(_ => new StorageDriverClaim(new Dictionary<string, string>()))
                .ToList();
        }

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
