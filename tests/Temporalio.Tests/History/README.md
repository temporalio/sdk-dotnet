# Local replay corpus

History capture is test infrastructure, not a public SDK API. It runs only when
`TEMPORAL_TEST_HISTORY_DIR` is set and a test has a `HistoryFact` or `HistoryTheory`
attribute. Ordinary runs do not validate factories or fetch histories.

## Opt in

Declare a public, static, zero-argument factory on the test class, returning a
`WorkflowReplayer`. The factory must reproduce the worker's workflow definitions,
converter, codec, interceptor, and other replay-relevant options. Register all
children and successor workflow types, not just the initiating workflow.

```csharp
public static WorkflowReplayer CreateHistoryReplayer() =>
    new(new WorkflowReplayerOptions().AddWorkflow<MyWorkflow>());

[History.HistoryFact(nameof(CreateHistoryReplayer))]
public async Task MyTest() { /* Existing test driver. */ }
```

`HistoryTheory` supports serializable, discovery-time rows, preserving their
individual xUnit identities and arguments. Capture fails explicitly for deferred
theory enumeration rather than treating several rows as one test case.
When rows use different replay configuration, set `FactorySelector` to a public
static method taking the original row arguments and returning the name of a
zero-argument factory. The selected concrete factory, not the selector, is saved
in each manifest. Selectors must be deterministic and side-effect free because
the inventory also evaluates them. Shared factories can be referenced as
`"Namespace.FactoryClass:Method"` within the same committed test assembly.

Commit tests, factories, scripts, and build configuration before capture. Source
identity is checked against Git, including staged changes and untracked test
sources. The test assembly's informational version must identify that exact SDK
commit; rebuild after committing.

## Capture

```sh
TEMPORAL_TEST_HISTORY_DIR="$PWD/build/history-corpus/current" \
  CARGO_BUILD_JOBS=2 dotnet test tests/Temporalio.Tests/Temporalio.Tests.csproj \
  --maxcpucount:1 --filter 'FullyQualifiedName~ReplayWorkflowAsync_SimpleRun_Succeeds'
```

The in-process runner also accepts `--export-histories=DIRECTORY`; it takes
precedence over the environment variable. Use `dotnet test` for build/test
validation.

The shared fixture starts a real local Temporal server with an automatically
assigned port. Capture rejects external-server and environment-config overrides.
Time-skipping, in-memory server substitutions, cloud services, external object
storage, and credentials are not supported.
The reviewed `ExternalStorageEndToEndTests.InMemoryStorageDriver` is a test-only
exception for local payload storage, not a server replacement or external service.
Its opt-in constructor hook snapshots original `Payload` protobuf bytes under
their unchanged claim keys. The original driver still performs storage and
retrieval; neither histories nor reference payloads are expanded or rewritten.

The fixture's client observes successful starts, signal-with-start,
update-with-start, and concrete executions in schedule descriptions' recent
actions. Schedule descriptions are observed only when the original test already
requests them; capture does not add scheduling, polling, or timing behavior.
Collection uses concrete run IDs, fetches every history page,
and recursively follows recorded child starts and continue-as-new/retry/cron
successor runs. Open histories are retained only if they include a completed
workflow task. Histories are not shortened, normalized, or rewritten; payload
bytes remain those originally recorded by the server.

Collection runs after per-case setup, test execution, and test-class cleanup.
Only passing cases publish. Failed/skipped cases contribute nothing. Collection
errors fail the test rather than silently reducing coverage.

Tests using separately constructed clients must call `HistoryCapture.Attach`
when capture is enabled, or explicitly register successful RPC/reset responses
through `HistoryCapture.Current.Value?.Record(client, workflowId, runId)`.
Before deleting executions or stopping a test-owned local server, call
`FreezeAsync` on the current collector. This snapshots and freezes all currently
known runs; subsequent starts can still be captured. Shared fixture server
shutdown occurs after case publication. Scheduled starts absent from an observed
recent-actions description, subprocess starts, and broader-scoped fixture starts
are not observed automatically.

Do not opt in tests that deliberately change workflow implementations,
intentionally fail replay, depend on mutable process-global workflow state, or
require incompatible configurations for the same workflow type. Workflow code
observing assembly/build identities requires particular care.

## Files and identity

Cases are immutable directories:

```text
<sdk-assembly-version>/<recipe-sha256>/<history-sha256>/
  manifest.json
  history.json
```

