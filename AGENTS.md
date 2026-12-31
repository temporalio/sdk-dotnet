# Contributor Guidance for `sdk-dotnet`

This repository provides the Temporal .NET SDK for authoring Workflows, Activities, and Nexus
Operations. Use this
document as your quick reference when submitting pull requests.

## Requirements for coding agents

- Run tests with `dotnet test`. You do not need to run `dotnet build` separately first — `dotnet test`
  builds the projects it needs. To run a single test, use
  `dotnet test --filter "FullyQualifiedName=Temporalio.Tests.Client.TemporalClientTests.ConnectAsync_Connection_Succeeds"`.
  To see logs, add `--logger "console;verbosity=detailed"`.
- Many tests are integration tests that run against a Temporal Server. They use a real Temporal
  Server or the time-skipping test server that is lazily downloaded and run as a sub-process on first
  use (see `Temporalio.Testing.WorkflowEnvironment`). No separate server setup is required for most
  tests.
- Declaration lists in config files are kept alphabetized, case-insensitively and ignoring any
  quoting. This covers `Directory.Packages.props`, each `ItemGroup` in `Directory.Build.props`,
  `.config/dotnet-tools.json`, the `[tasks.*]` blocks in `mise.toml`, and both the `updates` and
  `ignore` lists in `.github/dependabot.yml`. Insert new entries in order rather than appending
  them.
- To change a package version, edit `Directory.Packages.props` and then run
  `dotnet restore --force-evaluate` and `dotnet restore --force-evaluate scripts/release.cs`
  at the repository root to regenerate the solution and release tool `packages.lock.json`
  files, since CI restores them in locked mode. Never add a `PackageReference` or
  `VersionOverride` to a project to move a version. Dependencies of the shipped `src/*` projects
  are deliberately held at low version floors so downstream consumers are not forced forward;
  raise one only when asked to.
- The build treats warnings as errors (`TreatWarningsAsErrors`) and enables the full analyzer set
  (`AnalysisMode=AllEnabledByDefault`) plus StyleCop. A build that produces analyzer warnings will
  fail. Fix the underlying issue rather than suppressing it, unless a suppression is already the
  established pattern in `.editorconfig`.
- It is EXTREMELY IMPORTANT that any added comments should explain why something needs to be done,
  rather than what it is. Comments that simply state a fact easily understood from type signatures
  or other context should NEVER be added. Always prefer to avoid a comment unless it truly is
  clarifying something nonobvious.
- Follow [`tests/Temporalio.Tests/README.md`](tests/Temporalio.Tests/README.md) when you write or
  fix a test.
- The SDK multi-targets several frameworks (.NET Framework >= 4.6.2, .NET Core >= 3.1, .NET Standard
  >= 2.0). Be mindful that newer BCL APIs may not exist on older targets; the `.editorconfig`
  disables several analyzers for this reason. Code must compile on all targets.
- Do not interrupt builds or tests unless they are taking more than 5 minutes. The first test run
  downloads the test server, and some Workflow/integration tests are slow; it is possible to
  introduce test hangs.
- Do not extract functions for relatively simple helpers that are only used in one location.

## Building and Testing

