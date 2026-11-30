using System;

namespace Temporalio.Nexus
{
    /// <summary>
    /// Marks a method on a class with a
    /// <see cref="NexusRpc.Handlers.NexusServiceHandlerAttribute"/> as a Temporal-backed Nexus
    /// operation start handler. The method is invoked directly on every operation start rather
    /// than acting as an operation handler factory.
    /// </summary>
    /// <remarks>
    /// <para>WARNING: Nexus support is experimental.</para>
    /// <para>The instance method receives an <see cref="ITemporalNexusClient"/> followed by the
    /// operation input, if any. Return <c>TResult</c> or <c>Task&lt;TResult&gt;</c> to complete the
    /// operation immediately. Use <c>void</c> or <see cref="System.Threading.Tasks.Task"/> for an
    /// operation with no result. Return <c>Task&lt;TemporalOperationResult&lt;TResult&gt;&gt;</c> to
    /// supply an explicit synchronous result or an asynchronous operation token.</para>
    /// <para>Cancel calls are handled by the built-in
    /// <see cref="TemporalOperationHandler{TInput, TResult}"/> logic (typically canceling the
    /// underlying workflow).</para>
    /// <para>Use <see cref="NexusOperationExecutionContext.Current"/> to read invocation metadata
    /// from <see cref="NexusOperationExecutionContext.Info"/> and observe invocation cancellation
    /// through <see cref="NexusOperationExecutionContext.CancellationToken"/>.</para>
    /// <para>This attribute is mutually exclusive with
    /// <see cref="NexusRpc.Handlers.NexusOperationHandlerAttribute"/> on the same method. The
    /// operation this method handles is matched by C# method name to the corresponding
    /// <see cref="NexusRpc.NexusOperationAttribute"/> method on the service interface. An exact
    /// match takes precedence. If no exact match exists and the handler method name ends with
    /// <c>Async</c>, the SDK removes this suffix before matching again. This does not change
    /// the operation's wire name.</para>
    /// <para>Example:</para>
    /// <code>
    /// [NexusServiceHandler(typeof(ITransferService))]
    /// public class TransferServiceImpl
    /// {
    ///     [TemporalOperation]
    ///     public Task&lt;TemporalOperationResult&lt;TransferResult&gt;&gt; DoSomethingAsync(
    ///         ITemporalNexusClient client, TransferInput input) =&gt;
    ///         client.StartWorkflowAsync(
    ///             (TransferWorkflow wf) =&gt; wf.RunAsync(input),
    ///             new() { Id = $"transfer-{input.TransferId}" });
    /// }
    /// </code>
    /// </remarks>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class TemporalOperationAttribute : Attribute
    {
    }
}
