using System.Collections.Generic;
using NexusRpc;

namespace Temporalio.Worker
{
    /// <summary>
    /// Input nexgen-generated code passes to <c>WorkflowInstance</c> to schedule a System Nexus
    /// operation after its operation-specific interceptor chain has run.
    /// </summary>
    /// <param name="Service">System Nexus service name.</param>
    /// <param name="Operation">System Nexus operation definition.</param>
    /// <param name="Arg">Generated request argument.</param>
    /// <param name="Headers">Nexus headers, if any.</param>
    /// <remarks>
    /// This is not an interceptor input. Its shape is fixed by nexgen's output, which is why
    /// <paramref name="Headers"/> and the request/response types on <paramref name="Operation"/>
    /// are carried even though nothing reads them.
    /// </remarks>
    internal record ScheduleSystemNexusOperationInput(
        string Service,
        OperationDefinition Operation,
        object? Arg,
        IDictionary<string, string>? Headers);
}
