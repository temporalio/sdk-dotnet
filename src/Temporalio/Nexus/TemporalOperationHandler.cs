#pragma warning disable SA1402 // We allow multiple types of the same name

using System;
using System.Threading.Tasks;
using NexusRpc.Handlers;

namespace Temporalio.Nexus
{
    /// <summary>
    /// Factory for creating generic Nexus operation handlers backed by Temporal.
    /// </summary>
    /// <remarks>
    /// <para>WARNING: Temporal operation handlers are experimental.</para>
    /// <para>Use <see cref="NexusOperationExecutionContext.Info"/> on
    /// <see cref="NexusOperationExecutionContext.Current"/> for invocation info and
    /// cancellation.</para>
    /// <para>Usage example — starting a workflow from a Nexus operation:</para>
    /// <code>
    /// [NexusOperationHandler]
    /// public IOperationHandler&lt;TransferInput, TransferResult&gt; StartTransfer() =>
    ///     TemporalOperationHandler.FromHandleFactory&lt;TransferInput, TransferResult&gt;(
    ///         async (client, input) =>
    ///             await client.StartWorkflowAsync&lt;TransferWorkflow, TransferResult&gt;(
    ///                 wf => wf.RunAsync(input),
    ///                 new(id: $"transfer-{input.TransferId}", taskQueue: "my-task-queue")));
    /// </code>
    /// <para>To perform a synchronous operation (e.g., sending a signal and returning immediately):</para>
    /// <code>
    /// [NexusOperationHandler]
    /// public IOperationHandler&lt;CancelOrderInput, NoValue&gt; CancelOrder() =>
    ///     TemporalOperationHandler.FromHandleFactory&lt;CancelOrderInput, NoValue&gt;(
    ///         async (client, input) =>
    ///         {
    ///             await client.TemporalClient
    ///                 .GetWorkflowHandle($"order-{input.OrderId}")
    ///                 .SignalAsync("requestCancellation", new[] { input });
    ///             return TemporalOperationResult&lt;NoValue&gt;.SyncResult(default);
    ///         });
    /// </code>
    /// <para>Alternatively, use <see cref="TemporalOperationAttribute"/> on a method to skip the
    /// factory-function boilerplate and have the method body itself act as the start handler.</para>
    /// </remarks>
    public static class TemporalOperationHandler
    {
        /// <summary>
        /// Create an operation handler from the given start function.
        /// </summary>
        /// <typeparam name="TInput">Operation input type.</typeparam>
        /// <typeparam name="TResult">Operation result type.</typeparam>
        /// <param name="startFunc">Function invoked on every operation start. Receives a Temporal
        /// operation client and the operation input.
        /// Should return a <see cref="TemporalOperationResult{TResult}"/>.</param>
        /// <returns>Operation handler backed by Temporal.</returns>
        public static TemporalOperationHandler<TInput, TResult> FromHandleFactory<TInput, TResult>(
            Func<ITemporalNexusClient, TInput,
                Task<TemporalOperationResult<TResult>>> startFunc) =>
            new(startFunc);

        /// <summary>
        /// Create an operation handler with no input from the given start function.
        /// </summary>
        /// <typeparam name="TResult">Operation result type.</typeparam>
        /// <param name="startFunc">Function invoked on every operation start. Receives a Temporal
        /// operation client. Should return a
        /// <see cref="TemporalOperationResult{TResult}"/>.</param>
        /// <returns>Operation handler backed by Temporal.</returns>
        public static TemporalOperationHandler<NoValue, TResult> FromHandleFactory<TResult>(
            Func<ITemporalNexusClient,
                Task<TemporalOperationResult<TResult>>> startFunc) =>
            new((client, _) => startFunc(client));
    }

    /// <summary>
    /// Generic Nexus operation handler backed by Temporal. Implements
    /// <see cref="IOperationHandler{TInput, TResult}"/> and provides a composable way to map
    /// Temporal operations to Nexus operations.
    /// </summary>
    /// <typeparam name="TInput">Operation input type.</typeparam>
    /// <typeparam name="TResult">Operation result type.</typeparam>
    /// <remarks>
    /// <para>WARNING: Temporal operation handlers are experimental.</para>
    /// <para>This class supports inheritance to customize cancel behavior. Override
    /// <see cref="CancelWorkflowRunAsync"/> to change how workflow-run cancellations are handled.</para>
    /// </remarks>
    public class TemporalOperationHandler<TInput, TResult> : IOperationHandler<TInput, TResult>
    {
        private readonly Func<ITemporalNexusClient, TInput,
            Task<TemporalOperationResult<TResult>>> startFunc;

