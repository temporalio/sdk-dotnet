#pragma warning disable xUnit1013

namespace Temporalio.Tests.Nexus;

using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Activities;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Interceptors;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Nexus;
using Temporalio.Nexus.Notifications;
using Temporalio.Tests.Converters;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;

[CloudTestExclusion(
    CloudTestExclusionReason.RequiresCloudProvisioning,
    "Requires a Cloud namespace with Standalone Nexus Operations and Nexus handler callbacks enabled.")]
public class NexusHandlerCallbackTests : WorkflowEnvironmentTestBase
{
    public NexusHandlerCallbackTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [NexusService]
    public interface ISourceService
    {
        [NexusOperation]
        TestOperationOutput Echo(string input);
    }

    [NexusService]
    public interface ICallbackService
    {
        [NexusOperation]
        OnCompleteResponse OnComplete(OnCompleteRequest<TestOperationOutput, TestCallbackContext> request);

        [NexusOperation]
        OnCompleteResponse OnCompleteRaw(OnCompleteRequest<RawValue, TestCallbackContext> request);
    }

    [NexusService]
    public interface IActivityCallbackService
    {
        [NexusOperation]
        OnCompleteResponse OnComplete(OnCompleteRequest<TestOperationOutput, TestCallbackContext> input);
    }

    public sealed record TestCallbackContext(string Value);

    public sealed record TestOperationOutput(string Value);

    public sealed record ActivityInput(TestCallbackContext SourceContext, TestOperationOutput SourceResult);

    [Workflow]
    public class SourceWorkflow
    {
        [WorkflowRun]
        public async Task<TestOperationOutput> RunAsync(string input)
        {
            if (input == "wait")
            {
                await Workflow.WaitConditionAsync(() => false);
            }
            if (input == "fail")
            {
                throw new ApplicationFailureException(
                    "source failed", errorType: "SourceFailure", details: new object?[] { "failure-detail" });
            }
            return new($"echo:{input}");
        }
    }

    [NexusServiceHandler(typeof(ISourceService))]
    public class SourceHandler
    {
        [NexusOperationHandler]
        public IOperationHandler<string, TestOperationOutput> Echo() =>
            WorkflowRunOperationHandler.FromHandleFactory(
                (WorkflowRunOperationContext context, string input) =>
                    context.StartWorkflowAsync(
                        (SourceWorkflow wf) => wf.RunAsync(input),
                        new() { Id = $"wf-{Guid.NewGuid()}" }));
    }

    [NexusServiceHandler(typeof(ICallbackService))]
    public class CallbackHandler
    {
        public TaskCompletionSource<OnCompleteRequest<TestOperationOutput, TestCallbackContext>> Typed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<OnCompleteRequest<RawValue, TestCallbackContext>> Raw { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        [NexusOperationHandler]
        public IOperationHandler<OnCompleteRequest<TestOperationOutput, TestCallbackContext>, OnCompleteResponse>
            OnComplete() =>
            OperationHandler.Sync<OnCompleteRequest<TestOperationOutput, TestCallbackContext>, OnCompleteResponse>(
                (ctx, request) =>
                {
                    Typed.TrySetResult(request);
                    return new OnCompleteResponse();
                });

        [NexusOperationHandler]
        public IOperationHandler<OnCompleteRequest<RawValue, TestCallbackContext>, OnCompleteResponse>
            OnCompleteRaw() =>
            OperationHandler.Sync<OnCompleteRequest<RawValue, TestCallbackContext>, OnCompleteResponse>(
                (ctx, request) =>
                {
                    Raw.TrySetResult(request);
                    return new OnCompleteResponse();
                });
    }

    [NexusServiceHandler(typeof(IActivityCallbackService))]
    public class ActivityCallbackHandler
    {
        [TemporalOperation]
        public Task<TemporalOperationResult<OnCompleteResponse>> OnComplete(
            TemporalOperationStartContext context,
            ITemporalNexusClient client,
            OnCompleteRequest<TestOperationOutput, TestCallbackContext> input)
        {
            if (input.Result is not OnCompleteRequestResult<TestOperationOutput>.Success success)
            {
                return Task.FromResult(
                    TemporalOperationResult<OnCompleteResponse>.SyncResult(new OnCompleteResponse()));
            }

            var sourceContext = input.SourceContext ??
                throw new InvalidOperationException("Missing source context");
            return client.StartActivityAsync<OnCompleteResponse>(
                "Complete",
                new object?[] { new ActivityInput(sourceContext, success.Value) },
                new()
                {
                    Id = $"callback-act-{sourceContext.Value}",
                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                });
        }
    }

