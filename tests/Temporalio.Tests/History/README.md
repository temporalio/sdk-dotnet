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

The fixture's client observes successful starts, signal-with-start, and
update-with-start. Collection uses concrete run IDs, fetches every history page,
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
shutdown occurs after case publication. Starts from schedules, subprocesses, or
broader-scoped fixture setup are not observed automatically.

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

Fresh histories stay available for producing- and candidate-SDK replay before
publication. Exact recipe/history repeats share a case directory. Structural
workflow/configuration dependency closure is unresolved: every case records that
reason and is retained. Assembly binary differences are not semantic equivalence
proofs. The same conservative policy applies across tests and SDK versions.
Neither payload representation nor SDK control data is erased for comparison.

## Historical SDK releases

The launcher uses Python's standard library for source/archive orchestration;
capture and replay use the .NET SDK and xUnit.

```sh
python3 scripts/history_corpus.py prepare 1.10.0
python3 scripts/history_corpus.py capture 1.10.0
# Also supported: 1.17.0 and 1.21.1
```

`prepare` reads the real release tag, extracts its original sources, and adds
only capture annotations, compatible factories, and test/build plumbing. It
creates a local `history-capture/*` SDK branch containing the backport commit.
The original test/workflow bodies are not replaced with current implementations.
Generated test projects reference the exact released NuGet SDK and its packaged
native bridge, not a current SDK rebuilt with a historical version label.
NuGet dependencies/caches and experiments remain under `build/history-corpus`.
The launcher retains prior attempts rather than overwriting them.

The historical harness pins .NET SDK `10.0.201`. Its separate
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
