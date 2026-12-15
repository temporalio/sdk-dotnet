using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.Collections;
using Microsoft.Extensions.Logging;
using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Nexus.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Bridge.Api.Nexus;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Nexus;

namespace Temporalio.Worker
{
    /// <summary>
    /// Worker for Nexus operations.
    /// </summary>
    internal class NexusWorker
    {
        private static readonly Dictionary<RpcException.StatusCode, HandlerErrorType> RpcStatusCodeErrorTypes = new()
        {
            [RpcException.StatusCode.InvalidArgument] = HandlerErrorType.BadRequest,
            [RpcException.StatusCode.NotFound] = HandlerErrorType.NotFound,
            [RpcException.StatusCode.ResourceExhausted] = HandlerErrorType.ResourceExhausted,
            [RpcException.StatusCode.Unimplemented] = HandlerErrorType.NotImplemented,
            [RpcException.StatusCode.DeadlineExceeded] = HandlerErrorType.UpstreamTimeout,
        };

        private static readonly HashSet<RpcException.StatusCode> NonRetryableRpcStatusCodes = new()
        {
            RpcException.StatusCode.InvalidArgument,
            RpcException.StatusCode.AlreadyExists,
            RpcException.StatusCode.FailedPrecondition,
            RpcException.StatusCode.OutOfRange,
        };

        private readonly TemporalWorker worker;
        private readonly ILogger logger;
        private readonly Handler handler;
        private readonly ConcurrentDictionary<ByteString, RunningTask> runningTasks = new();
        private readonly IExternalStorageRunner externalStorage;

        /// <summary>
        /// Initializes a new instance of the <see cref="NexusWorker"/> class.
        /// </summary>
        /// <param name="worker">Parent worker.</param>
        public NexusWorker(TemporalWorker worker)
        {
            this.worker = worker;
            logger = worker.LoggerFactory.CreateLogger<NexusWorker>();
            var dataConverter = worker.DataConverter;
            externalStorage = ExternalStorageRunner.Create(
                dataConverter.ExternalStorage, worker.Client.Options.Namespace, dataConverter.PayloadCache);

            // Create middleware from interceptors
            var middleware = Array.Empty<IOperationMiddleware>();
            if (worker.Interceptors is { } interceptors && interceptors.Count > 0)
            {
                middleware = new[] { new NexusMiddlewareForInterceptors(interceptors) };
            }

            handler = new Handler(
                worker.Options.NexusServices,
                new NexusPayloadSerializer(
                    dataConverter,
                    worker.Client.Options.Namespace,
                    worker.Options.NexusCompletionSourceOperations),
                middleware);
        }

        /// <summary>
        /// Execute the Nexus worker until poller shutdown or failure. If there is a failure, this
        /// may need to be called a second time after shutdown initiated to ensure Nexus tasks are
        /// drained.
        /// </summary>
        /// <returns>Task that only completes successfully on poller shutdown.</returns>
        public async Task ExecuteAsync()
        {
            // Run poll loop until there is no poll left
            using (logger.BeginScope(new Dictionary<string, object>()
            {
                ["TaskQueue"] = worker.Options.TaskQueue!,
            }))
            {
                while (true)
                {
                    var task = await worker.BridgeWorker.PollNexusTaskAsync().ConfigureAwait(false);
                    logger.LogTrace("Received Nexus task: {Task}", task);
                    switch (task?.VariantCase)
                    {
                        case NexusTask.VariantOneofCase.Task:
                            // We know that the .NET task for the running task is accessed only on
                            // graceful shutdown which could never run until after this (and the
                            // primary execute) are done. So we don't have to worry about the
                            // dictionary having a running task without a .NET task even though
                            // we're late-binding it here.
                            var running = new RunningTask();
                            runningTasks[task.Task.TaskToken] = running;
                            var requestDeadline = task.RequestDeadline?.ToDateTime();
#pragma warning disable CA2008 // We don't have to pass a scheduler, factory already implies one
                            running.Task = worker.Options.NexusTaskFactory.StartNew(
                                () => HandlePollTaskAsync(running, task.Task, requestDeadline, task.Endpoint)).Unwrap();
#pragma warning restore CA2008
                            break;
                        case NexusTask.VariantOneofCase.CancelTask:
                            if (runningTasks.TryGetValue(task.CancelTask.TaskToken, out var toCancel))
                            {
                                try
                                {
                                    toCancel.Cancel(task.CancelTask);
                                }
#pragma warning disable CA1031 // We're ok catching all exceptions here
                                catch (Exception e)
#pragma warning restore CA1031
                                {
                                    // Log and swallow any cancellation callback exceptions
                                    logger.LogError(e, "Cancelling task failed");
                                }
                            }
                            // NOTE - we do not send an ack-cancel here even though Core allows it
                            // because cancellation is a request of the handler task and it is up
                            // to the user code to react to it or not.
                            break;
                        case null:
                            // This means worker shut down
                            return;
                        default:
                            throw new InvalidOperationException($"Unexpected Nexus task case {task?.VariantCase}");
                    }
                }
            }
        }

