#!/usr/bin/env python3
"""Prepare committed release test sources and validate local .NET replay corpora."""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
STAGING = ROOT / "build/history-corpus"
TESTS = Path("tests/Temporalio.Tests")
RELEASES = ("1.10.0", "1.17.0", "1.21.1", "1.23.0")
HISTORICAL_PLUMBING_REVISION = "9a8b155c95d82c2b3f68f8c634cf0926187402b8"
FULL_PLUMBING_REVISION = "8764dc4efdacd218f4887279c916bae838b6492f"
SOURCE_INPUTS = (
    "tests", "scripts", "Directory.Build.props", "Directory.Packages.props",
    ".editorconfig", "global.json",
)


def run(*args: str, cwd: Path = ROOT, env=None) -> str:
    return subprocess.check_output(args, cwd=cwd, env=env, text=True).strip()


def sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def historical_plumbing(path: Path) -> str:
    return run("git", "show", f"{HISTORICAL_PLUMBING_REVISION}:{path.as_posix()}") + "\n"


def extract(revision: str, destination: Path) -> None:
    if not re.fullmatch("[0-9a-f]{40}", revision):
        raise ValueError("Expected a full SDK commit ID")
    if run("git", "rev-parse", "--verify", revision + "^{commit}") != revision:
        raise ValueError("Missing SDK source commit")
    destination.mkdir(parents=True, exist_ok=False)
    data = subprocess.check_output(["git", "archive", revision], cwd=ROOT)
    with tarfile.open(fileobj=io.BytesIO(data)) as archive:
        for member in archive:
            if member.isdir():
                continue
            target = destination / member.name
            if not member.isfile() or not target.resolve().is_relative_to(destination.resolve()):
                raise ValueError(f"Unsupported SDK archive member: {member.name}")
            target.parent.mkdir(parents=True, exist_ok=True)
            with archive.extractfile(member) as source, target.open("wb") as output:
                shutil.copyfileobj(source, output)
            target.chmod(member.mode & 0o777)

def backport_test_file(current: str, original: str) -> tuple[str, int]:
    factories = re.findall(
        r"    public static WorkflowReplayer \w+\(\) =>\n.*?;\n", current, re.S,
    )
    if not factories:
        raise ValueError("No committed replay factories")
    replacements = 0
    for marker, factory, between, method in re.findall(
        r"    \[History\.History(Fact|Theory)\(nameof\((\w+)\)\)\]\n"
        r"((?:    \[InlineData[^\n]*\]\n)*)"
        r"    public async Task (\w+)", current
    ):
        pattern = rf"    \[{marker}\]\n({re.escape(between)})    public async Task {method}\b"
        original, count = re.subn(
            pattern,
            rf"    [History.History{marker}(nameof({factory}))]\n"
            rf"\1    public async Task {method}", original,
        )
        if count != 1:
            raise ValueError(f"Historical opt-in not found uniquely: {method}")
        replacements += count
    declaration = re.search(r"public class \w+ : WorkflowEnvironmentTestBase\n\{", original)[0]
    original = original.replace(declaration, declaration + "\n" + "\n".join(factories), 1)
    directives = list(re.finditer(r"^using [^;\n]+;\n", original[:original.index(declaration)], re.M))
    aliases = [match for match in directives if " = " in match[0]]
    later_alias = next((match for match in aliases if match[0].split()[1] > "History"), None)
    position = later_alias.start() if later_alias else directives[-1].end()
    original = original[:position] + "using History = Temporalio.Tests.History;\n" + original[position:]
    return original, replacements


