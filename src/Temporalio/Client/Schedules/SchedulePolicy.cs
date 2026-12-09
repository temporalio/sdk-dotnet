using System;
using Google.Protobuf.WellKnownTypes;
using Temporalio.Api.Enums.V1;

namespace Temporalio.Client.Schedules
{
    /// <summary>
    /// Policies of a schedule.
    /// </summary>
    public record SchedulePolicy
    {
        /// <summary>
        /// Gets the policy for what happens when an action is started while another is still
        /// running.
        /// </summary>
        public ScheduleOverlapPolicy Overlap { get; init; } = ScheduleOverlapPolicy.Skip;

        /// <summary>
        /// Gets the amount of time in the past to execute missed actions after a Temporal server
        /// is unavailable. If null, the server-configured default is used (currently one year).
        /// </summary>
        public TimeSpan? CatchupWindow { get; init; }

        /// <summary>
        /// Gets a value indicating whether to pause the schedule if an action fails or times out.
        /// </summary>
        public bool PauseOnFailure { get; init; }

        /// <summary>
        /// Gets a value indicating whether to keep the original workflow ID without appending a
        /// timestamp when an action starts a workflow.
        /// </summary>
        public bool KeepOriginalWorkflowId { get; init; }

        /// <summary>
        /// Convert from proto.
        /// </summary>
        /// <param name="proto">Proto.</param>
        /// <returns>Converted value.</returns>
        internal static SchedulePolicy FromProto(Api.Schedule.V1.SchedulePolicies proto) => new()
        {
            Overlap = proto.OverlapPolicy,
            CatchupWindow = proto.CatchupWindow?.ToTimeSpan(),
            PauseOnFailure = proto.PauseOnFailure,
            KeepOriginalWorkflowId = proto.KeepOriginalWorkflowId,
        };

        /// <summary>
        /// Convert to proto.
        /// </summary>
        /// <returns>Proto.</returns>
        internal Api.Schedule.V1.SchedulePolicies ToProto() => new()
        {
            OverlapPolicy = Overlap,
            CatchupWindow = CatchupWindow.HasValue ? Duration.FromTimeSpan(CatchupWindow.Value) : null,
            PauseOnFailure = PauseOnFailure,
            KeepOriginalWorkflowId = KeepOriginalWorkflowId,
        };
    }
}
