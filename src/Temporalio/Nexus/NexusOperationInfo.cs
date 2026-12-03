using System.Threading;

namespace Temporalio.Nexus
{
    /// <summary>
    /// Temporal-specific Nexus operation information.
    /// </summary>
    /// <param name="Namespace">Current namespace.</param>
    /// <param name="TaskQueue">Current task queue.</param>
    /// <param name="Endpoint">Endpoint this request was addressed to.</param>
    /// <param name="Service">Nexus service handling this request.</param>
    /// <param name="Operation">Nexus operation handling this request.</param>
    /// <param name="RequestId">Opaque start request ID shared by retries, if the server supplied
    /// one. This is null for a cancel request.</param>
    /// <param name="CancellationToken">Token that signals cancellation of the current handler
    /// invocation. Use it to stop work within the current start or cancel handler. A request to
    /// cancel the Nexus operation itself is delivered separately to the cancel handler.</param>
    public record NexusOperationInfo(
        string Namespace,
        string TaskQueue,
        string Endpoint,
        string Service,
        string Operation,
        string? RequestId,
        CancellationToken CancellationToken);
}