The manifest records the producing SDK assembly version/hash/MVID, full immutable
SDK source commit, xUnit case ID and display name, factory reference, test
assembly full name/hash/MVID, runtime, namespace, workflow type, workflow ID,
concrete run ID, closure status, and history checksum. Per-case capture counts
are separate files under `reports/`; summarize them separately from history
counts. A parent history does not replace replaying its children's histories.
Reports include the concrete execution IDs of omitted, non-replayable histories.

## Discovery and coverage inventory

Build the test runner with `dotnet test` and the optional managed source helper
with `dotnet test scripts/HistorySource/HistorySource.csproj`. Inventory never
builds the SDK or native bridge itself:

```sh
python3 scripts/history_inventory.py \
  --runner tests/Temporalio.Tests/bin/Debug/net10.0/Temporalio.Tests.dll \
  --source-analyzer scripts/HistorySource/bin/Debug/net10.0/HistorySource.dll \
  --output build/history-corpus/inventory \
  --capture build/history-corpus/current
```

`discovery.json` contains real xUnit IDs, definition/display names, typed row
arguments, selected factories, skips, and deferred-theory markers.
`source-inventory.json` traces client starts, schedule/Nexus entry points, helper
calls, lifecycle initialization, worker registrations, branch conditions, and
runtime loops. `inventory.json` adds exact commands, source/assembly hashes,
working-tree state, and per-case capture evidence.

Reachability is an over-approximation, not a proof that a test runs a workflow.
Review indirect entry points and compare all source start sites against case
paths. A missing factory remains `unreviewed`, not an exclusion. Supply reviewed
decisions with `--decisions FILE.json`, keyed by the exact test definition and
containing both `reason` and `evidence`. `--require-accounted` fails if potential
producers remain unreviewed or have factories without capture evidence. A
passing capture with zero replayable histories is distinct from an unrun case.
Replay receipts remain separately required; an inventory export entry does not
claim replay success.

### In-memory payload sidecars

Only the explicitly reviewed, nonfaulting original driver is supported. Each
case's `in_memory_storage` descriptor binds `in-memory-storage.json` by SHA-256;
the index binds the exact driver name/type/implementation and every
`storage/<sha256>.payload` file. Replay creates a fresh original factory and
driver for each case, verifies all files, restores those original claim keys,
and rejects missing, tampered, duplicate, ambiguous, or unsupported data. Driver
state and replay writes never carry across cases. Fault-injection drivers are
not replaced with successful stores.

Replay receipts and publication checks bind the manifest, history, index, and
all payload blobs. Snapshot identity participates in the conservative
application/configuration key. A receipt for only `history.json` and
`manifest.json` cannot authorize publication of a storage-backed case.

Historical `prepare` uses the explicitly reviewed
`HISTORICAL_PLUMBING_REVISION` in `scripts/history_corpus.py` for backported hooks
and selected factories. New current-only annotations do not silently become
mandatory on releases where those tests did not exist. Historical opt-in source
matching remains strict; advancing historical coverage requires reviewing and
updating that immutable plumbing revision. The chosen revision is recorded in
each preparation result.

Fresh histories stay available for producing- and candidate-SDK replay before
publication. Exact recipe/history repeats share a case directory. Structural
workflow/configuration dependency closure is unresolved at capture time. Capture
does not perform publication deduplication. Assembly binary differences are not
semantic equivalence proofs.

Replay isolates historical test assemblies while binding SDK references to the
SDK under test. Non-SDK dependencies are shared with the default load context
only when their full assembly identities and exact file hashes match; otherwise
their original builds remain isolated. This preserves CLR identity for identical
SDK-boundary interfaces without treating genuinely different dependency builds
as equivalent. Replay summaries record those binding choices.

### Publication planning with Core

Publication uses an explicitly supplied, already-built `core-history` executable.
Normal SDK tests, capture, and replay have no comparator dependency and never
build or download it.

Build the optional managed source-analysis helper separately with `dotnet test`;
it references Roslyn compiler assemblies supplied by the .NET SDK, not a shipped
SDK library or a native build:

```sh
dotnet test scripts/HistorySource/HistorySource.csproj --maxcpucount:1 \
  -p:UseSharedCompilation=false
```