def prepare(version: str) -> None:
    if version not in RELEASES:
        raise ValueError(f"Choose a reviewed release: {RELEASES}")
    release = run("git", "rev-parse", version + "^{commit}")
    dotnet_sdk = (
        json.loads(run("git", "show", f"{release}:global.json"))["sdk"]["version"]
        if version == "1.23.0" else "10.0.201"
    )
    destination = STAGING / "sources" / version
    attempt = 1
    while destination.exists():
        destination = STAGING / "sources" / f"{version}-{attempt}"
        attempt += 1
    extract(release, destination)
    changed: set[Path] = set()
    full_release = version == "1.23.0"
    plumbing_revision = FULL_PLUMBING_REVISION if full_release else HISTORICAL_PLUMBING_REVISION

    def plumbing(path: Path) -> str:
        return run("git", "show", f"{plumbing_revision}:{path.as_posix()}") + "\n"

    def write(path: Path, contents: str) -> None:
        (destination / path).parent.mkdir(parents=True, exist_ok=True)
        (destination / path).write_text(contents)
        changed.add(path)

    for source in run("git", "ls-tree", "-r", "--name-only", plumbing_revision,
                      "--", str(TESTS / "History")).splitlines():
        path = Path(source)
        if path.suffix == ".cs":
            write(path, plumbing(path))
    write(Path("global.json"), json.dumps({
        "sdk": {"version": dotnet_sdk, "rollForward": "disable"},
    }, indent=2) + "\n")

    selected = {}
    for name in (() if full_release else ("WorkflowWorkerTests.cs", "WorkflowReplayerTests.cs")):
        path = TESTS / "Worker" / name
        current = historical_plumbing(path)
        original = (destination / path).read_text()
        original, replacements = backport_test_file(current, original)
        write(path, original)
        selected[name] = replacements

    if full_release:
        tooling = STAGING / "plumbing-sources" / plumbing_revision
        if not tooling.exists():
            extract(plumbing_revision, tooling)
        audit = destination / TESTS / "history-release-source-audit.json"
        subprocess.run([
            "dotnet", str(ROOT / "scripts/HistorySource/bin/Debug/net10.0/HistorySource.dll"),
            "--backport-release", str(destination / TESTS), str(tooling / TESTS), str(audit),
        ], check=True)
        changed.add(TESTS / audit.name)
        for item in json.loads(audit.read_text()):
            path = TESTS / item["file"]
            changed.add(path)
            selected[item["file"]] = selected.get(item["file"], 0) + 1
        path = TESTS / "Client/WorkflowHandleTests.cs"
        contents = (destination / path).read_text().replace(
            "AddWorkflow<CancelWithDetailsWorkflow>()", "AddWorkflow<KitchenSinkWorkflow>()")
        write(path, contents)
        path = TESTS / "Worker/ExternalStorageEndToEndTests.cs"
        contents = (destination / path).read_text().replace(
            "            AddWorkflow<CancelWithDetailsWorkflow>().\n", "")
        before = "        public InMemoryStorageDriver(string name) => Name = name;"
        current = plumbing(path)
        observer = re.search(
            r"        public InMemoryStorageDriver\(string name\)\n        \{.*?\n        \}",
            current, re.S,
        )[0]
        if contents.count(before) != 1:
            raise ValueError("Cannot attach release in-memory storage capture")
        write(path, contents.replace(before, observer, 1))
        path = TESTS / "Client/TemporalClientWorkflowTests.cs"
        contents = (destination / path).read_text()
        write(path, contents.replace(
            "var client = new TemporalClient(Client.Connection, newOptions);",
            "var client = History.HistoryCapture.Attach(new TemporalClient(Client.Connection, newOptions));", 1))

    path = TESTS / "WorkflowEnvironment.cs"
    original = (destination / path).read_text()
    original = original.replace(
        "    private Temporalio.Testing.WorkflowEnvironment? env;",
        "    private Temporalio.Testing.WorkflowEnvironment? env;\n"
        "    private ITemporalClient? historyClient;", 1,
    ).replace("env?.Client ?? throw", "historyClient ?? env?.Client ?? throw", 1)
    opening = "    public async Task InitializeAsync()\n    {"
    original = original.replace(opening, opening + """
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEMPORAL_TEST_HISTORY_DIR")) &&
            (Environment.GetEnvironmentVariable("TEMPORAL_TEST_CLIENT_TARGET_HOST") != null ||
             Environment.GetEnvironmentVariable("TEMPORAL_TEST_ENV_CONFIG_SERVER") != null))
        {
            throw new InvalidOperationException("History capture requires the fixture's real local Temporal server");
        }
""", 1)
    position = re.search(r"\n    public async (?:ValueTask|Task) DisposeAsync\(\)", original).start()
    closing = original[:position].rfind("    }")
    original = original[:closing] + (
        "        historyClient = History.HistoryCapture.Attach(env!);\n"
    ) + original[closing:]
    write(path, original)

    path = TESTS / "Program.cs"
    original = (destination / path).read_text()
    original = original.replace(
        "public static int Main(string[] args)",
        "public static async Task<int> Main(string[] args)", 1)
    opening = "    public static async Task<int> Main(string[] args)\n    {"
    if original.count(opening) != 1:
        raise ValueError("Cannot identify historical test runner entry point")
    write(path, original.replace(opening, opening + """
        if (args.Length > 0 && args[0] == "history-replay")
        {
            return await History.HistoryReplayCommand.RunAsync(args[1..]);
        }
""" + ("""
        if (args.Length == 2 && args[0] == "history-discover")
        {
            return await History.HistoryDiscoveryCommand.RunAsync(args[1..]);
        }
""" if full_release else ""), 1))

    # Use released SDK binaries and their native bridge without changing historical compilation units.
    path = TESTS / "Temporalio.Tests.csproj"
    project = ET.fromstring((destination / path).read_text())
    properties = project.find("PropertyGroup")
    ET.SubElement(properties, "NuGetLockFilePath").text = "history-capture.packages.lock.json"
    ET.SubElement(properties, "RestorePackagesWithLockFile").text = "true"
    if version == "1.10.0":
        ET.SubElement(properties, "RunAnalyzers").text = "false"
        ET.SubElement(properties, "RunAnalyzersDuringBuild").text = "false"
    centrally_managed = (destination / "Directory.Packages.props").exists()
    packages = []
    for group in project.findall("ItemGroup"):
        for reference in list(group.findall("ProjectReference")):
            package = Path(reference.attrib["Include"].replace("\\", "/")).stem
            group.remove(reference)
            packages.append(package)
            attributes = {"Include": package}
            if not centrally_managed:
                attributes["Version"] = f"[{version}]"
            ET.SubElement(group, "PackageReference", attributes)
        group[:] = sorted(group, key=lambda item: item.attrib.get("Include", "").lower())
    write(path, ET.tostring(project, encoding="unicode") + "\n")
    path = Path("Directory.Packages.props")
    if centrally_managed:
        central = ET.fromstring((destination / path).read_text())
        group = central.find("ItemGroup")
        for package in packages:
            ET.SubElement(group, "PackageVersion", {"Include": package, "Version": f"[{version}]"})
        group[:] = sorted(group, key=lambda item: item.attrib["Include"].lower())
        write(path, ET.tostring(central, encoding="unicode") + "\n")
    else:
        write(path, "<Project><PropertyGroup><ManagePackageVersionsCentrally>false"
              "</ManagePackageVersionsCentrally></PropertyGroup></Project>\n")
    path = Path("Directory.Build.props")
    build = (destination / path).read_text()
    if "<WarningsNotAsErrors>" not in build:
        write(path, build.replace(
            "<PropertyGroup>",
            "<PropertyGroup>\n    <WarningsNotAsErrors>$(WarningsNotAsErrors);NU1902</WarningsNotAsErrors>",
            1,
        ))
    (STAGING / "tmp").mkdir(parents=True, exist_ok=True)
    subprocess.run(
        ["dotnet", "restore", str(TESTS / "Temporalio.Tests.csproj"),
         "--disable-parallel", "--force-evaluate", "-p:UseSharedCompilation=false"],
        cwd=destination, env=package_environment(), check=True,
    )
    changed.add(TESTS / "history-capture.packages.lock.json")
    verified_packages = {}
    for package in sorted(packages):
        folder = STAGING / "nuget" / package.lower() / version
        metadata = ET.parse(folder / f"{package.lower()}.nuspec")
        repository = next(e for e in metadata.getroot().iter() if e.tag.endswith("repository"))
        if repository.attrib.get("commit") != release or repository.attrib.get("url").rstrip("/") not in {
            "https://github.com/temporalio/sdk-dotnet",
            "https://github.com/temporalio/sdk-dotnet.git",
        }:
            raise ValueError(f"Package does not identify the release SDK commit: {package}")
        verified_packages[package] = {
            "version": version,
            "source_revision": release,
            "nupkg_sha256": sha((folder / f"{package.lower()}.{version}.nupkg").read_bytes()),
        }
        origin = json.loads((folder / ".nupkg.metadata").read_text()).get("source", "")
        if origin.rstrip("/") != "https://api.nuget.org/v3/index.json":
            raise ValueError(f"Release package did not come from the public NuGet feed: {package}")
    evaluated = run(
        "dotnet", "msbuild", str(TESTS / "Temporalio.Tests.csproj"),
        "-getItem:Compile", "-nologo", "-m:1", cwd=destination, env=package_environment(),
    )
    items, _ = json.JSONDecoder().raw_decode(evaluated[evaluated.index("{"):])
    membership = sorted(item["Identity"].replace("\\", "/") for item in items["Items"]["Compile"])
    original_membership = {
        str(Path(path).relative_to(TESTS)).replace("\\", "/")
        for path in run("git", "ls-tree", "-r", "--name-only", release, "--", str(TESTS)).splitlines()
        if path.endswith(".cs")
    }
    if not original_membership.issubset(membership):
        raise ValueError("Historical harness omitted original compilation units")
    write(TESTS / "history-capture.inputs.json", json.dumps({
        "release_revision": release,
        "original_compile": sorted(original_membership),
        "harness_compile": membership,
        "packages": verified_packages,
    }, indent=2) + "\n")

    # Store backports as SDK commits, never as nested repositories or bundled Git history.
    with tempfile.TemporaryDirectory(dir=STAGING) as temporary:
        env = dict(os.environ, GIT_INDEX_FILE=str(Path(temporary) / "index"))
        run("git", "read-tree", release, env=env)
        for path in sorted(changed):
            blob = run("git", "hash-object", "-w", str(destination / path))
            run("git", "update-index", "--add", "--cacheinfo", f"100644,{blob},{path.as_posix()}", env=env)
        tree = run("git", "write-tree", env=env)
        revision = subprocess.check_output(
            ["git", "commit-tree", tree, "-p", release],
            input=f"Add opt-in history capture for {version}\n", cwd=ROOT, text=True,
        ).strip()
    branch = f"refs/heads/history-capture/{version}-{revision[:12]}"
    run("git", "update-ref", branch, revision, "0" * 40)
    result = {
        "version": version, "release_revision": release, "source_revision": revision,
        "source_directory": str(destination), "branch": branch,
        "opt_in_definitions": selected, "sdk_packages": verified_packages,
        "capture_plumbing_revision": plumbing_revision,
        "harness": {
            "dotnet_sdk": dotnet_sdk,
            "run_analyzers": version != "1.10.0",
            "source_generators": "enabled",
            "original_compilation_membership": "all original compilation units retained",
            "nuget_audit": "enabled",
            "advisory_warnings_not_errors": ["NU1902"] if version == "1.10.0" else [],
        },
    }
    if full_release:
        result["capture_directory"] = str(STAGING / "full-release" / version / revision / "fresh")
    (STAGING / f"{version}-source.json").write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps(result, indent=2))


