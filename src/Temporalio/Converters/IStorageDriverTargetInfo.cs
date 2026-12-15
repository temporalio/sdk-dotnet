#pragma warning disable CA1724 // We don't care that Workflow/Activity/Nexus clash with API namespace

namespace Temporalio.Converters
{
    /// <summary>
    /// The workflow, activity or Nexus operation a payload is being stored on behalf of, made
    /// available to <see cref="IStorageDriver.StoreAsync" /> so drivers can organize storage by
    /// execution. The implementations used by the SDK are <see cref="Workflow" />,
    /// <see cref="Activity" /> and <see cref="Nexus" />. More may be added, so drivers must handle
    /// an implementation they do not know.
    /// </summary>
    /// <remarks>
    /// A target is not always known, so drivers must handle a null target and null members. The
    /// target execution may also already be closed, so drivers must not assume it is still running
    /// or tie the lifetime of stored payloads to it.
    /// </remarks>
    /// <remarks>
    /// WARNING: This API is experimental and may change in the future.
    /// </remarks>
    public interface IStorageDriverTargetInfo
    {
        /// <summary>
        /// Target for payloads stored on behalf of a workflow. Also used for workflow activities,
        /// which store against their owning workflow rather than themselves.
        /// </summary>
        /// <param name="Namespace">Workflow namespace.</param>
        /// <param name="WorkflowId">Workflow ID, if known.</param>
        /// <param name="RunId">Run ID, if known. Unset when the run is not yet determined, e.g. when
        /// starting a child workflow or continuing as new.</param>
        /// <param name="WorkflowType">Workflow type, if known.</param>
        /// <remarks>
        /// WARNING: This constructor may have required properties added. Do not rely on the exact
        /// constructor, only use "with" clauses.
        /// </remarks>
        public sealed record Workflow(
#pragma warning disable CA1716 // We're ok with Namespace identifier here
            string Namespace,
#pragma warning restore CA1716
            string? WorkflowId,
            string? RunId,
            string? WorkflowType) : IStorageDriverTargetInfo;

        /// <summary>
        /// Target for payloads stored on behalf of a standalone activity.
        /// </summary>
        /// <param name="Namespace">Activity namespace.</param>
        /// <param name="ActivityId">Activity ID, if known.</param>
        /// <param name="RunId">Run ID, if known.</param>
        /// <param name="ActivityType">Activity type, if known.</param>
        /// <remarks>
        /// WARNING: This constructor may have required properties added. Do not rely on the exact
        /// constructor, only use "with" clauses.
        /// </remarks>
        public sealed record Activity(
#pragma warning disable CA1716 // We're ok with Namespace identifier here
            string Namespace,
#pragma warning restore CA1716
            string? ActivityId,
            string? RunId,
            string? ActivityType) : IStorageDriverTargetInfo;

        /// <summary>
        /// Target for payloads stored on behalf of a Nexus operation. The caller and the handler of
        /// an operation can be in different namespaces, so the operation is identified by its
        /// endpoint rather than a namespace.
        /// </summary>
        /// <param name="Endpoint">Nexus endpoint name, if known.</param>
        /// <param name="Service">Nexus service name, if known.</param>
        /// <param name="Operation">Nexus operation name, if known.</param>
        /// <remarks>
        /// WARNING: This constructor may have required properties added. Do not rely on the exact
        /// constructor, only use "with" clauses.
        /// </remarks>
        /// <remarks>
        /// WARNING: This API is experimental and may change in the future.
        /// </remarks>
        public sealed record Nexus(
            string? Endpoint,
            string? Service,
            string? Operation) : IStorageDriverTargetInfo
        {
            /// <summary>
            /// Create the target for payloads of the operation a serialization context describes.
            /// </summary>
            /// <param name="context">Serialization context of the operation.</param>
            /// <returns>Storage target.</returns>
            /// <remarks>
            /// An endpoint that was not provided is empty in the context, but a target field that
            /// is not known is null.
            /// </remarks>
            internal static Nexus FromSerializationContext(ISerializationContext.Nexus context) =>
                new(
                    string.IsNullOrEmpty(context.Endpoint) ? null : context.Endpoint,
                    context.Service,
                    context.Operation);
        }
    }
}