```sh
python3 scripts/history_corpus.py publication-plan \
  build/history-corpus/fresh/1.10.0 \
  build/history-corpus/fresh/1.17.0 \
  build/history-corpus/fresh/1.21.1 \
  --core-history /path/to/prebuilt/core-history \
  --source-analyzer scripts/HistorySource/bin/Debug/net10.0/HistorySource.dll \
  --current-sdk-sha256 SHA256_OF_VALIDATED_CANDIDATE_TEMPORALIO_DLL \
  --output build/history-corpus/publication-plan.json
```

Every candidate must first have producing- and current-SDK replay receipts binding
its exact manifest/history bytes and source/assembly identity. The planner calls
`core-history fingerprint HISTORY.json ...`, consumes its JSONL results, and
records the executable checksum. Core alone owns structural history comparison;
the .NET tooling never normalizes histories or interprets SDK control data.

The plan reports Core groups and potential reductions separately from actual
duplicate decisions. A structural match alone cannot remove a case. The local
`scoped-application-source-v1` policy compares the selected committed workflow,
reachable application helpers/types, and the factory's effective registration,
converter, and interceptor configuration using resolved Roslyn symbols and
normalized application syntax. It does not execute application code.
Explicit `AddWorkflow<T>` registrations select the workflow. Unrelated test
methods/files and other registered workflows' implementation bodies need not
match; registry names/types and relevant configuration remain distinct.
Compiler behavior options, replay environment/runtime, and resolved non-SDK
dependency identities/hashes are preserved.

SDK imports identify APIs rather than pinning the implementation under test.
Producing SDK versions and test-assembly names/hashes/MVIDs remain provenance and
replay evidence, never inter-release source-equivalence keys. Unsupported dynamic
or virtual/interface application dispatch, reflection/ambient state, conditional
source, mutable static state, missing bindings, and other unproven reachability
retain cases with reasons rather than guessing at equivalence.
Core errors, missing results, and unresolved source/configuration identity retain
cases with explicit reasons. Missing validation evidence fails planning.

Plans are written outside corpus inputs; corpus files are checked again for
mutation afterward. No cases are rewritten, deleted, or published. Existing
published cases are not automatically removed. The parent publication process
must recheck the recorded case/representative checksums before applying a plan.

### Scenario selection

Opt-ins cover workflow initialization and parameter forms, timers and cancellation,
signals/queries, memo/property behavior, local and remote activity timeout and
cancellation, recursive child workflows, continue-as-new, updates and
update-with-start, semaphore/mutex scheduling, and SDK-flag-sensitive signal and
wait-condition ordering. Child families using the same logical `ChildWorkflow`
name have separate factories; their implementations must not be mixed.

Process-global replay-state tests, deliberately invalid validators/nondeterminism,
unprocessed starts without completed tasks, and tests that replace implementations
or need incompatible worker configurations are not automatically opted in.

## Historical SDK releases

The launcher uses Python's standard library for source/archive orchestration;
capture and replay use the .NET SDK and xUnit.
The latest-stable release-only preparation supports `1.23.0` with the release's
exact .NET SDK `10.0.400`. It verifies the NuGet packages' repository commits
against release tag `1.23.0`; source-checkout captures with a `1.23.0` assembly
label are not a substitute for those release packages and original test sources.
For that release, preparation backports the complete committed opt-in set rather
than the older representative worker/replayer subset. Build the syntax-based
backport tool first with
`dotnet test scripts/HistorySource/HistorySource.csproj`; it copies annotations
and compatible factories onto the original release source without copying
current test bodies, theory rows, or workflow implementations.

```sh
python3 scripts/history_corpus.py prepare 1.10.0
python3 scripts/history_corpus.py capture 1.10.0
# Also supported: 1.17.0 and 1.21.1
# Latest stable release-only set: prepare/capture 1.23.0
```

Use `capture VERSION --select REGEX` to collect a reviewed subset of the existing
opted-in original method names. The selection is only a driver filter; it never
copies current workflow implementations into historical releases. Capture reports
and retained history counts must be inspected separately, including executions
omitted for having no completed workflow task.

`prepare` reads the real release tag, extracts its original sources, and adds
only capture annotations, compatible factories, and test/build plumbing. It
creates a local `history-capture/*` SDK branch containing the backport commit.
The original test/workflow bodies are not replaced with current implementations.
Generated test projects reference the exact released NuGet SDK and its packaged
native bridge, not a current SDK rebuilt with a historical version label.
NuGet dependencies/caches and experiments remain under `build/history-corpus`.
The launcher retains prior attempts rather than overwriting them.

