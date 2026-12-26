namespace Temporalio.Tests.Worker;

using System.Collections.Concurrent;
using Google.Protobuf;
using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Activities;
using Temporalio.Api.Common.V1;
using Temporalio.Api.History.V1;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Tests.Converters;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;
using History = Temporalio.Tests.History;

public class ExternalStorageEndToEndTests : WorkflowEnvironmentTestBase
{
    public ExternalStorageEndToEndTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [Workflow]
    public class ResultWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input) => $"result: {input}";
    }

    [Workflow]
    public class ActivityWorkflow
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
    public class SignalQueryWorkflow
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

        [WorkflowQuery]
        public string Echo(string input) => $"query: {input}";
    }

    [Workflow]
    public class HeadersWorkflow
    {
        private bool finished;

        [WorkflowRun]
        public Task RunAsync() => Workflow.WaitConditionAsync(() => finished);

        [WorkflowSignal]
        public async Task FinishAsync() => finished = true;

        [WorkflowQuery]
        public string Query() => "query";

        [WorkflowUpdate]
        public async Task<string> UpdateAsync() => "update";
    }

    [Workflow]
    public class EncodedReferencesWorkflow
    {
        private string? signaled;

        [WorkflowRun]
        public async Task<string> RunAsync(string input)
        {
            await Workflow.WaitConditionAsync(() => signaled != null);
            var activity = await Workflow.ExecuteActivityAsync(
                () => ActivityWorkflow.Echo(input),
                new() { StartToCloseTimeout = TimeSpan.FromSeconds(10) });
            var child = await Workflow.ExecuteChildWorkflowAsync(
                (ChildWorkflow wf) => wf.RunAsync(signaled!));
            return $"{activity}, {child}";
        }

        [WorkflowSignal]
        public async Task SubmitAsync(string value) => signaled = value;
    }

    [Workflow]
    public class ContextKeyedWorkflow
    {
        private string? started;
        private bool finished;

        [WorkflowRun]
        public async Task<string> RunAsync(string externalId, string endpoint)
        {
            var activity = await Workflow.ExecuteActivityAsync(
                () => ActivityWorkflow.Echo("hi"),
                new() { StartToCloseTimeout = TimeSpan.FromSeconds(10) });
            var local = await Workflow.ExecuteLocalActivityAsync(
                () => ActivityWorkflow.Echo("local"),
                new() { StartToCloseTimeout = TimeSpan.FromSeconds(10) });
            var child = await Workflow.StartChildWorkflowAsync(
                (SignaledWorkflow wf) => wf.RunAsync());
            await child.SignalAsync(wf => wf.SubmitAsync("child"));
            var childResult = await child.GetResultAsync();
            await Workflow.GetExternalWorkflowHandle<SignaledWorkflow>(externalId)
                .SignalAsync(wf => wf.SubmitAsync("external"));
            var nexus = await Workflow.CreateNexusWorkflowClient<IEchoService>(endpoint)
                .ExecuteNexusOperationAsync(svc => svc.Echo("hi"));
            await Workflow.WaitConditionAsync(() => finished);
            return string.Join(", ", started, activity, local, childResult, nexus);
        }

        [WorkflowSignal]
        public async Task StartAsync(string value) => started = value;

        [WorkflowSignal]
        public async Task FinishAsync() => finished = true;

        [WorkflowQuery]
        public string Query(string input) => $"query: {input}";

        [WorkflowUpdate]
        public async Task<string> UpdateAsync(string input) => $"update: {input}";
    }

    [Workflow]
    public class SignaledWorkflow
    {
        private string? signaled;
        private bool updated;

        [WorkflowRun]
        public async Task<string> RunAsync(bool continueAfterUpdate = false)
        {
            if (continueAfterUpdate)
            {
                await Workflow.WaitConditionAsync(() => updated);
                throw Workflow.CreateContinueAsNewException((SignaledWorkflow wf) => wf.RunAsync(false));
            }
            await Workflow.WaitConditionAsync(() => signaled != null);
            return signaled!;
        }

        [WorkflowSignal]
        public async Task SubmitAsync(string value) => signaled = value;

        [WorkflowUpdate]
        public async Task<string> UpdateAsync(string input)
        {
            updated = true;
            return $"update: {input}";
        }
    }

    [Workflow]
    public class ChildWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input) => $"child: {input}";
    }

    [Workflow]
    public class ParentWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input) =>
            await Workflow.ExecuteChildWorkflowAsync((ChildWorkflow wf) => wf.RunAsync(input));
    }

    [Workflow]
    public class ContinueWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input)
        {
            if (Workflow.Info.ContinuedRunId != null)
            {
                return $"continued: {input}";
            }

            throw Workflow.CreateContinueAsNewException((ContinueWorkflow wf) => wf.RunAsync(input));
        }
    }

    [Workflow]
    public class FailureWorkflow
    {
        [WorkflowRun]
        public Task RunAsync(string detail) =>
            throw new ApplicationFailureException(
                "boom", errorType: "MyError", details: new object?[] { detail });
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
                throw new CanceledFailureException("Canceled", new object?[] { detail });
            }
        }
    }

    [NexusService]
    public interface IEchoService
    {
        [NexusOperation]
        string Echo(string input);
    }

    [NexusServiceHandler(typeof(IEchoService))]
    public class EchoService
    {
        [NexusOperationHandler]
        public IOperationHandler<string, string> Echo() =>
            OperationHandler.Sync<string, string>((context, input) => $"nexus: {input}");
    }

    [Workflow]
    public class NexusCallerWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string endpoint, string input) =>
            await Workflow.CreateNexusWorkflowClient<IEchoService>(endpoint)
                .ExecuteNexusOperationAsync(svc => svc.Echo(input));
    }

    public static WorkflowReplayer CreateCompletionStorageHistoryReplayer() =>
        new(new WorkflowReplayerOptions
        {
            Interceptors = new[] { new XunitExceptionInterceptor() },
            DataConverter = DataConverter.Default with
            {
                ExternalStorage = new ExternalStorage(new InMemoryStorageDriver("mem"))
                {
                    PayloadSizeThreshold = 1,
                },
            },
        }.AddWorkflow<ResultWorkflow>());

    public static WorkflowReplayer CreateDefaultStorageHistoryReplayer() =>
        new(new WorkflowReplayerOptions
        {
            Interceptors = new[] { new XunitExceptionInterceptor() },
            DataConverter = DataConverter.Default with
            {
                ExternalStorage = new ExternalStorage(new InMemoryStorageDriver("mem"))
                {
                    PayloadSizeThreshold = 1,
                },
            },
        }.AddWorkflow<ResultWorkflow>().
            AddWorkflow<ActivityWorkflow>().
            AddWorkflow<SignalQueryWorkflow>().
            AddWorkflow<ContinueWorkflow>().
            AddWorkflow<FailureWorkflow>().
            AddWorkflow<CancelWithDetailsWorkflow>().
            AddWorkflow<ParentWorkflow>().
            AddWorkflow<ChildWorkflow>().
            AddWorkflow<NexusCallerWorkflow>());

    [History.HistoryFact(nameof(CreateCompletionStorageHistoryReplayer))]
    public async Task CompletionResult_IsOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<ResultWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (ResultWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
            Assert.Equal("result: hi", await handle.GetResultAsync());

            var completed = await FirstEventAsync(
                handle, e => e.WorkflowExecutionCompletedEventAttributes != null);
            AssertReference(completed.WorkflowExecutionCompletedEventAttributes.Result);
        });
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ActivityArgsAndResult_AreOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<ActivityWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (ActivityWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("activity: hi", await handle.GetResultAsync());

                // The arg is offloaded on the scheduling completion; the result on the activity side.
                var scheduled = await FirstEventAsync(
                    handle, e => e.ActivityTaskScheduledEventAttributes != null);
                AssertReference(scheduled.ActivityTaskScheduledEventAttributes.Input);
                var completed = await FirstEventAsync(
                    handle, e => e.ActivityTaskCompletedEventAttributes != null);
                AssertReference(completed.ActivityTaskCompletedEventAttributes.Result);
            },
            new TemporalWorkerOptions().AddActivity(ActivityWorkflow.Echo));
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task SignalAndQuery_ArgsAndResultsRoundTrip()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<SignalQueryWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (SignalQueryWorkflow wf) => wf.RunAsync(), NewOptions(worker));

            // The query arg is retrieved inbound and its result round-trips back.
            Assert.Equal("query: q", await handle.QueryAsync(wf => wf.Echo("q")));

            await handle.SignalAsync(wf => wf.SubmitAsync("signaled"));
            Assert.Equal("signaled", await handle.GetResultAsync());

            var signaled = await FirstEventAsync(
                handle, e => e.WorkflowExecutionSignaledEventAttributes != null);
            AssertReference(signaled.WorkflowExecutionSignaledEventAttributes.Input);
        });
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ChildWorkflowArgsAndResult_RoundTrip()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<ParentWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (ParentWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                Assert.Equal("child: hi", await handle.GetResultAsync());

                var initiated = await FirstEventAsync(
                    handle, e => e.StartChildWorkflowExecutionInitiatedEventAttributes != null);
                AssertReference(initiated.StartChildWorkflowExecutionInitiatedEventAttributes.Input);
            },
            new TemporalWorkerOptions().AddWorkflow<ChildWorkflow>());
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ContinueAsNewArg_IsOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<ContinueWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (ContinueWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
            Assert.Equal("continued: hi", await handle.GetResultAsync());

            var firstRun = handle with { RunId = handle.FirstExecutionRunId };
            var continued = await FirstEventAsync(
                firstRun, e => e.WorkflowExecutionContinuedAsNewEventAttributes != null);
            AssertReference(continued.WorkflowExecutionContinuedAsNewEventAttributes.Input);
        });
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task FailureDetail_IsOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<FailureWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (FailureWorkflow wf) => wf.RunAsync("detail"), NewOptions(worker));

            var exception = await Assert.ThrowsAsync<WorkflowFailedException>(
                () => handle.GetResultAsync());
            var application = Assert.IsType<ApplicationFailureException>(exception.InnerException);
            Assert.Equal("detail", application.Details.ElementAt<string>(0));

            var failed = await FirstEventAsync(
                handle, e => e.WorkflowExecutionFailedEventAttributes != null);
            AssertReference(
                failed.WorkflowExecutionFailedEventAttributes.Failure.ApplicationFailureInfo.Details);
        });
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task TerminationDetail_IsOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        var handle = await client.StartWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hi"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}"));
        await handle.TerminateAsync("reason", new() { Details = new object[] { "detail" } });

        var terminated = await FirstEventAsync(
            handle, e => e.WorkflowExecutionTerminatedEventAttributes != null);
        AssertReference(terminated.WorkflowExecutionTerminatedEventAttributes.Details);

        var exception = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => handle.GetResultAsync());
        var failure = Assert.IsType<TerminatedFailureException>(exception.InnerException);
        Assert.Equal("detail", failure.Details?.ElementAt<string>(0));
    }

    [Fact]
    public async Task TerminationDetail_EncodedReference_IsDecodedAndRetrieved()
    {
        var driver = new InMemoryStorageDriver("mem");
        var client = ClientWith(CodecConverter(driver));
        var handle = await client.StartWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hi"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}"));
        await handle.TerminateAsync("reason", new() { Details = new object[] { "detail" } });

        var terminated = await FirstEventAsync(
            handle, e => e.WorkflowExecutionTerminatedEventAttributes != null);
        AssertEncodedReference(terminated.WorkflowExecutionTerminatedEventAttributes.Details);

        var exception = await Assert.ThrowsAsync<WorkflowFailedException>(
            () => handle.GetResultAsync());
        var failure = Assert.IsType<TerminatedFailureException>(exception.InnerException);
        Assert.Equal("detail", failure.Details?.ElementAt<string>(0));
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task CancellationDetail_IsOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        await ExecuteWorkerAsync<CancelWithDetailsWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (CancelWithDetailsWorkflow wf) => wf.RunAsync("detail"), NewOptions(worker));
            await handle.CancelAsync();

            var exception = await Assert.ThrowsAsync<WorkflowFailedException>(
                () => handle.GetResultAsync());
            var failure = Assert.IsType<CanceledFailureException>(exception.InnerException);
            Assert.Equal("detail", failure.Details.ElementAt<string>(0));

            var canceled = await FirstEventAsync(
                handle, e => e.WorkflowExecutionCanceledEventAttributes != null);
            AssertReference(canceled.WorkflowExecutionCanceledEventAttributes.Details);
        });
    }

    [Fact]
    public async Task CancellationDetail_EncodedReference_IsDecodedAndRetrieved()
    {
        var driver = new InMemoryStorageDriver("mem");
        var client = ClientWith(CodecConverter(driver));
        await ExecuteWorkerAsync<CancelWithDetailsWorkflow>(client, async worker =>
        {
            var handle = await client.StartWorkflowAsync(
                (CancelWithDetailsWorkflow wf) => wf.RunAsync("detail"), NewOptions(worker));
            await handle.CancelAsync();

            var exception = await Assert.ThrowsAsync<WorkflowFailedException>(
                () => handle.GetResultAsync());
            var failure = Assert.IsType<CanceledFailureException>(exception.InnerException);
            Assert.Equal("detail", failure.Details.ElementAt<string>(0));

            var canceled = await FirstEventAsync(
                handle, e => e.WorkflowExecutionCanceledEventAttributes != null);
            AssertEncodedReference(canceled.WorkflowExecutionCanceledEventAttributes.Details);
        });
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    [CloudTestExclusion(
        CloudTestExclusionReason.NeedsCloudAdaptation,
        "Requires Cloud Nexus endpoint setup and cleanup.")]
    public async Task NexusOperationArgAndResult_AreOffloadedAndRetrieved()
    {
        var client = ClientWithExternalStorage();
        var taskQueue = $"tq-{Guid.NewGuid()}";
        var endpoint = $"nexus-endpoint-{taskQueue}";
        await Env.TestEnv.CreateNexusEndpointAsync(endpoint, taskQueue);

        var options = new TemporalWorkerOptions(taskQueue)
            .AddNexusService(new EchoService())
            .AddWorkflow<NexusCallerWorkflow>();
        options.Interceptors ??= new[] { new XunitExceptionInterceptor() };
        using var worker = new TemporalWorker(client, options);
        await worker.ExecuteAsync(async () =>
        {
            var handle = await client.StartWorkflowAsync(
                (NexusCallerWorkflow wf) => wf.RunAsync(endpoint, "hi"),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue));
            Assert.Equal("nexus: hi", await handle.GetResultAsync());

            // The arg is offloaded on the caller's completion; the result on the handler side.
            var scheduled = await FirstEventAsync(
                handle, e => e.NexusOperationScheduledEventAttributes != null);
            AssertReference(scheduled.NexusOperationScheduledEventAttributes.Input);
            var completed = await FirstEventAsync(
                handle, e => e.NexusOperationCompletedEventAttributes != null);
            AssertReference(completed.NexusOperationCompletedEventAttributes.Result);
        });
    }

    [Activity]
    public static Task<string> StandaloneEcho(string input) => Task.FromResult($"standalone: {input}");

    // The client writes the arg as an encoded reference and the worker writes the result as one,
    // and each side reads the other's.
    [Fact]
    public async Task StandaloneActivity_EncodedReferences_RoundTrip()
    {
        var driver = new InMemoryStorageDriver("mem");
        var client = ClientWith(CodecConverter(driver));
        await ExecuteWorkerAsync<ResultWorkflow>(
            client,
            async worker =>
            {
                var result = await client.ExecuteActivityAsync(
                    () => StandaloneEcho("hi"),
                    new($"act-{Guid.NewGuid()}", worker.Options.TaskQueue!)
                    {
                        ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                    });
                Assert.Equal("standalone: hi", result);
            },
            new TemporalWorkerOptions().AddActivity(StandaloneEcho));
        Assert.Equal(2, driver.StoreCount);
    }

    // Plain references are what histories written before references were encoded hold, and must
    // still resolve without the codec ever seeing one.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workflow_References_RoundTripAndReplay(bool plainReferences)
    {
        var driver = new InMemoryStorageDriver("mem");
        var codec = new ReferenceCountingCodec();
        var client = ClientWith(CodecConverter(driver, plainReferences, codec));
        await ExecuteWorkerAsync<EncodedReferencesWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (EncodedReferencesWorkflow wf) => wf.RunAsync("hi"), NewOptions(worker));
                await handle.SignalAsync(wf => wf.SubmitAsync("signaled"));
                // A worker that can't read a reference fails the task and retries it rather than
                // failing the workflow, so this would otherwise wait forever.
                Assert.Equal(
                    "activity: hi, child: signaled",
                    await handle.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30)));

                void AssertWritten(Payloads payloads)
                {
                    var payload = Assert.Single(payloads.Payloads_);
                    if (plainReferences)
                    {
                        AssertReference(payload);
                        Assert.False(ExternalStorageReferences.IsMarked(payload));
                    }
                    else
                    {
                        AssertEncodedReference(payload);
                    }
                }

                // Written by the client, the workflow worker and the activity worker in turn.
                AssertWritten((await FirstEventAsync(
                    handle, e => e.WorkflowExecutionStartedEventAttributes != null))
                    .WorkflowExecutionStartedEventAttributes.Input);
                AssertWritten((await FirstEventAsync(
                    handle, e => e.WorkflowExecutionSignaledEventAttributes != null))
                    .WorkflowExecutionSignaledEventAttributes.Input);
                AssertWritten((await FirstEventAsync(
                    handle, e => e.ActivityTaskScheduledEventAttributes != null))
                    .ActivityTaskScheduledEventAttributes.Input);
                AssertWritten((await FirstEventAsync(
                    handle, e => e.ActivityTaskCompletedEventAttributes != null))
                    .ActivityTaskCompletedEventAttributes.Result);
                AssertWritten((await FirstEventAsync(
                    handle, e => e.StartChildWorkflowExecutionInitiatedEventAttributes != null))
                    .StartChildWorkflowExecutionInitiatedEventAttributes.Input);
                AssertWritten((await FirstEventAsync(
                    handle, e => e.WorkflowExecutionCompletedEventAttributes != null))
                    .WorkflowExecutionCompletedEventAttributes.Result);

                // A worker that writes the other kind of reference, as during a rollout, replays
                // the history.
                var replay = await new WorkflowReplayer(
                    new WorkflowReplayerOptions
                    {
                        DataConverter = CodecConverter(driver, !plainReferences, codec),
                    }.AddWorkflow<EncodedReferencesWorkflow>())
                    .ReplayWorkflowAsync(await handle.FetchHistoryAsync());
                Assert.Null(replay.ReplayFailure);
                Assert.Equal(!plainReferences, codec.DecodedReferences > 0);
            },
            new TemporalWorkerOptions()
                .AddActivity(ActivityWorkflow.Echo)
                .AddWorkflow<ChildWorkflow>());
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ClientStartInput_IsOffloadedByClient()
    {
        var client = ClientWithExternalStorage();

        // No worker polls this task queue, so only the client could have offloaded the input.
        var handle = await client.StartWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hi"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}"));

        // No worker will complete this, so terminate it even if an assertion fails.
        try
        {
            var started = await FirstEventAsync(
                handle, e => e.WorkflowExecutionStartedEventAttributes != null);
            AssertReference(started.WorkflowExecutionStartedEventAttributes.Input);
        }
        finally
        {
            await handle.TerminateAsync();
        }
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ClientSignalInput_IsOffloadedByClient()
    {
        var client = ClientWithExternalStorage();
        var handle = await client.StartWorkflowAsync(
            (SignalQueryWorkflow wf) => wf.RunAsync(),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}"));

        try
        {
            await handle.SignalAsync(wf => wf.SubmitAsync("signaled"));

            var signaled = await FirstEventAsync(
                handle, e => e.WorkflowExecutionSignaledEventAttributes != null);
            AssertReference(signaled.WorkflowExecutionSignaledEventAttributes.Input);
        }
        finally
        {
            await handle.TerminateAsync();
        }
    }

    [Fact]
    public async Task ClientHeaders_AreStoredAsEncodedReferencesAndRead()
    {
        var driver = new InMemoryStorageDriver("mem");
        var converter = CodecConverter(driver);
        var inbound = new ConcurrentQueue<(string InOp, string OutOp)>();
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = converter;
        options.Interceptors = new[]
        {
            new HeaderCallbackInterceptor
            {
                OnOutbound = name => new Dictionary<string, Payload>
                {
                    ["operation"] = DataConverter.Default.PayloadConverter.ToPayload(name),
                },
                OnInbound = (name, headers) => inbound.Enqueue(
                    (name, DataConverter.Default.PayloadConverter.ToValue<string>(
                        headers!["operation"]))),
            },
        };
        var client = new TemporalClient(Client.Connection, options);

        await ExecuteWorkerAsync<HeadersWorkflow>(
            client,
            async worker =>
            {
                var handle = await client.StartWorkflowAsync(
                    (HeadersWorkflow wf) => wf.RunAsync(), NewOptions(worker));
                await handle.QueryAsync(wf => wf.Query());
                await handle.ExecuteUpdateAsync(wf => wf.UpdateAsync());
                await handle.SignalAsync(wf => wf.FinishAsync());
                await handle.GetResultAsync();
                await client.ExecuteActivityAsync(
                    () => StandaloneEcho("hi"),
                    new($"act-{Guid.NewGuid()}", worker.Options.TaskQueue!)
                    {
                        ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                    });

                var stored = await Task.WhenAll(
                    driver.Stored.Select(p => converter.ToValueAsync<string?>(p)));
                foreach (var operation in new[]
                {
                    "Client:StartWorkflow",
                    "Client:QueryWorkflow",
                    "Client:StartWorkflowUpdate",
                    "Client:SignalWorkflow",
                    "Client:StartActivity",
                })
                {
                    Assert.Contains(operation, stored);
                }

                AssertEncodedReference((await FirstEventAsync(
                    handle, e => e.WorkflowExecutionStartedEventAttributes != null))
                    .WorkflowExecutionStartedEventAttributes.Header.Fields["operation"]);
                AssertEncodedReference((await FirstEventAsync(
                    handle, e => e.WorkflowExecutionUpdateAcceptedEventAttributes != null))
                    .WorkflowExecutionUpdateAcceptedEventAttributes.AcceptedRequest.Input.Header
                    .Fields["operation"]);
                AssertEncodedReference((await FirstEventAsync(
                    handle, e => e.WorkflowExecutionSignaledEventAttributes != null))
                    .WorkflowExecutionSignaledEventAttributes.Header.Fields["operation"]);

                Assert.Contains(("Workflow:ExecuteWorkflow", "Client:StartWorkflow"), inbound);
                Assert.Contains(("Workflow:HandleQuery", "Client:QueryWorkflow"), inbound);
                Assert.Contains(("Workflow:HandleUpdate", "Client:StartWorkflowUpdate"), inbound);
                Assert.Contains(("Workflow:HandleSignal", "Client:SignalWorkflow"), inbound);
                Assert.Contains(("Activity:ExecuteActivity", "Client:StartActivity"), inbound);
            },
            new TemporalWorkerOptions().AddActivity(StandaloneEcho));
    }

    // Every payload, headers included, is stored, and its reference is encoded by a codec that
    // only decodes under the context it encoded with. Nothing is cached, so each workflow task
    // decodes every reference in the history again.
    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.NeedsCloudAdaptation,
        "Requires Cloud Nexus endpoint setup and cleanup.")]
    public async Task References_AreDecodedWithTheContextTheyWereEncodedWith()
    {
        var codec = new ContextKeyedCodec();
        var converter = DataConverter.Default with
        {
            PayloadCodec = codec,
            ExternalStorage = new ExternalStorage(new InMemoryStorageDriver("mem"))
            {
                PayloadSizeThreshold = 1,
            },
        };
        var inbound = new ConcurrentQueue<(string InOp, string? OutOp)>();
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = converter;
        options.Interceptors = new[]
        {
            new HeaderCallbackInterceptor
            {
                OnOutbound = name => new Dictionary<string, Payload>
                {
                    ["operation"] = DataConverter.Default.PayloadConverter.ToPayload(name),
                },
                OnInbound = (name, headers) => inbound.Enqueue(
                    (name, headers != null && headers.TryGetValue("operation", out var header) ?
                        DataConverter.Default.PayloadConverter.ToValue<string>(header) : null)),
            },
        };
        var client = new TemporalClient(Client.Connection, options);
        var taskQueue = $"tq-{Guid.NewGuid()}";
        var endpoint = $"nexus-endpoint-{taskQueue}";
        await Env.TestEnv.CreateNexusEndpointAsync(endpoint, taskQueue);

        await ExecuteWorkerAsync<ContextKeyedWorkflow>(
            client,
            async worker =>
            {
                try
                {
                    var externalStart = WithStartWorkflowOperation.Create(
                        (SignaledWorkflow wf) => wf.RunAsync(true),
                        new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)
                        {
                            IdConflictPolicy = Temporalio.Api.Enums.V1.WorkflowIdConflictPolicy.Fail,
                        });
                    Assert.Equal(
                        "update: with start",
                        await client.ExecuteUpdateWithStartWorkflowAsync(
                            (SignaledWorkflow wf) => wf.UpdateAsync("with start"),
                            new(externalStart)));
                    var external = await externalStart.GetHandleAsync();
                    // The workflow signals by ID, so the signal must find the continued run.
                    await Assert.ThrowsAsync<WorkflowContinuedAsNewException>(
                        () => external.GetResultAsync(followRuns: false));

                    var workflowOptions = new WorkflowOptions(
                        id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue);
                    workflowOptions.SignalWithStart(
                        (ContextKeyedWorkflow wf) => wf.StartAsync("started"));
                    var handle = await client.StartWorkflowAsync(
                        (ContextKeyedWorkflow wf) => wf.RunAsync(external.Id, endpoint),
                        workflowOptions);
                    Assert.Equal("query: q", await handle.QueryAsync(wf => wf.Query("q")));
                    Assert.Equal(
                        "update: u", await handle.ExecuteUpdateAsync(wf => wf.UpdateAsync("u")));
                    await handle.SignalAsync(wf => wf.FinishAsync());
                    // A reference decoded under the wrong context fails the task, which is
                    // retried rather than failing the workflow.
                    Assert.Equal(
                        "started, activity: hi, activity: local, child, nexus: hi",
                        await handle.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30)));
                    Assert.Equal(
                        "external",
                        await external.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30)));
                    Assert.Equal(
                        "standalone: hi",
                        await client.ExecuteActivityAsync(
                            () => StandaloneEcho("hi"),
                            new($"act-{Guid.NewGuid()}", taskQueue)
                            {
                                ScheduleToCloseTimeout = TimeSpan.FromMinutes(1),
                            }));

                    var started = (await FirstEventAsync(
                        handle, e => e.WorkflowExecutionStartedEventAttributes != null))
                        .WorkflowExecutionStartedEventAttributes.Header.Fields["operation"];
                    AssertEncodedReference(started);
                    Assert.Equal(
                        ContextKeyedCodec.Encoding, started.Metadata["encoding"].ToStringUtf8());

                    var replay = await new WorkflowReplayer(
                        new WorkflowReplayerOptions
                        {
                            DataConverter = converter,
                            Namespace = client.Options.Namespace,
                        }
                            .AddWorkflow<ContextKeyedWorkflow>()
                            .AddWorkflow<SignaledWorkflow>())
                        .ReplayWorkflowsAsync(new[]
                        {
                            await handle.FetchHistoryAsync(),
                            await (external with { RunId = external.FirstExecutionRunId })
                                .FetchHistoryAsync(),
                            await external.FetchHistoryAsync(),
                        });
                    Assert.All(replay, r => Assert.Null(r.ReplayFailure));
                }
                finally
                {
                    Assert.True(codec.Mismatches.Count == 0, string.Join("\n", codec.Mismatches));
                }

                Assert.Equal(
                    new HashSet<(string, string?)>
                    {
                        ("Workflow:ExecuteWorkflow", "Client:UpdateWithStart:StartWorkflow"),
                        ("Workflow:HandleUpdate", "Client:UpdateWithStart:Update"),
                        ("Workflow:ExecuteWorkflow", "Workflow:ContinueAsNew"),
                        ("Workflow:ExecuteWorkflow", "Client:StartWorkflow"),
                        ("Workflow:HandleSignal", "Client:StartWorkflow"),
                        ("Workflow:HandleQuery", "Client:QueryWorkflow"),
                        ("Workflow:HandleUpdate", "Client:StartWorkflowUpdate"),
                        ("Workflow:HandleSignal", "Client:SignalWorkflow"),
                        ("Activity:ExecuteActivity", "Workflow:ScheduleActivity"),
                        ("Activity:ExecuteActivity", "Workflow:ScheduleLocalActivity"),
                        ("Workflow:ExecuteWorkflow", "Workflow:StartChildWorkflow"),
                        ("Workflow:HandleSignal", "Workflow:SignalChildWorkflow"),
                        ("Workflow:HandleSignal", "Workflow:SignalExternalWorkflow"),
                        ("Activity:ExecuteActivity", "Client:StartActivity"),
                    },
                    inbound.ToHashSet());
            },
            new TemporalWorkerOptions(taskQueue) { MaxCachedWorkflows = 0 }
                .AddWorkflow<SignaledWorkflow>()
                .AddActivity(ActivityWorkflow.Echo)
                .AddActivity(StandaloneEcho)
                .AddNexusService(new EchoService()));
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ClientMemo_IsOffloadedAndRetrievedByClient()
    {
        var client = ClientWithExternalStorage();
        var handle = await client.StartWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hi"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}")
            {
                Memo = new Dictionary<string, object> { ["key"] = "memo-value" },
            });

        try
        {
            // Memos are offloaded like any other payload above the threshold.
            var started = await FirstEventAsync(
                handle, e => e.WorkflowExecutionStartedEventAttributes != null);
            AssertReference(started.WorkflowExecutionStartedEventAttributes.Memo.Fields["key"]);

            // Describe retrieves the memo back through the client.
            var description = await handle.DescribeAsync();
            Assert.Equal("memo-value", await description.Memo["key"].ToValueAsync<string>());
        }
        finally
        {
            await handle.TerminateAsync();
        }
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ScheduleUpdate_StoresOnlyChangedSummaryOrDetails()
    {
        var driver = new InMemoryStorageDriver("mem");
        var client = ClientWithExternalStorage(driver);
        var action = ScheduleActionStartWorkflow.Create(
            "ResultWorkflow",
            new object?[] { "hi" },
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}")
            {
                StaticSummary = "summary",
                StaticDetails = "details",
            });
        var schedule = new Schedule(
            Action: action,
            Spec: new() { Calendars = new List<ScheduleCalendarSpec> { new() } })
        {
            State = new() { Paused = true },
        };
        var handle = await client.CreateScheduleAsync($"schedule-{Guid.NewGuid()}", schedule);

        try
        {
            var created = (await DescribeRawAsync(handle)).UserMetadata;
            AssertReference(created.Summary);
            AssertReference(created.Details);
            var storedOnCreate = driver.StoreCount;

            await handle.UpdateAsync(input =>
            {
                var described = Assert.IsType<ScheduleActionStartWorkflow>(
                    input.Description.Schedule.Action);
                described.Options.TaskTimeout = TimeSpan.FromMinutes(7);
                return new(input.Description.Schedule);
            });
            Assert.Equal(storedOnCreate, driver.StoreCount);
            var unchanged = (await DescribeRawAsync(handle)).UserMetadata;
            Assert.Equal(created.Summary, unchanged.Summary);
            Assert.Equal(created.Details, unchanged.Details);

            await handle.UpdateAsync(input =>
            {
                var described = Assert.IsType<ScheduleActionStartWorkflow>(
                    input.Description.Schedule.Action);
                described.Options.StaticSummary = "new summary";
                return new(input.Description.Schedule);
            });
            Assert.Equal(storedOnCreate + 1, driver.StoreCount);
            var summaryChanged = (await DescribeRawAsync(handle)).UserMetadata;
            AssertReference(summaryChanged.Summary);
            Assert.NotEqual(created.Summary, summaryChanged.Summary);
            Assert.Equal(created.Details, summaryChanged.Details);

            var updated = Assert.IsType<ScheduleActionStartWorkflow>(
                (await handle.DescribeAsync()).Schedule.Action);
            Assert.Equal("new summary", updated.Options.StaticSummary);
            Assert.Equal("details", updated.Options.StaticDetails);
            Assert.Equal(TimeSpan.FromMinutes(7), updated.Options.TaskTimeout);
        }
        finally
        {
            await handle.DeleteAsync();
        }
    }

    [History.HistoryFact(nameof(CreateDefaultStorageHistoryReplayer))]
    public async Task ScheduleUpdate_StoresUnchangedInlineSummaryAndDetails()
    {
        // Created without storage, so the summary and details are described inline.
        var action = ScheduleActionStartWorkflow.Create(
            "ResultWorkflow",
            new object?[] { "hi" },
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}")
            {
                StaticSummary = "summary",
                StaticDetails = "details",
            });
        var handle = await Client.CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(Action: action, Spec: new() { Calendars = new List<ScheduleCalendarSpec> { new() } })
            {
                State = new() { Paused = true },
            });

        try
        {
            var created = (await DescribeRawAsync(handle)).UserMetadata;
            AssertInline(created.Summary);
            AssertInline(created.Details);

            var client = ClientWithExternalStorage();
            await client.GetScheduleHandle(handle.Id).UpdateAsync(input =>
            {
                var described = Assert.IsType<ScheduleActionStartWorkflow>(
                    input.Description.Schedule.Action);
                described.Options.TaskTimeout = TimeSpan.FromMinutes(7);
                return new(input.Description.Schedule);
            });

            var updated = (await DescribeRawAsync(handle)).UserMetadata;
            AssertReference(updated.Summary);
            AssertReference(updated.Details);
        }
        finally
        {
            await handle.DeleteAsync();
        }
    }

    [Fact]
    public async Task ScheduleUpdate_EncodesSummaryAndDetailsAgainForNewWorkflowId()
    {
        var driver = new InMemoryStorageDriver("mem");
        var client = ClientWith(DataConverter.Default with
        {
            PayloadCodec = new WorkflowIdCodec(),
            ExternalStorage = new ExternalStorage(driver)
            {
                PayloadSizeThreshold = 1,
            },
        });
        var action = ScheduleActionStartWorkflow.Create(
            "ResultWorkflow",
            new object?[] { "hi" },
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}")
            {
                StaticSummary = "summary",
                StaticDetails = "details",
            });
        var handle = await client.CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(Action: action, Spec: new() { Calendars = new List<ScheduleCalendarSpec> { new() } })
            {
                State = new() { Paused = true },
            });

        try
        {
            var before = await DescribeRawAsync(handle);
            AssertReference(before.UserMetadata.Summary);
            AssertReference(before.UserMetadata.Details);
            var storedOnCreate = driver.StoreCount;

            var newId = $"workflow-{Guid.NewGuid()}";
            await handle.UpdateAsync(input =>
            {
                var described = Assert.IsType<ScheduleActionStartWorkflow>(
                    input.Description.Schedule.Action);
                described.Options.Id = newId;
                return new(input.Description.Schedule);
            });
            Assert.Equal(storedOnCreate + 2, driver.StoreCount);

            var after = await DescribeRawAsync(handle);
            Assert.Equal(newId, after.WorkflowId);
            AssertReference(after.UserMetadata.Summary);
            AssertReference(after.UserMetadata.Details);
            Assert.NotEqual(before.UserMetadata.Summary, after.UserMetadata.Summary);
            Assert.NotEqual(before.UserMetadata.Details, after.UserMetadata.Details);

            var updated = Assert.IsType<ScheduleActionStartWorkflow>(
                (await handle.DescribeAsync()).Schedule.Action);
            Assert.Equal(newId, updated.Options.Id);
            Assert.Equal("summary", updated.Options.StaticSummary);
            Assert.Equal("details", updated.Options.StaticDetails);
        }
        finally
        {
            await handle.DeleteAsync();
        }
    }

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

    private static async Task<Temporalio.Api.Workflow.V1.NewWorkflowExecutionInfo> DescribeRawAsync(
        ScheduleHandle handle) =>
        (await handle.Client.WorkflowService.DescribeScheduleAsync(new()
        {
            Namespace = handle.Client.Options.Namespace,
            ScheduleId = handle.Id,
        })).Schedule.Action.StartWorkflow;

    private static void AssertInline(Payload payload) =>
        Assert.False(ExternalStorageReferences.NeedsRetrieval(payload));

    private static void AssertReference(Payloads payloads) =>
        Assert.True(ExternalStorageReferences.IsPlainReference(Assert.Single(payloads.Payloads_)));

    private static void AssertReference(Payload payload) =>
        Assert.True(ExternalStorageReferences.IsPlainReference(payload));

    private static void AssertEncodedReference(Payloads payloads) =>
        AssertEncodedReference(Assert.Single(payloads.Payloads_));

    private static void AssertEncodedReference(Payload payload)
    {
        Assert.True(ExternalStorageReferences.IsMarked(payload));
        Assert.False(ExternalStorageReferences.IsPlainReference(payload));
    }

    // Every payload is offloaded, so every one becomes a reference.
    private static DataConverter CodecConverter(
        InMemoryStorageDriver driver, bool plainReferences = false, IPayloadCodec? codec = null) =>
        DataConverter.Default with
        {
            PayloadCodec = codec ?? new Base64PayloadCodec(),
            ExternalStorage = new ExternalStorage(driver)
            {
                PayloadSizeThreshold = 1,
                EncodeReferences = !plainReferences,
            },
        };

    private TemporalClient ClientWith(DataConverter dataConverter)
    {
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = dataConverter;
        return new TemporalClient(Client.Connection, options);
    }

    private TemporalClient ClientWithExternalStorage(InMemoryStorageDriver? driver = null)
    {
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = DataConverter.Default with
        {
            ExternalStorage =
                new ExternalStorage(driver ?? new InMemoryStorageDriver("mem"))
                {
                    PayloadSizeThreshold = 1,
                },
        };
        return new TemporalClient(Client.Connection, options);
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

    private sealed class InMemoryStorageDriver : IStorageDriver
    {
        // Worker and client reach this concurrently, so it is thread-safe.
        private readonly ConcurrentDictionary<string, Payload> stored = new();

        public InMemoryStorageDriver(string name)
        {
            Name = name;
            History.HistoryInMemoryStorage.Observe(
                this,
                () => stored.ToDictionary(pair => pair.Key, pair => pair.Value.ToByteArray(), StringComparer.Ordinal),
                snapshot =>
                {
                    stored.Clear();
                    foreach (var pair in snapshot)
                    {
                        stored[pair.Key] = Payload.Parser.ParseFrom(pair.Value);
                    }
                });
        }

        public string Name { get; }

        public string Type => "test.inmemory";

        public int StoreCount => stored.Count;

        public IEnumerable<Payload> Stored => stored.Values;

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
                claims.Add(new StorageDriverClaim(new Dictionary<string, string> { ["key"] = key }));
            }

            return Task.FromResult<IReadOnlyCollection<StorageDriverClaim>>(claims);
        }

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<Payload>>(
                claims.Select(c => stored[c.ClaimData["key"]]).ToList());
    }

    // Counts the references it is asked to decode, encoding and decoding like Base64PayloadCodec.
    private sealed class ReferenceCountingCodec : IPayloadCodec
    {
        private readonly Base64PayloadCodec inner = new();
        private int decodedReferences;

        public int DecodedReferences => decodedReferences;

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            inner.EncodeAsync(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads)
        {
            Interlocked.Add(
                ref decodedReferences, payloads.Count(ExternalStorageReferences.NeedsRetrieval));
            return inner.DecodeAsync(payloads);
        }
    }

    // Refuses to decode a payload under any other serialization context than the one it was
    // encoded with, like a codec with a key per context would.
    private sealed class ContextKeyedCodec : IPayloadCodec, IWithSerializationContext<IPayloadCodec>
    {
        public const string Encoding = "binary/context-keyed";
        private readonly ConcurrentQueue<string> mismatches;
        private readonly string context;

        public ContextKeyedCodec()
            : this(new(), "none")
        {
        }

        private ContextKeyedCodec(ConcurrentQueue<string> mismatches, string context)
        {
            this.mismatches = mismatches;
            this.context = context;
        }

        public List<string> Mismatches => mismatches.Distinct().ToList();

        // A workflow decodes an activity's result without the activity's ID unless it set one, and
        // a client decodes a standalone activity's result without its type or task queue.
        public IPayloadCodec WithSerializationContext(ISerializationContext context) =>
            new ContextKeyedCodec(
                mismatches,
                context is ISerializationContext.Activity activity ?
                    $"Activity {activity.Namespace} {activity.WorkflowId ?? activity.ActivityId} " +
                        $"{activity.WorkflowType} {activity.IsLocal}" :
                    context.ToString()!);

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult<IReadOnlyCollection<Payload>>(payloads.Select(p => new Payload()
            {
                Data = p.ToByteString(),
                Metadata =
                {
                    ["encoding"] = ByteString.CopyFromUtf8(Encoding),
                    ["context"] = ByteString.CopyFromUtf8(context),
                    ["kind"] = ByteString.CopyFromUtf8(
                        ExternalStorageReferences.IsPlainReference(p) ? "reference" : "value"),
                },
            }).ToList());

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult<IReadOnlyCollection<Payload>>(payloads.Select(p =>
            {
                if (!p.Metadata.TryGetValue("encoding", out var encoding) ||
                    encoding.ToStringUtf8() != Encoding)
                {
                    return p;
                }
                var encodedFor = p.Metadata["context"].ToStringUtf8();
                if (encodedFor != context)
                {
                    var mismatch =
                        $"{p.Metadata["kind"].ToStringUtf8()} encoded under {encodedFor}, decoded under {context}";
                    mismatches.Enqueue(mismatch);
                    throw new InvalidOperationException(mismatch);
                }
                return Payload.Parser.ParseFrom(p.Data);
            }).ToList());
    }

    // Refuses to decode a payload encoded for another workflow ID, like a codec that signs with it.
    private sealed class WorkflowIdCodec : IPayloadCodec, IWithSerializationContext<IPayloadCodec>
    {
        private const string Key = "workflow-id";
        private readonly string? workflowId;

        public WorkflowIdCodec(string? workflowId = null) => this.workflowId = workflowId;

        public IPayloadCodec WithSerializationContext(ISerializationContext context) =>
            new WorkflowIdCodec((context as ISerializationContext.Workflow)?.WorkflowId);

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult<IReadOnlyCollection<Payload>>(payloads.Select(p =>
            {
                var encoded = p.Clone();
                encoded.Metadata[Key] = Google.Protobuf.ByteString.CopyFromUtf8(workflowId ?? string.Empty);
                return encoded;
            }).ToList());

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult<IReadOnlyCollection<Payload>>(payloads.Select(p =>
            {
                if (!p.Metadata.TryGetValue(Key, out var encodedFor))
                {
                    return p;
                }
                if (encodedFor.ToStringUtf8() != (workflowId ?? string.Empty))
                {
                    throw new InvalidOperationException(
                        $"Payload encoded for workflow {encodedFor.ToStringUtf8()}, decoded for {workflowId}");
                }
                var decoded = p.Clone();
                decoded.Metadata.Remove(Key);
                return decoded;
            }).ToList());
    }
}