def package_environment() -> dict[str, str]:
    (STAGING / "tmp").mkdir(parents=True, exist_ok=True)
    return dict(
        os.environ,
        NUGET_PACKAGES=str(STAGING / "nuget"),
        DOTNET_CLI_TELEMETRY_OPTOUT="1",
        DOTNET_CLI_USE_MSBUILD_SERVER="0",
        MSBUILDDISABLENODEREUSE="1",
        TMPDIR=str(STAGING / "tmp"),
    )


def capture(version: str, check_only: bool = False, selection: str | None = None) -> None:
    source = json.loads((STAGING / f"{version}-source.json").read_text())
    directory = Path(source["source_directory"])
    corpus = Path(source.get("capture_directory", STAGING / "fresh" / version))
    existing_reports = set((corpus / "reports").glob("*.json"))
    env = dict(
        package_environment(),
        TEMPORAL_HISTORY_REPOSITORY=str(ROOT),
        TEMPORAL_HISTORY_SOURCE_REVISION=source["source_revision"],
        TEMPORAL_TEST_HISTORY_DIR=str(corpus),
        TEMPORAL_HISTORY_EXPECT_SDK_VERSION=version,
    )
    selected = [
        f"FullyQualifiedName=Temporalio.Tests.Worker.{path.stem}.{method}"
        for path in (directory / TESTS / "Worker").glob("*.cs")
        for method in re.findall(
            r"\[History\.History(?:Fact|Theory)\(nameof\(\w+\)\)\]\n"
            r"(?:    \[InlineData[^\n]*\]\n)*    public async Task (\w+)",
            path.read_text(),
        )
        if selection is None or re.search(selection, method)
    ]
    if version == "1.23.0":
        audit = json.loads((directory / TESTS / "history-release-source-audit.json").read_text())
        selected = [
            "FullyQualifiedName=Temporalio.Tests." +
            ".".join(Path(item["file"]).parts[:-1]) + "." + item["method"].split("(")[0]
            for item in audit
            if selection is None or re.search(selection, item["method"])
        ]
    if not selected:
        raise ValueError("No opted-in cases match the selection")
    if check_only:
        env.pop("TEMPORAL_TEST_HISTORY_DIR", None)
        selected = ["FullyQualifiedName~Temporalio.Tests.History.HistoryCaptureTests"]
    subprocess.run(
        ["dotnet", "test", str(TESTS / "Temporalio.Tests.csproj"), "--maxcpucount:1", "--tl:off",
         "-p:UseSharedCompilation=false",
         "-p:RestoreLockedMode=true",
         f"-p:SourceRevisionId={source['source_revision']}",
         "--filter", "|".join(selected), "--logger", "trx;LogFileName=history-capture.trx"],
        cwd=directory, env=env, check=True,
    )
    if check_only:
        return
    reports = [
        json.loads(path.read_text())
        for path in set((corpus / "reports").glob("*.json")) - existing_reports
    ]
    if not reports or any(
        report["source_revision"] != source["source_revision"] or
        report["sdk_version"].split(".")[:3] != version.split(".")
        for report in reports
    ):
        raise ValueError("Capture did not produce reports with the requested SDK and committed sources")
    if not sum(report["retained"] + report["exact_duplicates"] for report in reports):
        raise ValueError("Capture produced no replayable histories")
    if not list(corpus.glob("*/*/*/manifest.json")):
        raise ValueError("Capture produced no histories")
    managed_hashes = {
        sha(path.read_bytes())
        for path in (STAGING / "nuget" / "temporalio" / version / "lib").glob("*/Temporalio.dll")
    }
    for path in corpus.glob("*/*/*/manifest.json"):
        manifest = json.loads(path.read_text())
        if manifest["source_revision"] == source["source_revision"] and \
                manifest["sdk_assembly"]["sha256"] not in managed_hashes:
            raise ValueError("Producing managed SDK does not match its verified released NuGet package")
    print(f"Captured {version}: {corpus}")