The older historical harnesses pin .NET SDK `10.0.201`; release `1.23.0` pins
the original release's `10.0.400`. Their separate
`history-capture.packages.lock.json` pins released SDK binaries without changing
the original source-build lockfile. Package repository commits and package hashes
are verified and recorded. Release `1.10.0` retains every original compilation
unit but sets `RunAnalyzers=false` and `RunAnalyzersDuringBuild=false` in its
temporary test project: newer diagnostic analyzers reject unrelated original
tests. Source generators, compiler errors, and test/replay failures remain active.
Other historical releases and the current SDK keep analyzers enabled.
The `1.10.0` harness leaves NuGet advisory `NU1902` visible as a warning for
original test dependency `OpenTelemetry.Api 1.4.0`
(`GHSA-g94r-2vxg-569j`); it does not update that dependency or disable auditing.

Publish these SDK backport commits through the normal review process before
publishing their corpus cases. Never place a Git bundle or repository history
in the corpus. Nothing in this tooling pushes, publishes, or edits a separate
corpus repository.

## Replay

Build the candidate runner with `dotnet test`, then replay trusted corpora:

```sh
python3 scripts/history_corpus.py replay build/history-corpus/fresh/1.10.0 \
  --runner tests/Temporalio.Tests/bin/Debug/net10.0/Temporalio.Tests.dll
```

The launcher groups cases by source revision, extracts each recorded SDK commit,
and rebuilds its original test assembly against its locked producing packages
using `dotnet test`. It verifies committed source inputs after compilation.
Workflow classes and factories come only from that assembly, never the candidate's
test classes. A separate process checks each revision with the candidate SDK.
Use `--assembly PATH_TO_ORIGINAL/Temporalio.Tests.dll` for a one-revision fast
path; its checksum must match the original producer, not just an assembly label.

Run the command with the historical runner for producing-SDK validation.
The command attempts every case, distinguishes loading from replay failures,
checks history checksums, and returns nonzero on any failure. There is no
automatic whitelist or silent skip policy. Successful runs write hash-bound
validation receipts under `build/history-corpus/validation`.

Reconstruction requires the recorded source commit in the SDK repository.
Extract it into a new workspace-local directory, restore its recorded package
configuration, and run `dotnet test` with
`-p:SourceRevisionId=RECORDED_FULL_COMMIT`. Preserve the original assembly name
and version. The runner checks these plus the embedded source revision; it
reports the actually loaded hashes/MVIDs, which may differ after recompilation.
It deliberately does not overwrite a rebuilt MVID or automatic worker build ID
with the producer's value.

Historical test assemblies load in a separate assembly context while SDK
references bind to the candidate's managed/native SDK. Replaying several source
revisions uses separate processes with each matching historical assembly.
Missing historical APIs/dependencies are explicit load failures, not permission
to rewrite workflows. Only replay trusted SDK sources: factories execute code.

```sh
python3 scripts/history_corpus.py report build/history-corpus/fresh/1.10.0
```

This reports definitions, distinct parametrized test cases, histories, producing
versions, source revisions, and unresolved equivalence cases separately.
Release `1.23.0` records its full capture destination in
`build/history-corpus/1.23.0-source.json` under `capture_directory`, keeping full
captures separate from earlier representative experiments. The committed source
audit lists all opted-in methods and flags current/release body differences;
the release bodies and theory data remain authoritative. Capture deliberately
includes original manual-protocol tests: a passing test is not itself proof that
its manually issued workflow commands can replay against a real workflow.
Keep raw replay failures explicit per case/error and exclude only those exact
non-replayable cases from publication; never replace their original workflows.

## Fresh PR replay gate

The Ubuntu SDK build leg runs the following before consulting the approved
corpus pin:

```sh
python3 scripts/history_fresh.py \
  --runner tests/Temporalio.Tests/bin/Debug/net10.0/Temporalio.Tests.dll \
  --output /path/to/new-temporary-directory
```

It discovers the full concrete opt-in enrollment from that exact test assembly,
runs those cases with `dotnet test --no-build --no-restore`, and strictly
replays every fresh replayable history with the same test/SDK binaries. It does
not use release NuGet packages, historical workflow substitutions, corpus pins,
Core comparators, secrets, deduplication, or artifact-upload steps. CI keeps
recordings and receipts under `$RUNNER_TEMP`; normal tests remain capture-off.
The existing required aggregate rejects failed, canceled, or skipped SDK build
jobs, so missing fresh replay cannot be accepted as a skipped required build.
Applicable Cloud checks remain independently required; forks need no Cloud secrets
to run fresh capture/replay.