        private static void RemoveInvalidHeaders(MapField<string, string> headers)
        {
            // TODO(cretz): Duplicate other-case headers for this key are sent by server for
            // compatibility reasons. Remove when https://github.com/temporalio/sdk-rust/issues/993
            // is available in Core.
            headers.Remove("Request-Timeout");
        }

        private static Converters.ISerializationContext.Nexus? SerializationContextFor(
            Request request, string endpoint) =>
            request.VariantCase switch
            {
                Request.VariantOneofCase.StartOperation => new(
                    Endpoint: endpoint,
                    Service: request.StartOperation.Service,
                    Operation: request.StartOperation.Operation),
                Request.VariantOneofCase.CancelOperation => new(
                    Endpoint: endpoint,
                    Service: request.CancelOperation.Service,
                    Operation: request.CancelOperation.Operation),
                _ => null,
            };

        private async Task HandlePollTaskAsync(RunningTask running, PollNexusTaskQueueResponse task, DateTime? requestDeadline, string endpoint)
        {
            try
            {
                // Handle poll and post back to Core
                var completion = await HandlePollTaskInternalAsync(running, task, requestDeadline, endpoint).ConfigureAwait(false);
                logger.LogTrace("Sending Nexus completion: {Completion}", completion);
                await worker.BridgeWorker.CompleteNexusTaskAsync(completion).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // We're ok catching all exceptions here
            catch (Exception e)
#pragma warning restore CA1031
            {
                // Failure completing in Core
                logger.LogError(e, "Unexpected error completing Nexus {OperationType} task", task.Request.VariantCase);
            }
            finally
            {
                // Make sure to remove running task when done
                runningTasks.TryRemove(task.TaskToken, out _);
            }
        }

        private async Task<StartOperationResponse> HandleStartOperationAsync(
            RunningTask running, PollNexusTaskQueueResponse task, DateTime? requestDeadline, string endpoint)
        {
            // Create context
            RemoveInvalidHeaders(task.Request.Header);
            var startOp = task.Request.StartOperation;
            var requestId = string.IsNullOrEmpty(startOp.RequestId)
                ? Guid.NewGuid().ToString()
                : startOp.RequestId;
            var context = new OperationStartContext(
                Service: startOp.Service,
                Operation: startOp.Operation,
                CancellationToken: running.CancellationTokenSource.Token,
                RequestId: requestId)
            {
                Headers = task.Request.Header.Count == 0 ? null :
                    new Dictionary<string, string>(task.Request.Header, StringComparer.OrdinalIgnoreCase),
                CallbackUrl = string.IsNullOrEmpty(startOp.Callback) ? null : startOp.Callback,
                CallbackHeaders = startOp.CallbackHeader.Count == 0 ? null :
                    new Dictionary<string, string>(startOp.CallbackHeader, StringComparer.OrdinalIgnoreCase),
                InboundLinks = startOp.Links.Select(l =>
                {
                    try
                    {
                        return new NexusLink(new Uri(l.Url), l.Type);
                    }
                    catch (UriFormatException e)
                    {
                        throw new HandlerException(
                            HandlerErrorType.BadRequest,
                            $"Invalid link URL: {l.Url}",
                            e);
                    }
                }).ToList(),
                RequestDeadline = requestDeadline,
            };
            running.OnCancelReason = reason => context.CancellationReason = reason;

            // Start operation
            var executionContext = NewExecutionContext(context, endpoint);
            NexusOperationExecutionContext.AsyncLocalCurrent.Value = executionContext;
            // Stash the inbound links in common.v1.Link form on the operation context so the RPCs
            // the handler issues (e.g. signal, signalWithStart, start) can attach them to their
            // request's links field. Unparseable links are dropped with a warning so a debugging
            // session can see what was dropped.
            executionContext.RequestLinks = context.InboundLinks.Select(link =>
            {
                try
                {
                    return link.ToProtoLink();
                }
                catch (ArgumentException e)
                {
                    logger.LogWarning(
                        e,
                        "Dropping inbound Nexus link from outbound link propagation: type='{Type}', url='{Url}'",
                        link.Type,
                        link.Uri);
                    return null;
                }
            }).OfType<Api.Common.V1.Link>().ToList();
            try
            {
                var result = await handler.StartOperationAsync(
                    context,
                    new HandlerContent(startOp.Payload.ToByteArray())).ConfigureAwait(false);
                // Drain any response links captured from outbound RPCs the handler issued (e.g.
                // signal, signalWithStart, start) and attach them to both the sync and async
                // response so the caller workflow's history event links to each event on the callee.
                // Links whose variant isn't a supported shape are dropped with a warning.
                var responseLinks = executionContext.ResponseLinks.Select(l =>
                {
                    try
                    {
                        return l.ToNexusLink();
                    }
                    catch (ArgumentException e)
                    {
                        logger.LogWarning(
                            e,
                            "Dropping outbound RPC response link with unsupported variant: {Variant}",
                            l.VariantCase);
                        return null;
                    }
                }).OfType<NexusLink>();
                var links = context.OutboundLinks
                    .Concat(responseLinks)
                    .Select(l => new Api.Nexus.V1.Link() { Type = l.Type, Url = l.Uri.ToString(), });
                if (result.AsyncOperationToken is { } asyncOperationToken)
                {
                    return new()
                    {
                        AsyncSuccess = new()
                        {
#pragma warning disable CS0612 // We set this anyways even though deprecated
                            OperationId = asyncOperationToken,
#pragma warning restore CS0612
                            OperationToken = asyncOperationToken,
                            Links = { links },
                        },
                    };
                }
                return new()
                {
                    SyncSuccess = new()
                    {
                        Payload = Payload.Parser.ParseFrom(result.SyncResultValue!.ConsumeAllBytes()),
                        Links = { links },
                    },
                };
            }
            catch (OperationException e)
            {
                // Convert OperationException to the appropriate FailureException and encode
                // via the failure converter.
                Exception convertedException = e.State == OperationState.Canceled
                    ? new CanceledFailureException(e.Message, e.InnerException)
                    : new ApplicationFailureException(
                        e.Message, e.InnerException, "OperationError", nonRetryable: true);
                var failureConverter = worker.DataConverter
                    .WithSerializationContext(executionContext.SerializationContext);
                var opFailure = await failureConverter.ToFailureAsync(
                    convertedException,
                    Converters.ExternalStorageContext.For(
                        failureConverter, worker.Client.Options.Namespace, target: null))
                    .ConfigureAwait(false);
                return new() { Failure = opFailure };
            }
            catch (Exception e)
            {
                throw ConvertToHandlerException(e);
            }
            finally
            {
                NexusOperationExecutionContext.AsyncLocalCurrent.Value = null;
            }
        }

        private async Task<CancelOperationResponse> HandleCancelOperationAsync(
            RunningTask running, PollNexusTaskQueueResponse task, DateTime? requestDeadline, string endpoint)
        {
            // Create context
            RemoveInvalidHeaders(task.Request.Header);
            var cancelOp = task.Request.CancelOperation;
            var context = new OperationCancelContext(
                Service: cancelOp.Service,
                Operation: cancelOp.Operation,
                CancellationToken: running.CancellationTokenSource.Token,
                OperationToken: cancelOp.OperationToken)
            {
                Headers = task.Request.Header.Count == 0 ? null :
                    new Dictionary<string, string>(task.Request.Header, StringComparer.OrdinalIgnoreCase),
                RequestDeadline = requestDeadline,
            };
            running.OnCancelReason = reason => context.CancellationReason = reason;

            // Cancel operation
            NexusOperationExecutionContext.AsyncLocalCurrent.Value = NewExecutionContext(context, endpoint);
            try
            {
                await handler.CancelOperationAsync(context).ConfigureAwait(false);
                return new();
            }
            catch (Exception e)
            {
                throw ConvertToHandlerException(e);
            }
            finally
            {
                NexusOperationExecutionContext.AsyncLocalCurrent.Value = null;
            }
        }

        private async Task<NexusTaskCompletion> HandlePollTaskInternalAsync(
            RunningTask running, PollNexusTaskQueueResponse task, DateTime? requestDeadline, string endpoint)
        {
            // Declared outside the try so the catch can encode the failure with the same context
            // the handler used; the handler derives its own from NexusOperationExecutionContext.
            Converters.ISerializationContext.Nexus? serializationContext = null;
            try
            {
                var requestContext = SerializationContextFor(task.Request, endpoint);
                var requestCodec = requestContext is { } context
                    ? worker.Client.Options.DataConverter.WithSerializationContext(context).PayloadCodec
                    : worker.Client.Options.DataConverter.PayloadCodec;
                var callback = NexusPayloadSerializer.UsesCompletionSource(
                    worker.Options.NexusCompletionSourceOperations, requestContext)
                    ? NexusPayloadSerializer.ReadCompletionNotification(task.Request.StartOperation?.Payload)
                    : null;
                if (callback == null)
                {
                    await ExternalStorageOperations.RetrieveAsync(
                        externalStorage,
                        PayloadVisitors.Walk,
                        task,
                        requestCodec,
                        deriveCodec: null,
                        metrics: null,
                        running.CancellationTokenSource.Token).ConfigureAwait(false);
                }
                else
                {
                    var original = NexusPayloadSerializer.CompletionOutcomeContext(callback);
                    var outcomeCodec = worker.DataConverter.WithSerializationContext(original).PayloadCodec;
                    var tracking = callback.SourceContext;
                    callback.SourceContext = null;
                    await ExternalStorageOperations.RetrieveAsync(
                        externalStorage,
                        PayloadVisitors.Walk,
                        callback,
                        outcomeCodec,
                        deriveCodec: null,
                        metrics: null,
                        running.CancellationTokenSource.Token).ConfigureAwait(false);
                    if (tracking != null)
                    {
                        var retrieved = await ExternalStorageOperations.RetrieveAsync(
                            externalStorage,
                            new[] { tracking },
                            requestCodec,
                            metrics: null,
                            running.CancellationTokenSource.Token).ConfigureAwait(false);
                        callback.SourceContext = retrieved.Single();
                    }
                    task.Request.StartOperation!.Payload.Data = callback.ToByteString();
                }

                // Handle each case
                switch (task.Request.VariantCase)
                {
                    case Request.VariantOneofCase.StartOperation:
                        serializationContext = requestContext;
                        var startResp = await HandleStartOperationAsync(
                            running, task, requestDeadline, endpoint).ConfigureAwait(false);
                        return new()
                        {
                            TaskToken = task.TaskToken,
                            Completed = new() { StartOperation = startResp },
                        };
                    case Request.VariantOneofCase.CancelOperation:
                        serializationContext = requestContext;
                        var cancelResp = await HandleCancelOperationAsync(
                            running, task, requestDeadline, endpoint).ConfigureAwait(false);
                        return new()
                        {
                            TaskToken = task.TaskToken,
                            Completed = new() { CancelOperation = cancelResp },
                        };
                    default:
                        throw new InvalidOperationException($"Unexpected Nexus request case {task.Request.VariantCase}");
                }
            }
#pragma warning disable CA1031 // We're ok catching all exceptions here
            catch (Exception e)
#pragma warning restore CA1031
            {
                logger.LogWarning(e, "Completing Nexus {OperationType} task as failed", task.Request.VariantCase);
                var handlerException = e as HandlerException ?? ConvertToHandlerException(e);
                var dataConverter = worker.DataConverter;
                if (serializationContext is { } failureContext)
                {
                    dataConverter = dataConverter.WithSerializationContext(failureContext);
                }
                // Nexus has no storage target type yet, so the failure offload is untargeted; the
                // endpoint, service, and operation would form the target once that lands.
                Api.Failure.V1.Failure failure;
                try
                {
                    failure = await dataConverter.ToFailureAsync(
                        handlerException,
                        Converters.ExternalStorageContext.For(
                            dataConverter, worker.Client.Options.Namespace, target: null))
                        .ConfigureAwait(false);
                }
                catch (ExternalStorageException)
                {
                    // Offloading the failure itself failed; encode it through the codec but skip
                    // the offload rather than retry what just failed.
                    failure = await dataConverter.ToFailureAsync(
                        handlerException,
                        Converters.ExternalStorageContext.For(dataConverter, skipStore: true))
                        .ConfigureAwait(false);
                }
                return new()
                {
                    TaskToken = task.TaskToken,
                    Failure = failure,
                };
            }
        }

        private NexusOperationExecutionContext NewExecutionContext(OperationContext handlerContext, string endpoint) =>
            new(
                handlerContext: handlerContext,
                info: new(
                    Namespace: worker.Client.Options.Namespace,
                    TaskQueue: worker.Options.TaskQueue!,
                    Endpoint: endpoint,
                    Service: handlerContext.Service,
                    Operation: handlerContext.Operation,
                    RequestId: (handlerContext as OperationStartContext)?.RequestId),
                logger: worker.LoggerFactory.CreateLogger($"Temporalio.Nexus:{handlerContext.Operation}"),
                runtimeMetricMeter: worker.MetricMeter,
                temporalClient: worker.Client as ITemporalClient);

        private HandlerException ConvertToHandlerException(Exception exc)
        {
            if (exc is HandlerException handlerExc)
            {
                return handlerExc;
            }
            if (exc is WorkflowFailedException)
            {
                return new(HandlerErrorType.BadRequest, "Workflow failed", exc);
            }
            else if (exc is WorkflowQueryFailedException)
            {
                // The query handler faulted rather than the request being bad, and it will fault the
                // same way on every attempt, so Internal must be marked non-retryable explicitly.
                return new(
                    HandlerErrorType.Internal,
                    "Workflow query failed",
                    exc,
                    HandlerErrorRetryBehavior.NonRetryable);
            }
            else if (exc is WorkflowQueryRejectedException)
            {
                // Rejection follows from the queried workflow's status, so as above this is not a
                // caller error and retrying cannot change the outcome.
                return new(
                    HandlerErrorType.Internal,
                    "Workflow query rejected",
                    exc,
                    HandlerErrorRetryBehavior.NonRetryable);
            }
            else if (exc is ApplicationFailureException appExc && appExc.NonRetryable)
            {
                return new(
                    HandlerErrorType.Internal,
                    "Handler failed with non-retryable application error",
                    appExc,
                    HandlerErrorRetryBehavior.NonRetryable);
            }
            else if (exc is WorkflowAlreadyStartedException)
            {
                return new(
                    HandlerErrorType.Internal,
                    "Handler failed because workflow already exists",
                    new ApplicationFailureException(
                        new Api.Failure.V1.Failure()
                        {
                            Message = exc.Message,
                            StackTrace = exc.StackTrace,
                            ApplicationFailureInfo = new() { Type = "WorkflowAlreadyStartedException" },
                        },
                        null,
                        worker.Client.Options.DataConverter.PayloadConverter),
                    HandlerErrorRetryBehavior.NonRetryable);
            }
            else if (exc is RpcException rpcExc)
            {
                var errType = RpcStatusCodeErrorTypes.TryGetValue(rpcExc.Code, out var code) ?
                        code : HandlerErrorType.Internal;
                var retry = NonRetryableRpcStatusCodes.Contains(rpcExc.Code) ?
                        HandlerErrorRetryBehavior.NonRetryable : HandlerErrorRetryBehavior.Unspecified;
                return new(errType, "Handler failed with RPC error", rpcExc, retry);
            }
            else if (exc is ExternalStorageException)
            {
                // The handler did not fail; external storage did. It is the SDK's own failure, so
                // the task is failed retryably (the request type carries no cause to set).
                return new(
                    HandlerErrorType.Internal,
                    "External storage failure",
                    exc,
                    HandlerErrorRetryBehavior.Retryable);
            }
            else
            {
                return new(HandlerErrorType.Internal, "Internal handler error", exc);
            }
        }

        private class RunningTask
        {
            ~RunningTask() => CancellationTokenSource.Dispose();

            public Task? Task { get; set; }

            public CancellationTokenSource CancellationTokenSource { get; } = new();

            public Action<string>? OnCancelReason { get; set; }

            public void Cancel(CancelNexusTask task)
            {
                // Only honor the first cancel so the cancellation reason is stable when,
                // e.g., a timeout-driven cancel and a worker-shutdown cancel both arrive.
                if (CancellationTokenSource.IsCancellationRequested)
                {
                    return;
                }
                string cancellationReason;
                switch (task.Reason)
                {
                    case NexusTaskCancelReason.TimedOut:
                        cancellationReason = "timed out";
                        break;
                    case NexusTaskCancelReason.WorkerShutdown:
                        cancellationReason = "worker shutdown";
                        break;
                    default:
                        cancellationReason = task.Reason.ToString();
                        break;
                }
                OnCancelReason?.Invoke(cancellationReason);
                CancellationTokenSource.Cancel();
            }
        }
    }
}