    public class CallbackActivity
    {
        public TaskCompletionSource<ActivityInput> Received { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        [Activity]
        public Task<OnCompleteResponse> CompleteAsync(ActivityInput input)
        {
            Received.TrySetResult(input);
            return Task.FromResult(new OnCompleteResponse());
        }
    }

    [Fact]
    public async Task StartAsync_MultipleCallbacks_ByNameAndExpression_ReachHandlers()
    {
        var callbacks = new CallbackHandler();
        var interceptor = new CallbackInterceptor();
        await RunAsync(
            callbacks,
            async (client, endpoint, queue) =>
        {
            var raw = CompletionCallback.Create(
                "CallbackService", nameof(ICallbackService.OnCompleteRaw), queue, new TestCallbackContext("raw"));
            var typed = CompletionCallback.Create(
                (ICallbackService svc, OnCompleteRequest<TestOperationOutput, TestCallbackContext> input) => svc.OnComplete(input),
                queue,
                new TestCallbackContext("typed"));
            var options = new NexusOperationOptions<TestOperationOutput>($"op-{Guid.NewGuid()}")
            {
                ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder
                {
                    raw,
                    typed,
                }.Build(),
            };
            var handle = await client.CreateNexusClient<ISourceService>(endpoint).
                StartNexusOperationAsync(svc => svc.Echo("start"), options);
            Assert.Equal(new TestOperationOutput("echo:start"), await handle.GetResultAsync());

            var typedRequest = await callbacks.Typed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("typed"), typedRequest.SourceContext);
            Assert.Equal(
                new TestOperationOutput("echo:start"),
                Assert.IsType<OnCompleteRequestResult<TestOperationOutput>.Success>(typedRequest.Result).Value);

            var rawRequest = await callbacks.Raw.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("raw"), rawRequest.SourceContext);
            Assert.Equal(
                new TestOperationOutput("echo:start"),
                DataConverter.Default.PayloadConverter.ToValue<TestOperationOutput>(
                    Assert.IsType<OnCompleteRequestResult<RawValue>.Success>(rawRequest.Result).Value.Payload));

            Assert.Collection(
                Assert.IsAssignableFrom<IReadOnlyCollection<CompletionCallback>>(interceptor.Callbacks),
                callback => Assert.Same(raw, callback),
                callback => Assert.Same(typed, callback));
            Assert.Same(options.CompletionCallbacks, interceptor.Callbacks);
        },
            interceptor: interceptor);
    }