def reconstruct(revision: str) -> Path:
    destination = STAGING / "reconstructed" / revision
    attempt = 1
    while destination.exists():
        destination = STAGING / "reconstructed" / f"{revision}-{attempt}"
        attempt += 1
    extract(revision, destination)
    project = destination / TESTS / "Temporalio.Tests.csproj"
    if ET.parse(project).findall(".//ProjectReference"):
        raise ValueError("Reconstruction requires a committed released-package harness; use the exact original assembly instead")
    env = package_environment()
    env.pop("TEMPORAL_TEST_HISTORY_DIR", None)
    subprocess.run(
        ["dotnet", "test", str(TESTS / "Temporalio.Tests.csproj"), "--maxcpucount:1", "--tl:off",
         "-p:UseSharedCompilation=false", "-p:RestoreLockedMode=true",
         f"-p:SourceRevisionId={revision}",
         "--filter", "FullyQualifiedName~Temporalio.Tests.History.HistoryCaptureTests"],
        cwd=destination, env=env, check=True,
    )
    tree = subprocess.check_output(
        ["git", "ls-tree", "-r", "-z", revision, "--", *SOURCE_INPUTS], cwd=ROOT,
    )
    for entry in tree.split(b"\0"):
        if not entry:
            continue
        metadata, name = entry.split(b"\t", 1)
        data = (destination / name.decode()).read_bytes()
        actual = hashlib.sha1(b"blob " + str(len(data)).encode() + b"\0" + data).hexdigest()
        if actual != metadata.split()[2].decode():
            raise ValueError(f"Reconstructed source changed while building: {name.decode()}")
    return destination / TESTS / "bin/Debug/net10.0/Temporalio.Tests.dll"

