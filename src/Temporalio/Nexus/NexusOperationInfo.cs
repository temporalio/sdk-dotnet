namespace Temporalio.Nexus
{
    /// <summary>
    /// Temporal-specific Nexus operation information.
    /// </summary>
    /// <param name="Namespace">Current namespace.</param>
    /// <param name="TaskQueue">Current task queue.</param>
    /// <param name="Endpoint">Endpoint this request was addressed to.</param>
    public record NexusOperationInfo(
        string Namespace,
        string TaskQueue,
        string Endpoint)
    {
        /// <summary>
        /// Gets the Nexus service handling this request.
        /// </summary>
        public string Service { get; init; } = string.Empty;

        /// <summary>
        /// Gets the Nexus operation handling this request.
        /// </summary>
        public string Operation { get; init; } = string.Empty;

        /// <summary>
        /// Gets the opaque start request ID shared by retries, if the server supplied one.
        /// This is null for a cancel request.
        /// </summary>
        public string? RequestId { get; init; }
    }
}
