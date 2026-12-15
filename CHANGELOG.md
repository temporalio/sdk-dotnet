<!--
High-level release notes, loosely based on Keep a Changelog.
Pending changes belong in changelog/; see changelog/README.md.
-->

# Changelog

## [1.23.0] - 2026-12-08

### Added

- **Experimental**: External storage can now read references that were encoded with the configured payload codec and marked with `__temporal_external_storage_reference` metadata.
- Plugins can report a version in worker heartbeats by implementing the new `ITemporalVersionedPlugin` interface or setting `SimplePluginOptions.Version`.
- Core: Cloud API bindings support v0.27.0, including user group memberships, projects, project-scoped custom roles, and caller rate limit operations.
- Core: Low-level Operator Service calls support namespace soft deletion, restoration, and restore progress queries.
- **Experimental**: Added `Namespace` to `StorageDriverStoreContext` and `StorageDriverSelectContext`, holding the namespace of the client or worker performing the store.
- **Experimental**: Added the `Temporalio.Extensions.Aws.SecretsManager` package, a client config extension that loads the client API key and mTLS material from AWS Secrets Manager secret IDs.
- **Experimental**: `Temporalio.Extensions.Aws.Lambda` now loads Temporal client credentials from AWS Secrets Manager when secret IDs are configured with `TEMPORAL_EXT_AWS_SECRETS_MANAGER_*` environment variables or in the TOML config.

### Changed

- Core: TLS now uses AWS-LC and prefers `X25519MLKEM768` hybrid post-quantum key exchange, with classical fallback for compatibility.
- **Experimental**: `Workflow.SignalWithStartWorkflowAsync` now defaults an omitted task queue to the caller's task queue.
- Core: Workflow task completions and failures set `resource_id` to `workflow:<workflow_id>`, on every page of a paginated completion. Activity task completions, failures, cancellations, and heartbeats set it to `workflow:<workflow_id>`, or `activity:<activity_id>` for a standalone activity. Worker heartbeats set it to `worker:<worker_grouping_key>`, the grouping key each heartbeat already reports in its host info. Proxies can identify the workflow, activity, or worker without decoding task tokens or heartbeat contents.
- Core: The error logged when worker shutdown times out waiting for slots to be released now names the task queue and how many workflow, activity, and local activity slots were still held.
- **Experimental**: The S3 storage driver now writes payloads stored without a workflow or activity target under `v0/ns/{namespace}/d/sha256/{hash}`, using the namespace of the storing client or worker (`null` when it is unknown), instead of `v0/d/sha256/{hash}`. Existing objects remain retrievable.

### :boom: Breaking Changes

- **Experimental**: Remove the generic `WorkflowOutboundInterceptor.ScheduleSystemNexusOperationAsync` hook and its public input type. System Nexus operations use only their operation-specific interceptor chain before scheduling.
- **Experimental**: `SignalWithStartWorkflowOptions` takes only the workflow ID in its constructor. Set its `TaskQueue` property to override the caller's task queue.
- **Experimental**: Nexus completion notification source context is now optional. Set `OnCompleteRequest.SourceContext` in an initializer instead of passing it to the constructor.
- Activities, workflows, and update handlers declared to return non-generic `Task` now always complete with a `binary/null` result. Previously the runtime task type was inspected, so returning a `Task<T>` recorded its value, and plain `async Task` methods recorded an empty JSON object (`{}`). To keep recording a result, declare the method as `Task<T>`.

### Fixed