Both PR and release call `history_capture_run.capture_and_replay`: the same
enrollment, no-rebuild collector, execution census and immediate strict
SDK-bound finalizer. The PR command is only an argument wrapper. Release differs
in SDK setup (verified package-artifact harness) and later baseline/publication
processing, not in selection or fresh replay. The
committed `capture-policy.json` records the reviewed minimum enrollment
(223 definitions / 233 instances, not a maximum) and 14 exact non-producer rows.
These tests either inspect schedule configuration or never complete a workflow
task. Each needs its own reason and concrete argument identity; a declared
non-producer unexpectedly producing a history requires policy review.

Missing/duplicate instance reports, reduced or deferred enrollment, skips,
unexplained empty producers, an entirely empty corpus, changed build identities,
incomplete concrete-run accounting, malformed payload snapshots, and any replay
failure fail the gate. Non-producer declarations never authorize a replay
failure or a publication exclusion. Every retained case is replayed before
any publication-time deduplication.

## Trusted corpus CI

`tests/Temporalio.Tests/History/corpus-pin.json` identifies the approved immutable
commit in `temporalio/sdk-history-corpus`. A missing revision is a publication
dependency, not permission to skip replay. Set it only after both the corpus
and every recorded SDK source commit are durably available upstream.

The Ubuntu CI leg reuses its already-built current SDK/native bridge, checks out
that exact corpus commit without credentials, validates the `dotnet/corpus.json`
artifact/source catalog, fetches missing source commits only from
`temporalio/sdk-dotnet`, and strictly reconstructs/replays all cases. Replay uses
the corpus's pinned `Microsoft.NETCore.App 10.0.11` runtime. It does not export
histories, start a server, or accept broad expected-failure skips.

```sh
python3 scripts/history_ci.py ref
python3 scripts/history_ci.py fetch-sources /path/to/sdk-history-corpus
python3 scripts/history_ci.py replay /path/to/sdk-history-corpus \
  --runner tests/Temporalio.Tests/bin/Debug/net10.0/Temporalio.Tests.dll
```

For prepublication wiring validation only,
`--local-validation-revision FULL_COMMIT` explicitly substitutes an exact local
corpus commit. This option is rejected when `GITHUB_ACTIONS=true`; it is not an
approved CI pin or a publication action. Do not land the SDK CI change or
enable production automation with an unset corpus pin. Draft review may leave
required pins unset, but CI must remain fail-closed until approved pins exist;
never substitute an unmerged corpus head just to make the draft green.

## Release artifact automation

`Release Publish` runs the history job after production package smoke tests.
It downloads the same verified `release-package` artifact used by publication;
the history harness references those exact packages, not SDK projects or a
rebuilt bridge. The source archive comes from the actual release SHA, including
all that release's opted-in definitions and original theory rows. Discovery and
per-instance capture reports must agree; there is no representative-case cap.

The package-only harness is recorded as an SDK commit before capture. The
recording binds histories to its real assembly identity and the verified package
SDK. Capture immediately performs the same strict fresh replay as PR CI.
Publication validation then strictly replays the approved baseline with its original
producing SDKs and the release artifact, then fresh histories with the producing
and SDK-under-test runners. Core comparison and scoped application/configuration
proof run over baseline first and the full fresh batch. Unknown comparisons
retain cases. The staged append-only corpus is replayed again when additions
exist. Raw failures stop automation; the bootstrap manual-protocol exclusions
are not an automatic release whitelist.

### Failure and release-gating policy

The history job is a **post-publication compatibility gate**, not a NuGet
publication gate. It depends on `smoke-prod`, so production packages have already
been published when it runs. `create-release-draft` independently depends on
`smoke-prod`; it can succeed even if the history job fails. A history failure
marks the overall workflow failed but neither rolls back packages nor deletes
or prevents that independent GitHub release draft.

With the production pins still unset, the job stops at its pin preflight.
After pins are approved, the shared capture/finalizer runs before publication
validation. If any of the three original manual-protocol cancellation histories
recur in the raw fresh batch, that immediate fresh producing-SDK replay exits
nonzero in the capture step. Publication validation does not start. Neither PR
nor release treats a familiar error as a pass. A later baseline, fresh, or staged
replay failure in publication validation also remains fatal.