        /// <summary>
        /// Initializes a new instance of the
        /// <see cref="TemporalOperationHandler{TInput, TResult}"/> class.
        /// </summary>
        /// <param name="startFunc">Start function delegate.</param>
        public TemporalOperationHandler(
            Func<ITemporalNexusClient, TInput,
                Task<TemporalOperationResult<TResult>>> startFunc) =>
            this.startFunc = startFunc;

        /// <inheritdoc/>
        public async Task<OperationStartResult<TResult>> StartAsync(
            OperationStartContext context, TInput input)
        {
            var client = new TemporalNexusClient(context, NexusOperationExecutionContext.Current);
            var result = await startFunc(client, input).ConfigureAwait(false);
            if (result.IsSyncResult)
            {
                return OperationStartResult.SyncResult(result.SyncValue!);
            }
            return OperationStartResult.AsyncResult<TResult>(result.AsyncToken);
        }

        /// <inheritdoc/>
        public Task CancelAsync(OperationCancelContext context)
        {
            int tokenType;
            try
            {
                tokenType = NexusWorkflowRunHandle.ParseTokenType(context.OperationToken);
            }
            catch (ArgumentException e)
            {
                throw new HandlerException(HandlerErrorType.BadRequest, e.Message);
            }
            switch (tokenType)
            {
                case NexusWorkflowRunHandle.WorkflowRunOperationTokenType:
                    NexusWorkflowRunHandle.OperationToken wfToken;
                    try
                    {
                        wfToken = NexusWorkflowRunHandle.ParseToken(context.OperationToken);
                    }
                    catch (ArgumentException e)
                    {
                        throw new HandlerException(HandlerErrorType.BadRequest, e.Message);
                    }
                    if (wfToken.Namespace != NexusOperationExecutionContext.Current.Info.Namespace)
                    {
                        throw new HandlerException(HandlerErrorType.BadRequest, "Invalid namespace");
                    }
                    return CancelWorkflowRunAsync(new CancelWorkflowRunInput(wfToken.WorkflowId));
                case NexusWorkflowRunHandle.UpdateWorkflowOperationTokenType:
                    // Decode via the update-workflow handle so a malformed token (e.g. missing
                    // workflow ID or update ID) is rejected as a bad request rather than passing
                    // empty strings through to a user-supplied cancel override.
                    NexusWorkflowUpdateHandle updateHandle;
                    try
                    {
                        updateHandle = NexusWorkflowUpdateHandle.FromToken(context.OperationToken);
                    }
                    catch (ArgumentException e)
                    {
                        throw new HandlerException(HandlerErrorType.BadRequest, e.Message);
                    }
                    return CancelWorkflowUpdateAsync(
                        new CancelWorkflowUpdateInput(
                            updateHandle.WorkflowId, updateHandle.RunId, updateHandle.UpdateId));
                case NexusActivityExecutionToken.OperationTokenType:
                    NexusActivityExecutionToken.Token actToken;
                    try
                    {
                        actToken = NexusActivityExecutionToken.Parse(context.OperationToken);
                    }
                    catch (ArgumentException e)
                    {
                        throw new HandlerException(HandlerErrorType.BadRequest, e.Message);
                    }
                    if (actToken.Namespace != NexusOperationExecutionContext.Current.Info.Namespace)
                    {
                        throw new HandlerException(HandlerErrorType.BadRequest, "Invalid namespace");
                    }
                    return CancelActivityExecutionAsync(
                        new CancelActivityExecutionInput(actToken.ActivityId, actToken.RunId));
                default:
                    throw new HandlerException(
                        HandlerErrorType.BadRequest,
                        $"Unsupported token type: {tokenType}");
            }
        }

