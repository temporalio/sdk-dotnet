Core: Nexus operations cancelled or timed out before starting retain their cancellation or timeout failure type even when the corresponding history event omits its failure.
Core: A Nexus operation cancelled with `NexusOperationCancellationType.Abandon` or `TryCancel` no longer fails workflow tasks with a nondeterminism or unknown sequence number error when the server later records its start or outcome.
Core: A Nexus operation cancelled with `NexusOperationCancellationType.WaitCancellationRequested` whose cancel request fails is no longer resolved a second time when it later finishes.
Core: Workflows no longer get stuck failing workflow tasks when an activity cancelled with `ActivityCancellationType.Abandon` later fails or times out.
Core: Slot gauges now reflect the current number of used and available slots after concurrent worker updates.
