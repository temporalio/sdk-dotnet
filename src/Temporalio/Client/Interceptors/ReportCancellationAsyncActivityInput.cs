using Temporalio.Converters;

namespace Temporalio.Client.Interceptors
{
    /// <summary>
    /// Input for <see cref="ClientOutboundInterceptor.ReportCancellationAsyncActivityAsync" />.
    /// </summary>
    /// <param name="Activity">Activity to report cancellation.</param>
    /// <param name="Options">Options passed in to report cancellation.</param>
    /// <param name="DataConverterOverride">Data converter to use instead of client one.</param>
    /// <remarks>
    /// WARNING: This constructor may have required properties added. Do not rely on the exact
    /// constructor, only use "with" clauses.
    /// </remarks>
    public record ReportCancellationAsyncActivityInput(
        AsyncActivityHandle.Reference Activity,
        AsyncActivityReportCancellationOptions? Options,
        DataConverter? DataConverterOverride = null)
    {
        /// <summary>
        /// Gets or inits the serialization context of the Nexus operation that started the
        /// activity, if known. External storage then stores this call's payloads for that
        /// operation.
        /// </summary>
        internal ISerializationContext.Nexus? NexusSerializationContext { get; init; }
    }
}