Those exact bootstrap instances are
`WorkflowHandleTests.GetResultAsync_CanceledWithDetails_HasDetails(false)`,
`WorkflowHandleTests.GetResultAsync_CanceledWithDetails_HasDetails(true)`, and
`ExternalStorageEndToEndTests.CancellationDetail_IsOffloadedAndRetrieved`.
Their recorded failure is `Complete workflow machine does not handle this event:
HistoryEvent(id: 5, WorkflowExecutionCanceled)`. They were individually excluded
from the reviewed bootstrap corpus because their original tests manually issued
commands through `TestUtils.CancelWithDetailsAsync`, not through the registered
workflow implementation. That review does **not** authorize recurring release
exclusions or an error-substring whitelist.

After a fresh producing replay failure in the common finalizer:

- Baseline/publication validation, its additional SDK-under-test replay,
  deduplication, append staging, and staged replays do not run.
- No successful `validation.json` or additions output is produced.
- The SDK source-ref push, corpus App-token mint, and corpus publisher steps
  require successful validation and a nonempty positive additions output;
  they are skipped.
- The history job fails. Its evidence upload still runs unless canceled,
  retaining available capture metadata, raw histories and replay receipts.
  The failed step's logs contain the case errors; no failed raw case is silently
  published or counted as a successful no-op.

**Before production enablement, maintainers must confirm two decisions.** The
recommended default is to keep every raw replay failure fatal and ensure future
opted-in tests generate commands through real workflow implementations before
the release is cut. If intentionally manual-protocol tests must stay opted in,
they need a separate reviewed source/test/artifact/error-scoped exclusion policy
with explicit counts, unmatched-failure and unexpected-success checks; this
automation does not implement or assume that policy. Maintainers must also
confirm whether post-publication failure reporting is sufficient, or whether
history validation should additionally gate GitHub release-draft creation.
Changing that DAG or package-publication policy requires an explicit decision,
not a replay bypass.

Existing case files are never rewritten or removed. No additions means no
source push, credentials mint, corpus commit, or PR. Release PR branches are
idempotent by package version; reruns reuse an existing release PR. Concurrent
changes to the pinned language corpus require revalidation, while unrelated
language changes on corpus main are preserved.

Production requires:

- A full merged corpus SHA in `corpus-pin.json`. Both CI and release validation
  check that it is reachable from canonical corpus `main`; an unmerged PR head
  is not an approved production pin.
- An official published Core comparator asset in `release-tools.json`, pinned
  by release tag, exact source commit, and SHA-256. The download checks the tag
  against the canonical SDK Rust repository and verifies the binary checksum.
  Unset pins fail closed; a developer's local executable is not a production ref.
- The `history-corpus` GitHub environment and a corpus-scoped GitHub App:
  `HISTORY_CORPUS_APP_ID` repository/environment variable and
  `HISTORY_CORPUS_APP_PRIVATE_KEY` secret. Restrict the App to
  `temporalio/sdk-history-corpus` with contents/PR write. The SDK job token only
  publishes the exact validated source ref; corpus credentials are minted after
  validation and are never stored in Git remotes, files, or configuration.

Local commands are non-publishing by default:

```sh
python3 -m unittest discover -s scripts -p 'test_history_*.py' -v
dotnet test scripts/HistorySource/HistorySource.csproj
python3 scripts/history_release.py --help
python3 scripts/publish_history_corpus.py --validation /path/to/validation.json
```

`history_release.py capture` requires explicit package artifact, package version,
release SHA, source SHA and output directory. It converts the original test
project to locked package references, retains original compilation units, builds
with `dotnet test`, and runs all discovered opt-ins against the fixture-owned
local server. `validate` requires the approved corpus checkout, original fresh
capture and producer assembly, SDK-under-test runner, exact artifacts, Core
comparator and managed source analyzer. Its `--local-validation-revision`
substitution is local-only and marks the result ineligible for publication.

Only the separate publisher's `--publish-source` and `--publish-corpus` flags
perform remote writes. They use separate credential scopes. Neither path merges
a corpus PR, updates the SDK corpus pin, publishes packages, or dispatches a
release. Update the SDK pin manually after corpus review and merge.