    [Fact]
    public async Task ExecuteAsync_ByName_CallbackReceivesSuccess()
    {
        var callbacks = new CallbackHandler();
        await RunAsync(callbacks, async (client, endpoint, queue) =>
        {
            var result = await client.CreateNexusClient(endpoint, "SourceService").
                ExecuteNexusOperationAsync<TestOperationOutput>(
                    nameof(ISourceService.Echo),
                    "execute",
                    new NexusOperationOptions<TestOperationOutput>($"op-{Guid.NewGuid()}")
                    {
                        ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                        CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder
                        {
                            {
                                "CallbackService",
                                nameof(ICallbackService.OnComplete),
                                queue,
                                new TestCallbackContext("execute")
                            },
                        }.Build(),
                    });
            Assert.Equal(new TestOperationOutput("echo:execute"), result);
            var request = await callbacks.Typed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("execute"), request.SourceContext);
            Assert.Equal(
                result,
                Assert.IsType<OnCompleteRequestResult<TestOperationOutput>.Success>(request.Result).Value);
        });
    }

    [Fact]
    public async Task StartAsync_RawExpression_ReceivesEncodedResultWithCodec()
    {
        var callbacks = new CallbackHandler();
        await RunAsync(
            callbacks,
            async (client, endpoint, queue) =>
        {
            var options = new NexusOperationOptions<TestOperationOutput>($"op-{Guid.NewGuid()}")
            {
                ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder
                {
                    {
                        (ICallbackService service, OnCompleteRequest<RawValue, TestCallbackContext> input) =>
                            service.OnCompleteRaw(input),
                        queue,
                        new TestCallbackContext("raw-factory")
                    },
                }.Build(),
            };
            var handle = await client.CreateNexusClient<ISourceService>(endpoint).
                StartNexusOperationAsync(service => service.Echo("raw"), options);
            Assert.Equal(new TestOperationOutput("echo:raw"), await handle.GetResultAsync());

            var request = await callbacks.Raw.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("raw-factory"), request.SourceContext);
            var result = Assert.IsType<OnCompleteRequestResult<RawValue>.Success>(request.Result).Value;
            Assert.Equal(
                new TestOperationOutput("echo:raw"),
                DataConverter.Default.PayloadConverter.ToValue<TestOperationOutput>(result.Payload));
        },
            codec: true);
    }

    [Fact]
    public async Task FailedOperation_CallbackReceivesApplicationFailureAndDetailsWithCodec()
    {
        var callbacks = new CallbackHandler();
        await RunAsync(
            callbacks,
            async (client, endpoint, queue) =>
        {
            var handle = await client.CreateNexusClient<ISourceService>(endpoint).
                StartNexusOperationAsync(
                    svc => svc.Echo("fail"),
                    Options(queue, "failure"));
            await Assert.ThrowsAsync<NexusOperationFailedException>(() => handle.GetResultAsync());

            var request = await callbacks.Typed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("failure"), request.SourceContext);
            var failure = Assert.IsType<OnCompleteRequestResult<TestOperationOutput>.Failure>(request.Result);
            var appFailure = Assert.IsType<ApplicationFailureException>(failure.Value);
            Assert.Equal("SourceFailure", appFailure.ErrorType);
            Assert.Equal("failure-detail", appFailure.Details.ElementAt<string>(0));
        },
            codec: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedOperation_CallbackReceivesFailure(bool terminate)
    {
        var callbacks = new CallbackHandler();
        await RunAsync(callbacks, async (client, endpoint, queue) =>
        {
            var handle = await client.CreateNexusClient<ISourceService>(endpoint).
                StartNexusOperationAsync(
                    svc => svc.Echo("wait"),
                    Options(queue, terminate ? "terminate" : "cancel"));
            if (terminate)
            {
                await handle.TerminateAsync();
            }
            else
            {
                await handle.CancelAsync();
            }

            var request = await callbacks.Typed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(
                new TestCallbackContext(terminate ? "terminate" : "cancel"),
                request.SourceContext);
            var failure = Assert.IsType<OnCompleteRequestResult<TestOperationOutput>.Failure>(request.Result);
            if (terminate)
            {
                Assert.IsType<TerminatedFailureException>(failure.Value);
            }
            else
            {
                Assert.IsType<CanceledFailureException>(failure.Value);
            }
        });
    }

    [Fact]
    public async Task UseExisting_AttachesCallbacksToRunningOperation()
    {
        var callbacks = new CallbackHandler();
        await RunAsync(callbacks, async (client, endpoint, queue) =>
        {
            var nexusClient = client.CreateNexusClient<ISourceService>(endpoint);
            var id = $"op-{Guid.NewGuid()}";
            var first = await nexusClient.StartNexusOperationAsync(
                svc => svc.Echo("wait"),
                new NexusOperationOptions<TestOperationOutput>(id)
                {
                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                    CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder
                    {
                        { "CallbackService", nameof(ICallbackService.OnCompleteRaw), queue, new TestCallbackContext("first") },
                    }.Build(),
                });
            var second = await nexusClient.StartNexusOperationAsync(
                svc => svc.Echo("wait"),
                new NexusOperationOptions<TestOperationOutput>(id)
                {
                    ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                    IdConflictPolicy = NexusOperationIdConflictPolicy.UseExisting,
                    CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder
                    {
                        { "CallbackService", nameof(ICallbackService.OnComplete), queue, new TestCallbackContext("second") },
                    }.Build(),
                });
            Assert.Equal(first.RunId, second.RunId);
            await second.TerminateAsync();

            var rawRequest = await callbacks.Raw.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("first"), rawRequest.SourceContext);
            Assert.IsType<OnCompleteRequestResult<RawValue>.Failure>(rawRequest.Result);
            var typedRequest = await callbacks.Typed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestCallbackContext("second"), typedRequest.SourceContext);
            Assert.IsType<OnCompleteRequestResult<TestOperationOutput>.Failure>(typedRequest.Result);
        });
    }

    [Fact]
    public async Task SuccessfulOperation_CallbackDecodesResultAndSourceContextWithCodec()
    {
        var callbacks = new CallbackHandler();
        await RunAsync(
            callbacks,
            async (client, endpoint, queue) =>
        {
            var result = await client.CreateNexusClient<ISourceService>(endpoint).
                ExecuteNexusOperationAsync(
                    svc => svc.Echo("codec"),
                    Options(queue, "codec-context"));
            var request = await callbacks.Typed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestOperationOutput("echo:codec"), result);
            Assert.Equal(new TestCallbackContext("codec-context"), request.SourceContext);
            Assert.Equal(
                result,
                Assert.IsType<OnCompleteRequestResult<TestOperationOutput>.Success>(request.Result).Value);
        },
            codec: true);
    }

    [Fact]
    public Task CompletedSource_CallbackStartsActivityWithDefaultConverter() =>
        AssertCallbackStartsActivityAsync(DataConverter.Default);

    [Fact]
    public Task CompletedSource_CallbackStartsActivityWithBase64Codec() =>
        AssertCallbackStartsActivityAsync(
            DataConverter.Default with { PayloadCodec = new Base64PayloadCodec() });

    public class RequestTests
    {
        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 1)]
        [InlineData(false, 2)]
        [InlineData(true, 0)]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        public async Task VoidExtensions_PreserveUntypedCalls(bool execute, int optionsKind)
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");
            Func<Task> call;
            if (optionsKind == 0)
            {
                call = () => execute
                    ? nexusClient.ExecuteNexusOperationAsync(service => service.DoSomethingWithInput(1))
                    : nexusClient.StartNexusOperationAsync(service => service.DoSomethingWithInput(1));
            }
            else if (optionsKind == 1)
            {
                call = () => execute
                    ? nexusClient.ExecuteNexusOperationAsync(service => service.DoSomethingWithInput(1), null)
                    : nexusClient.StartNexusOperationAsync(service => service.DoSomethingWithInput(1), null);
            }
            else
            {
                var options = new NexusOperationOptions("source-id");
                call = () => execute
                    ? nexusClient.ExecuteNexusOperationAsync(service => service.DoSomethingWithInput(1), options)
                    : nexusClient.StartNexusOperationAsync(service => service.DoSomethingWithInput(1), options);
            }

            if (optionsKind == 2)
            {
                var exception = await Assert.ThrowsAsync<InvalidOperationException>(call);
                Assert.Equal("Stopped before RPC", exception.Message);
                Assert.Equal("1", Assert.Single(codec.Payloads).Data.ToStringUtf8());
            }
            else
            {
                var exception = await Assert.ThrowsAsync<ArgumentException>(call);
                Assert.Equal("ID required to start Nexus operation", exception.Message);
                Assert.Empty(codec.Payloads);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TypedVoidOptions_NullOptionsAreRejected(bool execute)
        {
            var client = TemporalClient.CreateLazy(new("localhost:1"));
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");
            NexusOperationOptions<NoValue> options = null!;

            var exception = await Assert.ThrowsAsync<ArgumentNullException>(() => execute
                ? nexusClient.ExecuteNexusOperationAsync(service => service.DoSomething(), options)
                : nexusClient.StartNexusOperationAsync(service => service.DoSomething(), options));

            Assert.Equal("options", exception.ParamName);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task TypedVoidOptions_AcceptsCallbacks(bool execute, bool raw)
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var builder = new CompletionCallbackCollection<NoValue>.Builder();
            if (raw)
            {
                builder.Add(
                    (INotifications service, OnCompleteRequest<RawValue, string> input) => service.OnCompleteRaw(input),
                    "notifications",
                    "void-context");
            }
            else
            {
                builder.Add(
                    (INotifications service, OnCompleteRequest<NoValue, string> input) => service.OnCompleteNoValue(input),
                    "notifications",
                    "void-context");
            }
            var options = new NexusOperationOptions<NoValue>("source-id") { CompletionCallbacks = builder.Build() };
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => execute
                ? nexusClient.ExecuteNexusOperationAsync(service => service.DoSomething(), options)
                : nexusClient.StartNexusOperationAsync(service => service.DoSomething(), options));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Equal("\"void-context\"", Assert.Single(codec.Payloads).Data.ToStringUtf8());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TypedVoidOptions_RejectsValueReturningOperation(bool execute)
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var options = new NexusOperationOptions<NoValue>("source-id") { Summary = "must not encode" };
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");

            var exception = await Assert.ThrowsAsync<ArgumentException>(() => execute
                ? nexusClient.ExecuteNexusOperationAsync(service => service.Run(), options)
                : nexusClient.StartNexusOperationAsync(service => service.Run(), options));

            Assert.Equal("operationStartCall", exception.ParamName);
            Assert.Contains(typeof(int).ToString(), exception.Message);
            Assert.Contains("no-value operation", exception.Message);
            Assert.Empty(codec.Payloads);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TypedVoidOptions_EvaluatesArgumentsOnce(bool execute)
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var options = new NexusOperationOptions<NoValue>("source-id");
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");
            var inputs = new Queue<int>(new[] { 1, 2 });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => execute
                ? nexusClient.ExecuteNexusOperationAsync(service => service.DoSomethingWithInput(inputs.Dequeue()), options)
                : nexusClient.StartNexusOperationAsync(service => service.DoSomethingWithInput(inputs.Dequeue()), options));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Equal("1", Assert.Single(codec.Payloads).Data.ToStringUtf8());
            Assert.Equal(2, Assert.Single(inputs));
        }

        [Fact]
        public async Task TypedVoidOptions_NoValueReturningOperation_PreservesTypedOverload()
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var options = new NexusOperationOptions<NoValue>("source-id") { Summary = "no-value" };
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");

            Task<NexusOperationHandle<NoValue>> start =
                nexusClient.StartNexusOperationAsync(service => service.NoResult(), options);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            Assert.Equal("Stopped before RPC", exception.Message);

            Task<NoValue> execute = nexusClient.ExecuteNexusOperationAsync(service => service.NoResult(), options);
            exception = await Assert.ThrowsAsync<InvalidOperationException>(() => execute);
            Assert.Equal("Stopped before RPC", exception.Message);
        }

        [Theory]
        [InlineData(false, typeof(NoValue))]
        [InlineData(true, typeof(NoValue))]
        [InlineData(false, typeof(ValueTuple))]
        [InlineData(true, typeof(ValueTuple))]
        [InlineData(false, typeof(RawValue))]
        [InlineData(true, typeof(RawValue))]
        public async Task StartNexusOperationAsync_VoidOperation_AcceptsNoValueCallbacks(
            bool byName, Type callbackOutputType)
        {
            CompletionCallback callback;
            if (callbackOutputType == typeof(NoValue))
            {
                callback = CompletionCallback.Create(
                    (INotifications service, OnCompleteRequest<NoValue, string> input) => service.OnCompleteNoValue(input),
                    "notifications",
                    "void-context");
            }
            else if (callbackOutputType == typeof(ValueTuple))
            {
                callback = CompletionCallback.Create(
                    (INotifications service, OnCompleteRequest<ValueTuple, string> input) => service.OnCompleteTuple(input),
                    "notifications",
                    "void-context");
            }
            else
            {
                callback = CompletionCallback.Create(
                    (INotifications service, OnCompleteRequest<RawValue, string> input) => service.OnCompleteRaw(input),
                    "notifications",
                    "void-context");
            }
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var options = new NexusOperationOptions("source-id")
            {
                CompletionCallbacks = new[] { callback },
            };
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => byName
                ? nexusClient.StartNexusOperationAsync(nameof(ISource.DoSomething), null, options)
                : nexusClient.StartNexusOperationAsync(service => service.DoSomething(), options));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Equal("\"void-context\"", Assert.Single(codec.Payloads).Data.ToStringUtf8());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StartNexusOperationAsync_VoidOperation_RejectsValueCallback(bool byName)
        {
            var callback = CompletionCallback.Create(
                (INotifications service, OnCompleteRequest<string, string> input) => service.OnComplete(input),
                "notifications",
                "mismatched-context");
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var options = new NexusOperationOptions("source-id")
            {
                CompletionCallbacks = new[] { callback },
            };
            var nexusClient = client.CreateNexusClient<ISource>("source-endpoint");

            var exception = await Assert.ThrowsAsync<ArgumentException>(() => byName
                ? nexusClient.StartNexusOperationAsync(nameof(ISource.DoSomething), null, options)
                : nexusClient.StartNexusOperationAsync(service => service.DoSomething(), options));

            Assert.Contains("Notifications.OnComplete", exception.Message);
            Assert.Contains(typeof(string).ToString(), exception.Message);
            Assert.Empty(codec.Payloads);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StartNexusOperationAsync_NullCallback_RejectsBeforeEncoding(bool intercept)
        {
            var interceptor = new CallbackInterceptor
            {
                AdditionalCallbacks = intercept ? new CompletionCallback[] { null! } : null,
            };
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
                Interceptors = new IClientInterceptor[] { interceptor },
            });
            var callbacks = new List<CompletionCallback>
            {
                CompletionCallback.Create("Notifications", "OnCompleteRaw", "notifications", "raw-context"),
            };
            if (!intercept)
            {
                callbacks.Add(null!);
            }
            var options = new NexusOperationOptions("source-id")
            {
                CompletionCallbacks = callbacks,
                Summary = "source summary",
            };

            var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync(
                    service => service.Run(), options));

            Assert.Equal("input", exception.ParamName);
            Assert.Contains("Completion callbacks must not contain null", exception.Message);
            Assert.Empty(codec.Payloads);
            Assert.Equal(intercept ? 1 : 2, callbacks.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StartNexusOperationAsync_MismatchedCallback_RejectsBeforeEncoding(bool intercept)
        {
            var callback = CompletionCallback.Create(
                (INotifications service, OnCompleteRequest<string, string> input) => service.OnComplete(input),
                "notifications",
                "mismatched-context");
            var interceptor = new CallbackInterceptor { AdditionalCallbacks = intercept ? new[] { callback } : null };
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
                Interceptors = new IClientInterceptor[] { interceptor },
            });
            var callbacks = new List<CompletionCallback>
            {
                CompletionCallback.Create("Notifications", "OnCompleteRaw", "notifications", "raw-context"),
            };
            if (!intercept)
            {
                callbacks.Add(callback);
            }
            var options = new NexusOperationOptions("source-id")
            {
                CompletionCallbacks = callbacks,
                Summary = "source summary",
            };

            var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync(
                    service => service.Run(), options));

            Assert.Contains("Notifications.OnComplete", exception.Message);
            Assert.Contains(typeof(string).ToString(), exception.Message);
            Assert.Contains(typeof(int).ToString(), exception.Message);
            Assert.Empty(codec.Payloads);
            Assert.Equal(intercept ? 1 : 2, callbacks.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StartNexusOperationAsync_InterceptorAddsCallback_EncodesContext(bool raw)
        {
            Assert.True(typeof(NexusOperationOptions).GetProperty(nameof(NexusOperationOptions.CompletionCallbacks))!
                .GetSetMethod()!.IsPublic);
            CompletionCallback callback = raw
                ? CompletionCallback.Create(
                    "Notifications", "OnCompleteRaw", "notifications", "interceptor-context")
                : CompletionCallback.Create(
                    (INotifications service, OnCompleteRequest<string, string> input) => service.OnComplete(input),
                    "notifications",
                    "interceptor-context");
            var interceptor = new CallbackInterceptor { AdditionalCallbacks = new[] { callback } };
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
                Interceptors = new IClientInterceptor[] { interceptor },
            });
            var options = new NexusOperationOptions<string>("source-id");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync(
                    service => service.Echo(), options));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Equal("\"interceptor-context\"", Assert.Single(codec.Payloads).Data.ToStringUtf8());
            Assert.Same(callback, Assert.Single(interceptor.Callbacks!));
            Assert.Null(options.CompletionCallbacks);
        }

        [Fact]
        public async Task StartNexusOperationAsync_RawCallbackAcceptsValueTypeOutput()
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var callbacks = new CompletionCallbackCollection<int>.Builder();
            callbacks.Add(
                (INotifications service, OnCompleteRequest<RawValue, string> input) => service.OnCompleteRaw(input),
                "notifications",
                "request-context");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync(
                    service => service.Run(),
                    new NexusOperationOptions<int>("source-id")
                    {
                        CompletionCallbacks = callbacks.Build(),
                    }));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Single(codec.Payloads);
        }

        [Fact]
        public async Task StartNexusOperationAsync_TypedCallback_EncodesContext()
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var callbacks = new CompletionCallbackCollection<string>.Builder();
            callbacks.Add(
                (INotifications service, OnCompleteRequest<string, string> input) => service.OnComplete(input),
                "notifications",
                "request-context");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync(
                    service => service.Echo(),
                    new NexusOperationOptions<string>("source-id") { CompletionCallbacks = callbacks.Build() }));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Single(codec.Payloads);
        }

        [Fact]
        public async Task StartNexusOperationAsync_NamedOperationWithIncompatibleCallback_ReachesEncoding()
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var callbacks = new CompletionCallbackCollection<string>.Builder();
            callbacks.Add(
                (INotifications service, OnCompleteRequest<string, string> input) => service.OnComplete(input),
                "notifications",
                "request-context");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync<string>(
                    nameof(ISource.Run),
                    null,
                    new NexusOperationOptions<string>("source-id") { CompletionCallbacks = callbacks.Build() }));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Single(codec.Payloads);
        }

        [Fact]
        public async Task StartNexusOperationAsync_Callback_UsesSourceContextAndCodec()
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var callbacks = new CompletionCallbackCollection<int>.Builder();
            callbacks.Add(
                service: "Notifications",
                operation: "OnComplete",
                taskQueue: "notifications",
                sourceContext: "request-context");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateNexusClient<ISource>("source-endpoint").StartNexusOperationAsync(
                    service => service.Run(),
                    new NexusOperationOptions<int>("source-id")
                    {
                        CompletionCallbacks = callbacks.Build(),
                    }));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Equal(
                new ISerializationContext.Nexus("source-endpoint", "Source", "Run"),
                codec.Context);
            Assert.Equal("\"request-context\"", Assert.Single(codec.Payloads).Data.ToStringUtf8());
        }

        [Fact]
        public async Task StartNexusOperationAsync_NamedRawCallbackAcceptsAnyOutput()
        {
            var codec = new RecordingCodec();
            var client = TemporalClient.CreateLazy(new("localhost:1")
            {
                Namespace = "callbacks",
                DataConverter = DataConverter.Default with { PayloadCodec = codec },
            });
            var callbacks = new CompletionCallbackCollection<RawValue>.Builder();
            callbacks.Add("Notifications", "OnCompleteRaw", "notifications", "request-context");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.CreateNexusClient("source-endpoint", "Source").StartNexusOperationAsync(
                    "Run",
                    null,
                    new NexusOperationOptions<RawValue>("source-id") { CompletionCallbacks = callbacks.Build() }));

            Assert.Equal("Stopped before RPC", exception.Message);
            Assert.Single(codec.Payloads);
        }

        [NexusService("Source")]
        public interface ISource
        {
            [NexusOperation]
            int Run();

            [NexusOperation]
            string Echo();

            [NexusOperation]
            void DoSomething();

            [NexusOperation]
            void DoSomethingWithInput(int input);

            [NexusOperation]
            NoValue NoResult();
        }

        [NexusService("Notifications")]
        public interface INotifications
        {
            [NexusOperation]
            OnCompleteResponse OnComplete(OnCompleteRequest<string, string> input);

            [NexusOperation]
            OnCompleteResponse OnCompleteRaw(OnCompleteRequest<RawValue, string> input);

            [NexusOperation]
            OnCompleteResponse OnCompleteNoValue(OnCompleteRequest<NoValue, string> input);

            [NexusOperation]
            OnCompleteResponse OnCompleteTuple(OnCompleteRequest<ValueTuple, string> input);
        }

        private sealed class RecordingCodec :
            IPayloadCodec, IWithSerializationContext<IPayloadCodec>
        {
            public List<Payload> Payloads { get; } = new();

            public ISerializationContext? Context { get; private set; }

            public IPayloadCodec WithSerializationContext(ISerializationContext context)
            {
                Context = context;
                return this;
            }

            public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads)
            {
                Payloads.AddRange(payloads);
                throw new InvalidOperationException("Stopped before RPC");
            }

            public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads) =>
                throw new NotSupportedException();
        }
    }

    private static NexusOperationOptions<TestOperationOutput> Options(string queue, string context) =>
        new($"op-{Guid.NewGuid()}")
        {
            ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
            CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder
            {
                {
                    (ICallbackService svc, OnCompleteRequest<TestOperationOutput, TestCallbackContext> input) => svc.OnComplete(input),
                    queue,
                    new TestCallbackContext(context)
                },
            }.Build(),
        };

    private async Task RunAsync(
        CallbackHandler callbacks,
        Func<ITemporalClient, string, string, Task> test,
        bool codec = false,
        CallbackInterceptor? interceptor = null)
    {
        var options = (TemporalClientOptions)Client.Options.Clone();
        if (codec)
        {
            options.DataConverter = DataConverter.Default with { PayloadCodec = new Base64PayloadCodec() };
        }
        if (interceptor != null)
        {
            options.Interceptors = new IClientInterceptor[] { interceptor };
        }
        var client = new TemporalClient(Client.Connection, options);
        var queue = $"tq-{Guid.NewGuid()}";
        var endpoint = $"nexus-endpoint-{queue}";
        await Env.TestEnv.CreateNexusEndpointAsync(endpoint, queue);
        using var worker = new TemporalWorker(
            client,
            new TemporalWorkerOptions(queue).
                AddNexusService(new SourceHandler()).
                AddNexusService(callbacks).
                AddWorkflow<SourceWorkflow>());
        await worker.ExecuteAsync(() => test(client, endpoint, queue));
    }

    private async Task AssertCallbackStartsActivityAsync(DataConverter dataConverter)
    {
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = dataConverter;
        var client = new TemporalClient(Client.Connection, options);
        var queue = $"tq-{Guid.NewGuid()}";
        var endpoint = $"nexus-endpoint-{queue}";
        var context = new TestCallbackContext(Guid.NewGuid().ToString());
        var activityId = $"callback-act-{context.Value}";
        var activity = new CallbackActivity();
        await Env.TestEnv.CreateNexusEndpointAsync(endpoint, queue);
        using var worker = new TemporalWorker(
            client,
            new TemporalWorkerOptions(queue).
                AddNexusService(new SourceHandler()).
                AddNexusService(new ActivityCallbackHandler()).
                AddWorkflow<SourceWorkflow>().
                AddActivity(activity.CompleteAsync));
        await worker.ExecuteAsync(async () =>
        {
            var callback = CompletionCallback.Create(
                (IActivityCallbackService svc, OnCompleteRequest<TestOperationOutput, TestCallbackContext> input) => svc.OnComplete(input),
                queue,
                context);
            var handle = await client.CreateNexusClient<ISourceService>(
                endpoint).StartNexusOperationAsync(
                    svc => svc.Echo("from-source"),
                    new NexusOperationOptions<TestOperationOutput>($"op-{Guid.NewGuid()}")
                    {
                        ScheduleToCloseTimeout = TimeSpan.FromMinutes(5),
                        CompletionCallbacks = new CompletionCallbackCollection<TestOperationOutput>.Builder { callback }.Build(),
                    });
            var sourceResult = await handle.GetResultAsync().WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(new TestOperationOutput("echo:from-source"), sourceResult);
            Assert.Equal(
                new ActivityInput(context, sourceResult),
                await activity.Received.Task.WaitAsync(TimeSpan.FromMinutes(1)));
            Assert.IsType<OnCompleteResponse>(
                await client.GetActivityHandle<OnCompleteResponse>(activityId).
                    GetResultAsync().WaitAsync(TimeSpan.FromMinutes(1)));
        });
    }

    private class CallbackInterceptor : IClientInterceptor
    {
        public IReadOnlyCollection<CompletionCallback>? Callbacks { get; private set; }

        public IReadOnlyCollection<CompletionCallback>? AdditionalCallbacks { get; init; }

        public ClientOutboundInterceptor InterceptClient(ClientOutboundInterceptor next) =>
            new CallbackOutboundInterceptor(next, this);

        private class CallbackOutboundInterceptor : ClientOutboundInterceptor
        {
            private readonly CallbackInterceptor owner;

            public CallbackOutboundInterceptor(ClientOutboundInterceptor next, CallbackInterceptor owner)
                : base(next) =>
                this.owner = owner;

            public override Task<NexusOperationHandle<TResult>> StartNexusOperationAsync<TResult>(
                StartNexusOperationInput input)
            {
                if (owner.AdditionalCallbacks is { } callbacks)
                {
                    var options = (NexusOperationOptions)input.Options.Clone();
                    options.CompletionCallbacks = (options.CompletionCallbacks ?? Array.Empty<CompletionCallback>())
                        .Concat(callbacks).ToList();
                    input = input with { Options = options };
                }
                owner.Callbacks = input.Options.CompletionCallbacks;
                return base.StartNexusOperationAsync<TResult>(input);
            }
        }
    }
}