def prepare_source_analysis(revision: str) -> Path:
    destination = STAGING / "source-analysis" / revision
    attempt = 1
    while destination.exists():
        destination = STAGING / "source-analysis" / f"{revision}-{attempt}"
        attempt += 1
    extract(revision, destination)
    project = destination / TESTS / "Temporalio.Tests.csproj"
    if ET.parse(project).findall(".//ProjectReference"):
        raise ValueError("Scoped analysis currently requires a committed package-based historical harness")
    with (destination / "analysis-restore.log").open("w") as log:
        subprocess.run(
            ["dotnet", "restore", str(TESTS / "Temporalio.Tests.csproj"), "--disable-parallel",
             "-p:RestoreLockedMode=true"],
            cwd=destination, env=package_environment(), stdout=log, stderr=subprocess.STDOUT, check=True,
        )
    evaluated = run(
        "dotnet", "msbuild", str(TESTS / "Temporalio.Tests.csproj"),
        "-t:ResolveReferences", "-getItem:Compile,ReferencePath,Using",
        "-getProperty:DefineConstants,LangVersion,Nullable,AllowUnsafeBlocks,CheckForOverflowUnderflow,Optimize",
        "-nologo", "-m:1", cwd=destination, env=package_environment(),
    )
    evaluation, _ = json.JSONDecoder().raw_decode(evaluated[evaluated.index("{"):])
    output = destination / "source-analysis.json"
    output.write_text(json.dumps({
        "source_revision": revision,
        "directory": str(destination / TESTS),
        "evaluation": evaluation,
    }, indent=2) + "\n")
    return output