Building requires a recent .NET 10 SDK, Rust (`cargo` on the `PATH`), and the Protobuf compiler
(`protoc` on the `PATH`), since the native bridge is built from the `sdk-core` Rust submodule. Clone
the repository recursively so the submodule is present. Install Rust via
[rustup](https://rustup.rs/) rather than a package manager: the toolchain version is pinned in
`src/Temporalio/Bridge/rust-toolchain.toml`, and only rustup honors that pin.

The following are enforced for each pull request (see `README.md`):

```bash
dotnet build                       # build all projects (also builds the Rust bridge DLL)
dotnet format --verify-no-changes  # ensure code is formatted (StyleCop + .editorconfig rules)
dotnet test                        # run unit and integration tests
dotnet pack -c Debug               # validate the public API surface (runs in the Pack target)
mise run bridge:check-sync         # confirm Bridge/Cargo.toml still mirrors the sdk-core submodule
```

To run the tests as an in-proc program (helpful for debugging native pieces and seeing full
stdout/stderr):

```bash
dotnet run --project tests/Temporalio.Tests -f net10.0            # all tests
dotnet run --project tests/Temporalio.Tests -f net10.0 -- --help  # see runner options
```

API documentation is generated with [docfx](https://dotnet.github.io/docfx/) via `mise run docs`.

The following environment variables override the test environment to run against an external server:

- `TEMPORAL_TEST_CLIENT_TARGET_HOST` – must be set for any of the variables below to apply
- `TEMPORAL_TEST_CLIENT_NAMESPACE` – required if the above is set
- `TEMPORAL_TEST_CLIENT_CERT` / `TEMPORAL_TEST_CLIENT_KEY` – optional mTLS cert/key (both or neither)

## Expectations for Pull Requests

- Format and build (with analyzers clean) before submitting.
- Ensure all tests pass locally.
- For any user-facing change, add a fragment under the appropriate category in `changelog/`.
  Choose a fun, whimsical lowercase kebab-case filename. Keep entries concise, ideally one or two
  sentences. Each nonempty line is a separate entry; omit bullet markers and keep each entry on one
  line. Start entries about experimental features with `**Experimental**: `. See
  `changelog/README.md` for categories and formatting. Internal-only changes (refactors, tests, CI, docs)
  do not need an entry. `CHANGELOG.md` contains completed releases only.
- Keep commit messages short and in the imperative mood.
- Provide a clear PR description outlining what changed and why.
- Reviewers expect new features or fixes to include corresponding tests when applicable.
- Public API changes are validated against the previously published package via
  `EnablePackageValidation`, which runs during `dotnet pack`. Most additions (new types, or new
  members on a class) are compatible and need no action, but some additions are breaking — e.g.
  adding a member to an existing public interface or an abstract member to a class breaks
  implementers. Any breaking change (a removed or altered surface, or one of these breaking
  additions) will fail validation; regenerate the baseline suppressions rather than hand-editing
  them:

  ```bash
  mise run apicompat:baseline
  ```

  Then review the diff to `src/Temporalio/CompatibilitySuppressions.xml` and keep only the intended
  entries — this repo sets `ApiCompatPermitUnnecessarySuppressions=false`, so stale suppressions are
  themselves an error. New public APIs require documentation comments (`GenerateDocumentationFile`
  is on).

## Review Checklist

Reviewers will look for:

- All builds, tests, lints, and formatting passing in CI.
    - Note that some tests cause intentional exceptions/panics. That does not mean the test failed.
      Only consider tests reported as failed by the harness to be a real problem.
- New tests covering behavior changes.
- Clear and concise code following existing style (StyleCop + `.editorconfig`).
- Documentation comments and changelog fragments for any public API changes.

## Where Things Are

- `src/` – libraries and tooling projects.
  - `src/Temporalio/` – the main SDK; its `README.md` is the user-facing usage guide and the NuGet
    package page. Notable areas:
    - `Client/` – clients for communicating with Temporal clusters
    - `Worker/` – the Worker that runs Workflows, Activities, and Nexus Operations
    - `Workflows/` – Workflow authoring API (attributes, `Workflow` static, determinism support)
    - `Activities/` – Activity authoring API and execution context
    - `Converters/` – data/payload conversion
    - `Nexus/` – Nexus Operation support
    - `Runtime/` – runtime, telemetry, and logging
    - `Testing/` – `WorkflowEnvironment` test server support
    - `Exceptions/` – Temporal exception types
    - `Api/` – generated protobuf types (do not edit by hand; see "Regenerating protos")
    - `Bridge/` – C# interop layer over the Rust core; `Bridge/sdk-core` is the Rust submodule, and
      `Bridge/Cargo.toml` is the Cargo workspace the native library is built through
  - `src/Temporalio.Api.Generator/` – tool that regenerates the `Temporalio.Api.*` proto types
  - `src/Temporalio.ApiDoc/` – docfx config for API docs
  - `src/Temporalio.Extensions.DiagnosticSource/` – `System.Diagnostics.Metrics` support
  - `src/Temporalio.Extensions.Hosting/` – dependency injection and generic-host Worker support
  - `src/Temporalio.Extensions.OpenTelemetry/` – OpenTelemetry tracing support
  - `src/Temporalio.NativeBridge/` – runs cargo on the `Bridge/Cargo.toml` workspace; the native
    library goes to the output of every project that references it, directly or not
- `tests/` – test projects.
  - `tests/Temporalio.Tests/` – the main test suite (unit + integration)
  - `tests/Temporalio.SimpleBench/`, `tests/Temporalio.SmokeTest*/` – benchmarks and smoke tests
- `Directory.Build.props` – shared MSBuild properties
- `Directory.Packages.props` – central package versions (this repo uses central package management).
- `.config/dotnet-tools.json` – pinned .NET codegen tools (ClangSharpPInvokeGenerator, docfx).
- `mise.toml` – pinned `protoc`, `nex-gen`, and `yq`, plus the `gen`/`docs`/`bridge:check-sync`
  tasks CI runs and the `apicompat:baseline`/`bridge:relock` maintenance tasks.
- `.editorconfig` – analyzer/StyleCop rule configuration and Temporal-specific overrides.
- `README.md`, `CONTRIBUTING.md` – contributor and development guide.
- `bin/`, `obj/`, `target/` – compiled output. You never need to look in here.

## Notes

- The native Rust DLL is built automatically when the project is built. `protoc` may need to be on
  the `PATH` for the Rust DLL to build.
- Workflow code must be deterministic. The "Workflow Logic Constraints" section of
  `src/Temporalio/README.md` (including ".NET Task Determinism") explains the rules and the
  Workflow-specific `.editorconfig` overrides — read it before changing Workflow internals.
- Generated code is regenerated with [mise](https://mise.jdx.dev/) tasks, which install their pinned
  tools on first run: `mise run gen` for everything, or `mise run gen:api`
  (`Temporalio.Api.*` protobuf types), `mise run gen:nexus` (system Nexus service bindings), and
  `mise run gen:interop` (bridge interop layer from the C header) individually. Regenerate and commit
  the output rather than hand-editing generated files; CI runs `mise run gen` and fails on any diff.
  `gen:interop` only works on Windows since its generator ships Windows-only native `libclang`.
- `src/Temporalio/Bridge/sdk-core` is a git submodule pointing at
  [`sdk-rust`](https://github.com/temporalio/sdk-rust); change it via the submodule, not by editing
  files in place.
- The native library is built through `src/Temporalio/Bridge/Cargo.toml`, a Cargo workspace that
  claims the submodule's `sdk-core-c-bridge` crate as a member, so that its ~500-crate dependency
  graph is pinned by `Bridge/Cargo.lock` (sdk-rust gitignores its own lockfile, being a published
  library). This matches the Python, TypeScript, and Ruby SDKs. Always build with `--locked`, and
  always run cargo from `src/Temporalio/Bridge` so `Bridge/rust-toolchain.toml` applies.
- Update the sdk-core submodule with `mise run core:update`, which also imports Core changelog
  entries as fragments. See `CONTRIBUTING.md` for Core update and release preparation instructions.
  After bumping the sdk-core submodule, re-mirror whatever changed in `sdk-core/Cargo.toml` and
  `sdk-core/rust-toolchain.toml` into `Bridge/Cargo.toml` and `Bridge/rust-toolchain.toml`, run
  `mise run bridge:check-sync` to confirm, then `mise run bridge:relock` and commit the lockfile. CI
  runs `bridge:check-sync`, and `--locked` fails the build if the lockfile is stale.
