Core: Task polls now measure the 60-second grace for non-retryable errors from the first such error, not from the start of the poll. An error ending a long poll no longer stops the worker at once.
Core: A failed History fetch for an uncached legacy query no longer sends its token to the Workflow Task failure RPC, which the server rejects.
Core: Avoid an extra task poll when shutdown races with a task slot becoming available.
Core: A cancellation request for an already terminated Child Workflow no longer fails the parent Workflow Task.
Core: Canceling an external Workflow Signal whose delivery has already failed no longer fails the sending Workflow Task.
Core: When configured to fail workflows on nondeterminism, report the failure even if replay still needs more history pages.
Core: Workflow task heartbeats sent while a Local Activity runs now report the Workflow's versioning behavior instead of the worker's default. Previously, a Pinned Workflow on a worker defaulting to Auto-Upgrade could be moved to a new Worker Deployment Version and fail with a nondeterminism error.
Core: Cancelling a child workflow after it has continued-as-new now requests cancellation of the child's latest run rather than the original run, so the cancellation takes effect.