def replay(
    corpus: Path, assembly: Path | None, runner: Path, runtime_version: str | None = None,
    validation_directory: Path | None = None,
) -> dict:
    from history_artifacts import case_artifacts

    manifests = sorted(corpus.glob("*/*/*/manifest.json"))
    if not manifests:
        raise ValueError("No history cases")
    before = {
        str(path.relative_to(corpus)): digest
        for manifest in manifests for path, digest in case_artifacts(manifest).items()
    }
    groups = {}
    for path in manifests:
        revision = json.loads(path.read_text())["source_revision"]
        groups[revision] = groups.get(revision, 0) + 1
    if assembly is not None:
        actual = sha(assembly.read_bytes())
        if any(json.loads(path.read_text())["test_assembly"]["sha256"] != actual for path in manifests):
            raise ValueError("Explicit assembly is not the original producing binary; omit --assembly to reconstruct committed sources")
    identities = []
    for revision, count in sorted(groups.items()):
        historical = assembly or reconstruct(revision)
        if runtime_version is not None and not re.fullmatch(r"\d+\.\d+\.\d+", runtime_version):
            raise ValueError("Expected an exact .NET runtime version")
        command = [
            "dotnet", *(["exec", "--fx-version", runtime_version] if runtime_version else []),
            str(runner.resolve()), "history-replay",
            str(corpus.resolve()), str(historical.resolve()),
        ]
        if assembly is None:
            command.append(revision)
        elif len(groups) != 1:
            raise ValueError("An explicit original assembly can replay only one source revision")
        completed = subprocess.run(
            command, text=True, stdout=subprocess.PIPE,
            cwd=historical.parents[5] if assembly is None else ROOT,
        )
        print(completed.stdout, end="")
        completed.check_returncode()
        result = json.loads(completed.stdout.splitlines()[-1])
        if result["cases"] != count or result["failures"]:
            raise ValueError("Replay did not validate every requested case")
        identities.append(result)
    after = {name: sha((corpus / name).read_bytes()) for name in before}
    if before != after:
        raise ValueError("Corpus bytes changed during validation")
    report = {
        "version": 1, "runner_sha256": sha(runner.read_bytes()),
        "files": before,
        "loaded": identities,
    }
    output = (validation_directory or STAGING / "validation") / f"{sha(json.dumps(report, sort_keys=True).encode())}.json"
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, indent=2) + "\n")
    print(f"Validation receipt: {output}")
    return report