- Core: Task polls now measure the 60-second grace for non-retryable errors from the first such error, not from the start of the poll. An error ending a long poll no longer stops the worker at once.
- Core: A cancellation request for an already terminated Child Workflow no longer fails the parent Workflow Task.
- Core: Canceling an external Workflow Signal whose delivery has already failed no longer fails the sending Workflow Task.
- Core: When configured to fail workflows on nondeterminism, report the failure even if replay still needs more history pages.
- Core: Workflow task heartbeats sent while a Local Activity runs now report the Workflow's versioning behavior instead of the worker's default. Previously, a Pinned Workflow on a worker defaulting to Auto-Upgrade could be moved to a new Worker Deployment Version and fail with a nondeterminism error.
- Core: Cancelling a child workflow after it has continued-as-new now requests cancellation of the child's latest run rather than the original run, so the cancellation takes effect.
- Fixed `WorkflowHandle.GetResultAsync` to retrieve and decode `CanceledFailureException.Details` when external storage or a payload codec is configured.
- **Experimental**: Standalone Nexus operations started with `UseExisting` now attach `CompletionCallbacks` to an already-running operation instead of silently dropping them.
- Schedule actions now send `WorkflowOptions.Priority` (including fairness keys) when creating or updating a schedule, and report it back when describing one, where it was previously dropped silently.
- Core: Nexus operations cancelled or timed out before starting retain their cancellation or timeout failure type even when the corresponding history event omits its failure.
- Core: A Nexus operation cancelled with `NexusOperationCancellationType.Abandon` or `TryCancel` no longer fails workflow tasks with a nondeterminism or unknown sequence number error when the server later records its start or outcome.
- Core: A Nexus operation cancelled with `NexusOperationCancellationType.WaitCancellationRequested` whose cancel request fails is no longer resolved a second time when it later finishes.
- Core: Workflows no longer get stuck failing workflow tasks when an activity cancelled with `ActivityCancellationType.Abandon` later fails or times out.
- Core: Slot gauges now reflect the current number of used and available slots after concurrent worker updates.
- Core: Replayed Local Activity timeouts now report an Activity failure with the timeout as its cause, matching live execution.
- Core: When `WorkflowNondeterminismException` is in `TemporalWorkerOptions.WorkflowFailureExceptionTypes` or `WorkflowAttribute.FailureExceptionTypes`, a workflow that fails for nondeterminism during replay now fails once with that failure. Previously, the server could refuse the completion, leaving the workflow task timing out and retrying without failing the workflow.
- Core: Calling into a worker after its shutdown has been finalized, such as completing or heartbeating an activity that finishes late, now returns an error instead of aborting the process.
- Core: Fixed replay nondeterminism errors, including from later `Workflow.Patched` calls, after the server discarded a workflow task completion, such as one that only rejected an update on the first task of a workflow started with a start delay.
- Core: Downloading an ephemeral dev or test server binary retries a transfer that breaks while the archive streams in, such as a reset connection, instead of failing the server start.
- Core: A workflow whose first workflow task completion only rejects updates, such as an update rejected during a start delay, is now evicted from the cache afterward (reason `UNSPECIFIED`), because the server may discard that completion without recording it. Previously the cached workflow kept state from initialization that history never recorded, so it could fail a later task with a nondeterminism error when another worker had handled the first recorded task.
- Core: A local activity that finishes while the SDK answers a query attached to a workflow task now records its result on the task that delivers it. This prevents replay nondeterminism when a signal or other event arrives before that task. Command-free task coalescing remains subject to [#1737](https://github.com/temporalio/sdk-rust/issues/1737).
- Preserve workflow versioning overrides when creating, describing, and updating schedules.
- Workflow `Semaphore` and `Mutex` wait cancellations now carry the caller's cancellation token.
- **Experimental**: Schedule updates now offload an unchanged inline summary or details that exceeds the storage threshold, and encode the summary and details again when the workflow ID changes.
- Fixed `GetWorkflowHandle` to set `ResultRunId` from the given run ID, so `GetResultAsync` returns the result of that run instead of the latest run of the workflow ID. With `followRuns: false`, a handle for a run that continued as new now throws `WorkflowContinuedAsNewException` instead of returning the final result.
- **Experimental**: The client now offloads header payloads through external storage, so large headers no longer push start, signal, query, update or standalone activity requests past the server's size limits.
- **Experimental**: An exception thrown by an `ExternalStorage` driver selector is now wrapped as an external storage failure, so the task reports the `EXTERNAL_STORAGE_FAILURE` cause and is counted with `failure_reason="ExternalStorageError"`.
- Fixed a `NullReferenceException` when a workflow decoded a cancelled child workflow start carrying a failure, with a payload codec that implements `IWithSerializationContext<IPayloadCodec>`.
- Fixed `WorkflowHandle.GetResultAsync` to retrieve and decode `TerminatedFailureException.Details` when external storage or a payload codec is configured.

## [1.22.0] - 2026-11-10

### Added

- Nexus operation handlers now forward inbound callback links to the workflows and signals they start, instead of dropping them.
- Nexus operation handlers now propagate their Nexus serialization context to the workflows and standalone activities they start, which use it to encode their results, failures, and (for activities) heartbeat details. Clients decode these with the context the server returns, including handles obtained by ID and standalone Nexus operation handles. Requires a server that propagates the context.
- Nexus operation handlers now propagate their Nexus serialization context to the workflow updates they send, which use it to encode their results, failures, and rejections. Update handles decode these with the context the server returns. Requires a server that propagates the context.
- Workers that don't configure poller behavior now auto-enroll in poller autoscaling when the server enables it (`frontend.pollerAutoscalingAutoEnroll`); otherwise they keep using a fixed 5-poller maximum.
- **Experimental**: `[TemporalOperation]` handler method names can now end with `Async` without changing the operation's wire name. Exact method-name matches take precedence.
- **Experimental**: Added `CompletionCallback` for attaching completion callbacks to Standalone Nexus Operations.
- **Experimental**: Added `ActivityInfo.NexusSerializationContext`. To complete a Nexus-started standalone activity asynchronously, pass it to `AsyncActivityHandle.WithSerializationContext`.
- **Experimental**: Added client environment config extensions. Profiles expose raw extension config from `profile.<name>.ext` as `ClientEnvConfig.Profile.Ext`, and `IClientConfigExtension` implementations passed via `ProfileLoadOptions.Extensions` to `ClientEnvConfig.LoadClientConnectOptions` contribute client plugins to the returned options.
- **Experimental**: External Storage is now in Public Preview: set `DataConverter.ExternalStorage` with an `IStorageDriver` to offload large payloads to an external store and retrieve them transparently. Drivers are told the workflow or activity each payload is stored for, and may receive concurrent requests. Tasks that fail on a storage error report the `EXTERNAL_STORAGE_FAILURE` cause.
- **Experimental**: Added `Temporalio.Extensions.Aws.S3Driver` package with an S3 storage driver for external storage payloads, and an optional `Temporalio.Extensions.Aws.S3Driver.AwsSdk` package with an `AWSSDK.S3` backed client.

### Changed

- Core: Poller pools now report their poller target to the server on each poll and in the worker heartbeat: the current target for autoscaling pools, the configured maximum for fixed-size pools.
- Standalone Nexus Operations are now in Public Preview. `TemporalOperationHandler` remains experimental.

### :boom: Breaking Changes

- **Experimental**: A Temporal operation handler can now send only one signal or signal-with-start per invocation through `ITemporalNexusClient.TemporalClient`; a second throws a `BadRequest` `HandlerException` unless the first failed. Signals sent through `NexusOperationExecutionContext.Current.TemporalClient` are not limited.
- **Experimental**: `NexusOperationOptions` is now sealed and can no longer be subclassed.

### Fixed

- Workflow wait conditions are no longer evaluated in a workflow task that only delivers updates and rejects all of them.
- Core: Rejection-only update tasks no longer dispatch local activities resumed from replay before validation, allowing those tasks to remain unrecorded in workflow history.
- Core: Preparing a legacy query now remains in replay mode, preventing unrecorded local activity attempts that could execute twice or leave the workflow stuck.
- Core: Preserve queued queries across workflow eviction so requests for the same run are answered instead of silently dropped.
- Core: A workflow task failure reported with the cause `WORKFLOW_TASK_FAILED_CAUSE_EXTERNAL_STORAGE_FAILURE` is now counted on `workflow_task_execution_failed` with `failure_reason="ExternalStorageError"`, matching activity failures with the storage cause. It was previously counted as `WorkflowError`.
- Core: Resource-based worker tuners now read CPU usage and quotas from standard cgroup v1 mounts. Workers on cgroup v1 systems no longer fall back to host CPU usage and admit work based on understated container load.
- Core: Downloading an ephemeral dev or test server binary now retries transient HTTP failures, such as a `503` returned while a release is rolling out, with backoff instead of failing on the first attempt.
- Core: Ephemeral dev and test servers now complete the automatic port reservation handshake on Linux and macOS before starting, preventing intermittent address-in-use errors during TCP teardown.
- Inbound Nexus links with an empty path segment, such as an empty workflow ID or run ID, are now dropped with a warning instead of being forwarded with empty identifiers.
- **Experimental**: Signals and signal-with-start calls sent through `ITemporalNexusClient.TemporalClient` in a Temporal operation handler now reuse the operation's request ID, so a retried Nexus task no longer delivers the same signal twice.

## [1.21.1] - 2026-10-30

### Security

- Update the bridge’s Rust `zip` dependency to 9.1.3 to address a security vulnerability in `zip`.

## [1.21.0] - 2026-10-20

### Added

- Added experimental Event Groups: `Workflow.CreateEventGroup` groups related history events for UI and observability using a required ID (used verbatim; omit secrets) and an optional codec-encoded label. Attach groups with `Workflow.WithEventGroups` or command-option `EventGroups`; signal and update handlers receive implicit inbound groups.
- Added `OpenTelemetryOptions.HistogramAggregation`, which can be set to `OpenTelemetryHistogramAggregation.Base2Exponential` to export OTLP histograms, including custom ones, as OpenTelemetry exponential histograms, which Prometheus-compatible backends store as native histograms. Each series gets a name suffix (`_native` by default) so it never collides with the fixed-bucket series it replaces; this mode cannot be combined with `HistogramBucketOverrides`.
- Added experimental `Endpoint`, `Operation`, and `Service` properties to the `NexusOperationHandle` class.
- Added experimental `ISerializationContext.Nexus` support for callers' inputs, results, failures, and user metadata, and handlers' inputs, synchronous results, and failures. Standalone handles use the start request's context, including already-running operations; asynchronous-operation results and handles obtained through `GetNexusOperationHandle` with only an operation ID do not use this context.
- Add experimental `ChildWorkflowOptions.VersioningOverride` for pinned, auto-upgrade, and one-time child workflow routing independently of the parent (Temporal Server 1.32.0+), `VersioningOverride.OneTime` for one-time routing on both client and child workflow starts, and `InvalidVersioningOverrideException` for invalid child overrides.
- `DevServerOptions.StartupTimeout` and `TestServerOptions.StartupTimeout` set how long a local or time-skipping `WorkflowEnvironment` waits for its server to become ready, excluding download time. The default remains five seconds.
- Added `WorkflowInfo.OriginalExecutionRunId`, the run ID recorded on the workflow execution started event. Unlike `RunId`, this value is preserved across workflow resets.

### Stabilized

- Removed experimental warnings from the core plugin APIs and client/worker plugin options.
- `DevServerOptions` and `TestServerOptions` are no longer marked unstable. They remain specific to the dev server and test server implementations and may no longer be valid if those change.

### :boom: Breaking Changes

- Core: Replay detects changes to the service or operation of scheduled Nexus operations, reporting nondeterminism while retaining compatibility with histories recorded before these checks.
- `SchedulePolicy.CatchupWindow` is now nullable and defaults to `null`. An unspecified window uses the server configured default.

### Fixed

- Fixed an exception when reading schedule policies with an unset catchup window.
- Core: A workflow task that arrives while a workflow waits on a local activity, such as a legacy query, now waits until the current workflow task is reported. Previously it replaced that workflow task ("Trying to send a new WFT for a run which already has one!"), which then timed out on the server and could leave the workflow stuck on a nondeterminism error.
- Fixed update validators being skipped when a typed client update call populated the cache before the workflow definition was created in the same process.
- Core: Worker heartbeats now report correct task-slot and poller counts when using buffered or custom metrics backends, including the .NET SDK's `CustomMetricMeter`. Previously these counts could remain `0` because heartbeat accounting depended on reading labels from backend-owned attributes.
- Core: Local activities still running when their workflow is evicted or the worker shuts down now always receive a cancellation. Local activities no longer retry ordinary failures or start-to-close timeouts after cancellation has been requested, matching non-local activities. Workflow code no longer observes a spurious local activity cancellation when its run is evicted or completes while the local activity is backing off between retries.
- Core: Workers no longer panic when evicting a workflow with buffered local activity results. Completed activations' output is recorded before eviction, without recording eviction-induced cancellations.
- Unexpected errors in workflow-internal tasks for child workflows and updates, such as a failure converter throwing while resolving a child workflow, now fail the workflow task instead of being silently lost. For queries, such errors fail only the query itself, not the workflow task.
- Core: Workers now replay workflows paused before a scheduled task starts, allowing those workflows to make progress after unpause.
- Source Link in the published symbol packages now resolves every source file, and packages are built with normalized paths so they are reproducible.
- `Temporalio.Extensions.DiagnosticSource.CustomMetricMeter` no longer throws when a tag is appended with a key that the tag set already has. The appended value now replaces the existing one.
- Core: Replay now preserves which local activity results were delivered together for newly recorded histories. This prevents local activity scheduling which was conditional on local activity resolution order from assigning recorded results to different handles. Older markers keep their existing behavior.
- `TemporalWorkerService` created with the `TemporalWorkerServiceOptions` constructor now connects using `ClientOptions` and honors `WorkerClientUpdater`. Previously it failed with a `NullReferenceException` when started.
- Prevented use-after-free errors caused by early finalization of `Temporalio.Bridge.ByteArray`.
- Core: Dev and test server startup now stops waiting at the configured deadline even if a readiness request stalls. Timeout messages include the last connection failure when available.
- Core: Workers with large workflow caches avoid unnecessary CPU usage when no workflow tasks are waiting for a cache slot.
- An activity started using the ambient `TemporalClient` directly from inside a synchronous Nexus operation handler now inherits the handler's request ID and inbound links, same as the guarded start already gets.

### Security

- Core: Ephemeral server downloads now use `zip` 9.0 for ZIP extraction, replacing the 8.x dependency [yanked upstream for security issues](https://github.com/zip-rs/zip2/issues/1075#issuecomment-6209381974).

## [1.20.0] - 2026-09-28

### Added

- Added the experimental `Temporalio.Extensions.Gcp.CloudRun.Id` package for long-lived
  Temporal workers on Google Cloud Run worker pools and services. Register a single `CloudRunIdPlugin`
  on your client's `Plugins`; it sets the worker identity from the Cloud Run instance at connect
  time (unless one is already configured), and workers created from that client inherit it.
- Added the experimental `Temporalio.Extensions.WorkflowStreams` package for durable, batched,
  offset-based publish/subscribe streams hosted by workflows, interoperable with other Temporal
  SDK Workflow Streams implementations.
- Nexus workers now decode marked Temporal System Nexus operation inputs with the System Nexus converter.
- NexusPayloadSerializer now preserves marked System Nexus envelopes while applying payload codecs only to their embedded user payloads.

### Fixed

- A failing workflow task is now reported to the server only on its first attempt, with later
  attempts left to time out. Previously `PayloadsTooLarge` failures and history fetch failures were
  re-reported on every attempt.
- The `temporal_workflow_task_execution_failed` metric is now recorded for every failed workflow
  task attempt, including attempts whose failure was not reported to the server. Its
  `failure_reason` attribute now distinguishes `GrpcMessageTooLarge`, `PayloadsTooLarge`, and
  `RequestTooLarge` on every path.
- Non-sticky workflow task polling can now use spare capacity once sticky pollers have reached
  their configured or autoscaled polling limit.
- Poller autoscaling no longer lowers its target after a poll is cancelled or times out, and a
  poller in backoff keeps its slot. Resource-exhaustion errors still lower the target.

### Changed

- Unified the Nexus link converters. The `eventType` query parameter on a link is now the short
  PascalCase name, matching the other SDKs.

## [1.19.0] - 2026-09-14

### :boom: Breaking Changes

- Renamed and removed several experimental methods and properties in Standalone Activities APIs:
  - `StartActivityOptions.StaticSummary` renamed to `Summary`.
  - `ActivityExecutionDescription.GetStaticSummaryAsync` renamed to `GetSummaryAsync`.
  - `ActivityExecution.ScheduledTime` renamed to `ScheduleTime`.
  - Removed `ActivityExecution.StateTransitionCount`.
  - Removed `ActivityExecutionDescription.LongPollToken`.
  - Removed `ActivityDescribeOptions.LongPollToken`.
- Removed the experimental `SignalWithStartWorkflowOptions.RequestId`. Request IDs for
  workflow-side signal-with-start are now assigned internally and are no longer user-settable.

### Added

- New options in `ActivityDescribeOptions` that can be used to retrieve data associated with
  activity execution, such as input and result.
- New properties and methods in `ActivityExecution` and `ActivityExecutionDescription`:
  `ExecutionTime`, `LastDeploymentVersion`, `Priority`, `RetryPolicy`, `StartDelay`,
  `TotalHeartbeatCount`, `GetLastFailureAsync`, `GetOutcomeFailureAsync`, `GetResultAsync`,
  and access to raw Proto objects from the response.
- Added operation-specific outbound workflow interceptors for Temporal System Nexus operations.
  `SignalWithStartWorkflowAsync` can now be intercepted before the existing
  `ScheduleSystemNexusOperationAsync` hook.
- Experimental Temporal transfer type conversion now supports constructed generic models whose
  attributes reference generic converter type definitions. Model type arguments close the converter
  directly in declaration order, with matching generic arity and compatible constraints required.
- Added `PayloadValidationError.CreateException`, which payload converters and codecs can use to
  report invalid Nexus operation input with structured details.
- The `temporal_activity_execution_failed` and `temporal_local_activity_execution_failed` worker
  metrics now carry a `failure_reason` attribute. Each metric is now split into one time series per
  reason, which may affect existing dashboards.
- Workflow task completions larger than the gRPC request size limit are now paginated
  automatically when the namespace supports it. Paginated workflow task completions require
  Temporal Server 1.32.0 or later.
- A Nexus operation handler that queries a workflow now attaches a link to the queried
  workflow execution on the caller's Nexus operation event. Requires Temporal Server
  1.32 or later.
- Added `LocalActivityOptions.IncludeArgumentsInMarker` to record a local activity's serialized
  arguments in its local activity marker, making them visible in workflow history. Defaults to
  false.

### Changed

- Standalone Activities are now generally available (GA). Standalone activities as Nexus operations
  remain experimental.
- A non-retryable `ApplicationFailureException` with error type `PayloadValidationError` thrown by a
  payload codec or payload converter while decoding Nexus operation input is now reported as a
  non-retryable `BadRequest` handler exception (with the application failure as its cause) instead of
  an `Internal` one. This lets a data converter signal that the input itself is invalid. The handler
  exception is reported as `Invalid operation input`, which is distinct from the `failed to decode
  Nexus operation input` message used when decoding itself fails. Application failures of any other
  error type, and retryable `PayloadValidationError` failures, keep their existing behavior.

### Fixed

- Fixed workflow-side `SignalWithStartWorkflowAsync` to participate in outbound workflow
  interception, propagate tracing headers, and apply the target workflow serialization context.
- Fixed workflow-side `SignalWithStartWorkflowAsync` payload codecs to apply the target workflow
  serialization context to System Nexus request payloads.
- Worker shutdown now drains activity completions that are still flushing their result to the
  server before finishing. Previously such a completion — typically one whose final heartbeat RPC
  was still in flight — could be permanently stranded by shutdown, so the activity's result was
  never reported and the server had to time the attempt out before retrying it.
- Workers with a small workflow cache no longer briefly stop accepting new workflows. Sticky
  workflow-task pollers could consume every workflow-cache permit and starve the non-sticky poller,
  so the worker would stop picking up new workflows until a poll timed out (up to ~60s).
- Nexus tasks are now timed out locally even when the server sends a `request-timeout` header that
  falls outside the Nexus duration grammar, such as a negative value for a task whose deadline has
  already elapsed, a sub-millisecond unit, or a multi-unit value like `1m30s`. Previously such a
  header was ignored entirely, so the handler was never told the task had timed out, and a task
  left unanswered could block worker shutdown indefinitely.
- Update-with-start calls now use the long-poll timeout instead of the normal RPC timeout, avoiding
  premature failures while waiting for an update to reach its requested stage.
- An activity failure caused by oversized final heartbeat details is now counted in the
  `temporal_activity_execution_failed` metric as `failure_reason="PayloadsTooLarge"`. Previously it
  was counted under the reason for the failure the activity itself reported, and was not counted at
  all when that failure was benign, even though a payload-limit failure was reported instead.
- Setting `PrometheusOptions.HasCounterTotalSuffix` now actually appends `_total` to counter metric
  names in the Prometheus exporter output.
- Workers now warn when autoscaling task polling encounters errors continuously for one minute.
  Repeated warnings use exponential backoff up to 15-minute intervals and stop after polling
  recovers.
- Workers no longer send worker heartbeats or appear in centralized heartbeat reports before they
  begin polling.
- Ephemeral server processes (such as those started by `WorkflowEnvironment.StartLocalAsync`) no
  longer leak when the server fails to start.
- Nexus links that point at a workflow execution rather than a specific history event were serialized
  in a form the server could not parse, so they were silently dropped from the caller's Nexus
  operation event. They now use the form `temporal:///namespaces/{ns}/workflows/{wid}/{rid}` and
  carry the optional `reason`.
- A Nexus operation backed by a workflow query now fails when the query fails or is
  rejected, rather than being retried until the operation times out.

## [1.18.0] - 2026-08-13

### :boom: Breaking Changes

- Removed the unused `NexusHandlerFailureException`; Nexus handler failures are represented by
  `NexusRpc.Handlers.HandlerException`. The SDK-created `TemporalNexusClient` implementation is now
  internal; Nexus operation handlers continue to receive its public `ITemporalNexusClient`
  interface.
- By default, workers now proactively validate outbound payload/memo sizes before sending: a field
  over the warn threshold is logged (`[TMPRL1103]` at
  `WARN`) but still sent, while a task completion over the error limit is failed retryably
  (`[TMPRL1103]` at `ERROR`) instead of sent. Previously these reached the server, which terminated
  the workflow or failed the activity non-retryably; failing retryably instead lets a corrected
  workflow or activity be redeployed and recover. Tune warn thresholds via
  `TemporalConnectionOptions.PayloadLimits`. If you use a proxy between the worker and server that
  alters the size of payloads (e.g. compression, encryption, external storage), it is advised that
  you disable size enforcement by setting `DisablePayloadErrorLimit` to `true` on the worker.
- Activity failures now include the latest heartbeat details atomically instead of force-flushing a
  throttled heartbeat first. Temporal Server 1.16.0 or newer is required to guarantee those details
  are preserved on failure; workers warn when the server does not advertise support.

### Added

- Added the experimental `Temporalio.Extensions.Gcp.CloudRun.OpenTelemetry` package, with
  OpenTelemetry helpers (metrics + tracing over OTLP to a collector sidecar) for Temporal workers
  running on Google Cloud Run. The Cloud Run and existing AWS Lambda helpers now share a
  provider-neutral configuration layer for OTLP tracing, Temporal metrics and interceptors, and
  shutdown flushing while retaining provider-specific defaults and lifecycle behavior.
- Added experimental SDK payload converter support for values and target types that expose
  Temporal transfer type conversion hooks. This lets hook-aware types delegate
  their wire representation to the configured payload converter, preserving SDK
  behavior such as serialization contexts.
- Added `TemporalWorkerOptions.MaxEagerActivityReservationsPerWorkflowTask` to configure the
  maximum number of activity slots reserved for eager execution per workflow task. Configured
  values must be positive; use `DisableEagerActivityExecution` to disable eager execution.
- Added `WorkflowEnvironment.CreateFromEnvConfigAsync` for creating test workflow environments from
  client environment configuration.
- Added the experimental `TemporalWorkerOptions.PatchActivationCallback`, allowing workers to
  decide whether a first non-replay `Workflow.Patched` call should activate a patch during rolling
  deployments.
- Support standalone activities as Nexus operations. `ITemporalNexusClient.StartActivityAsync`
  backs a Nexus operation with a standalone activity (async only). Cancellation of
  activity-execution operations can be customized by overriding
  `TemporalOperationHandler<TInput, TResult>.CancelActivityExecutionAsync`.
- Worker heartbeats now report the hosting .NET runtime and its version. Set the new
  `TemporalRuntimeOptions.DisableEnvironmentInfo` to omit all runtime, hosting, and platform
  information from heartbeats.
- Workers are now automatically enrolled into poller autoscaling when the namespace advertises the
  `poller_autoscaling_auto_enroll` capability. This only applies to poller types left at their
  default (the worker set neither a fixed poller count nor a poller behavior); explicitly configured
  pollers are left unchanged.
- Workers now log a [TMPRL1104] warning when a workflow task takes longer than 5 seconds. Set
  `TEMPORAL_WORKFLOW_TASK_DURATION_WARN_SECONDS` to change the threshold.

### Changed

- Nexus support for calling operations from workflows and handling workflow-backed operations with
  `WorkflowRunOperationHandler` is now generally available (GA). Standalone Nexus Operation and `TemporalOperationHandler`,
  including workflow updates and standalone activities as Nexus operations, remains experimental.
- User metadata fields (StaticSummary, StaticDetails, CurrentDetails, Activity Summary, Timer
  Summary) are no longer marked as experimental.
- Hardened read-only workflow context enforcement so queries, update validators, and patch activation
  callbacks cannot mutate handlers or workflow details, invoke patches, or schedule workflow work.
  Patch activation callbacks also cannot use workflow randomness or issue workflow commands.
- A `NexusRpc.Handlers.HandlerException` thrown by a payload codec or payload converter while
  decoding Nexus operation input is now propagated as-is instead of being wrapped in an `Internal`
  (codec) or `BadRequest` (converter) handler exception. This matches the existing pass-through
  behavior for `ApplicationFailureException` and lets codecs and converters control the resulting
  Nexus error type and retry behavior.

### Fixed

- Workers no longer advertise a worker control task queue unless the namespace supports worker
  heartbeats and commands and the built-in Nexus command worker is running.
- Local activity resolutions are now delivered to workflows as each activity completes instead of
  waiting for every local activity in the workflow task. This allows sequences of short local
  activities to make progress while a long-running local activity executes in parallel, while
  preserving the resolution ordering recorded in existing histories during replay.
- Try-cancel child workflows no longer cause nondeterminism when they complete or fail after their
  cancellation was requested.

### [1.17.0] - 2026-07-13

### Added

- Added experimental AWS Lambda worker support packages, including OpenTelemetry helpers for Lambda workers.
- Added experimental workflow-side `Workflow.SignalWithStartWorkflowAsync` support.

### Changed

- Changed the default `TemporalConnectionOptions.GrpcCompression` to `GrpcCompression.Gzip`, so
  connections now compress outbound requests and accept gzip-compressed responses by default. If the remote
  service does not support gzip compression, the connection is downgraded to uncompressed requests. Set it
  to `GrpcCompression.None` to opt out.

### Fixed

- Fixed `ClientEnvConfig` empty `OverrideEnvVars` handling so an explicit empty dictionary no
  longer falls back to process environment variables.
- Fixed `ClientEnvConfig` TLS-disabled profiles to preserve disabled TLS in connection options.
- OTLP metric export failures are now logged through Core telemetry when OpenTelemetry's periodic metric reader reports an export error.
- Worker heartbeat now samples host CPU/memory at the heartbeat interval (only when enabled) rather than every 100ms.
### Added

- Added the `[TemporalOperation]` attribute for declaring a Temporal-backed Nexus operation start
  handler directly on a method within a `[NexusServiceHandler]` class. It is mutually
  exclusive with `[NexusOperationHandler]` on the same method.

### [1.16.0] - 2026-07-01

### Added

- Added `TemporalConnectionOptions.GrpcCompression` to control transport-level gRPC compression for
  all calls made over the connection. Use `GrpcCompression.Gzip` to compress or `GrpcCompression.None`
  to opt out. The default is `GrpcCompression.None`.
- Nexus operation link propagation. When a Nexus operation handler issues an outbound RPC (signal,
  signal-with-start, or starting a workflow), the inbound Nexus request links are now forwarded onto
  the target workflow so its history events link back to the caller, and the link the server returns
  for that event is attached to the caller workflow's Nexus operation history event. This makes the
  caller and callee mutually navigable in the UI for both workflow-based and standalone Nexus
  operations.
- Exposed `BackoffStartInterval` for continue-as-new, to allow the new workflow to start after a delay.

### Changed

- Reduced CPU usage of type-safe calls (e.g. `ExecuteChildWorkflowAsync(wf => wf.RunAsync(arg))`)
  by evaluating non-constant arguments via expression interpretation instead of full IL compilation, when supported by the runtime.
- Support workflow updates as Nexus operations. `ITemporalNexusClient.StartWorkflowUpdateAsync`
  backs a Nexus operation with a workflow update (async only, `WorkflowUpdateStage.Accepted`).
  Cancellation of update-workflow operations can be customized by overriding
  `TemporalOperationHandler<TInput, TResult>.CancelWorkflowUpdateAsync`.