        /// <summary>
        /// Called when a cancel request is received for a workflow-run token. Override to
        /// customize cancel behavior.
        /// <para>Default behavior: cancels the underlying workflow.</para>
        /// </summary>
        /// <param name="input">Workflow-run cancel input.</param>
        /// <returns>Task for cancel completion.</returns>
        protected virtual Task CancelWorkflowRunAsync(CancelWorkflowRunInput input) =>
            NexusOperationExecutionContext.Current.TemporalClient
                .GetWorkflowHandle(input.WorkflowId).CancelAsync();

        /// <summary>
        /// Called when a cancel request is received for an update-workflow token. Override to
        /// customize cancel behavior.
        /// <para>Default behavior: throws a not-implemented handler error, as there is no default
        /// way to cancel an update-workflow operation.</para>
        /// </summary>
        /// <param name="input">Update-workflow cancel input.</param>
        /// <returns>Task for cancel completion.</returns>
        protected virtual Task CancelWorkflowUpdateAsync(CancelWorkflowUpdateInput input) =>
            throw new HandlerException(
                HandlerErrorType.NotImplemented, "cannot cancel an UpdateWorkflow operation");

        /// <summary>
        /// Called when a cancel request is received for an activity-execution token. Override to
        /// customize cancel behavior.
        /// <para>Default behavior: cancels the underlying standalone activity.</para>
        /// </summary>
        /// <param name="input">Activity-execution cancel input.</param>
        /// <returns>Task for cancel completion.</returns>
        protected virtual Task CancelActivityExecutionAsync(CancelActivityExecutionInput input) =>
            NexusOperationExecutionContext.Current.TemporalClient
                .GetActivityHandle(input.ActivityId, input.RunId).CancelAsync();
    }

    /// <summary>
    /// Input passed to
    /// <see cref="TemporalOperationHandler{TInput, TResult}.CancelWorkflowRunAsync"/>.
    /// </summary>
    /// <remarks>WARNING: Temporal operation handlers are experimental.</remarks>
    public class CancelWorkflowRunInput
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CancelWorkflowRunInput"/> class.
        /// </summary>
        /// <param name="workflowId">Workflow ID extracted from the operation token.</param>
        public CancelWorkflowRunInput(string workflowId) => WorkflowId = workflowId;

        /// <summary>
        /// Gets the workflow ID extracted from the operation token.
        /// </summary>
        public string WorkflowId { get; }
    }

    /// <summary>
    /// Input passed to
    /// <see cref="TemporalOperationHandler{TInput, TResult}.CancelWorkflowUpdateAsync"/>.
    /// </summary>
    /// <remarks>WARNING: Workflow updates as Nexus operations are experimental.</remarks>
    public class CancelWorkflowUpdateInput
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CancelWorkflowUpdateInput"/> class.
        /// </summary>
        /// <param name="workflowId">Workflow ID extracted from the operation token.</param>
        /// <param name="runId">Workflow run ID extracted from the operation token. May be empty.</param>
        /// <param name="updateId">Update ID extracted from the operation token.</param>
        public CancelWorkflowUpdateInput(string workflowId, string runId, string updateId)
        {
            WorkflowId = workflowId;
            RunId = runId;
            UpdateId = updateId;
        }

        /// <summary>
        /// Gets the workflow ID extracted from the operation token.
        /// </summary>
        public string WorkflowId { get; }

        /// <summary>
        /// Gets the workflow run ID extracted from the operation token.
        /// </summary>
        public string RunId { get; }

        /// <summary>
        /// Gets the update ID extracted from the operation token.
        /// </summary>
        public string UpdateId { get; }
    }

    /// <summary>
    /// Input passed to
    /// <see cref="TemporalOperationHandler{TInput, TResult}.CancelActivityExecutionAsync"/>.
    /// </summary>
    /// <remarks>WARNING: Standalone activities as Nexus operations are experimental.</remarks>
    public class CancelActivityExecutionInput
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CancelActivityExecutionInput"/> class.
        /// </summary>
        /// <param name="activityId">Activity ID extracted from the operation token.</param>
        /// <param name="runId">Activity run ID extracted from the operation token.</param>
        public CancelActivityExecutionInput(string activityId, string? runId)
        {
            ActivityId = activityId;
            RunId = runId;
        }

        /// <summary>
        /// Gets the activity ID extracted from the operation token.
        /// </summary>
        public string ActivityId { get; }

        /// <summary>
        /// Gets the activity run ID extracted from the operation token.
        /// </summary>
        public string? RunId { get; }
    }
}