def report(corpus: Path) -> dict:
    manifests = sorted(corpus.glob("*/*/*/manifest.json"))
    cases = [json.loads(path.read_text()) for path in manifests]
    attempts = [json.loads(path.read_text()) for path in sorted((corpus / "reports").glob("*.json"))]
    identities = attempts or cases
    result = {
        "histories": len(cases),
        "parametrized_cases": len({case["test_id"] for case in identities}),
        "definitions": len({case["test_name"].split("(")[0] for case in identities}),
        "workflow_types": len({case["workflow_type"] for case in cases}),
        "open_prefixes": sum(not case["closed"] for case in cases),
        "capture_attempt_reports": len(attempts),
        "capture_counts": {
            key: sum(attempt.get(key, 0) for attempt in attempts)
            for key in ("candidates", "retained", "exact_duplicates", "no_completed_workflow_task")
        },
        "source_revisions": sorted({case["source_revision"] for case in cases}),
        "producing_sdk_versions": sorted({case["sdk_version"] for case in cases}),
        "unresolved_cases": [
            {"case": str(path.relative_to(corpus)), **case["equivalence"]}
            for path, case in zip(manifests, cases)
        ],
    }
    print(json.dumps(result, indent=2))
    return result


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    for command in ("prepare", "capture", "check"):
        command_parser = sub.add_parser(command)
        command_parser.add_argument("version", choices=RELEASES)
        if command == "capture":
            command_parser.add_argument("--select", help="Regex selecting original opted-in method names")
    replay_parser = sub.add_parser("replay")
    replay_parser.add_argument("corpus", type=Path)
    replay_parser.add_argument("--assembly", type=Path)
    replay_parser.add_argument("--runner", type=Path, required=True)
    replay_parser.add_argument("--runtime-version", help="Exact Microsoft.NETCore.App version")
    publication = sub.add_parser("publication-plan")
    publication.add_argument("corpora", type=Path, nargs="+")
    publication.add_argument("--core-history", type=Path, required=True)
    publication.add_argument("--validation-dir", type=Path, default=STAGING / "validation")
    publication.add_argument("--current-sdk-sha256", required=True)
    publication.add_argument("--source-analyzer", type=Path, required=True)
    publication.add_argument("--case-list", type=Path, help="Explicit case paths or an earlier plan's cases")
    publication.add_argument("--output", type=Path, required=True)
    sub.add_parser("report").add_argument("corpus", type=Path)
    args = parser.parse_args()
    if args.command == "prepare":
        prepare(args.version)
    elif args.command == "capture":
        capture(args.version, selection=args.select)
    elif args.command == "check":
        capture(args.version, check_only=True)
    elif args.command == "replay":
        replay(args.corpus, args.assembly, args.runner, args.runtime_version)
    elif args.command == "publication-plan":
        from history_publication import publication_plan

        publication_plan(
            args.corpora, args.core_history, args.validation_dir, args.current_sdk_sha256,
            args.output, args.source_analyzer, prepare_source_analysis, STAGING / "source-analysis",
            args.case_list,
        )
    else:
        report(args.corpus)


if __name__ == "__main__":
    main()
