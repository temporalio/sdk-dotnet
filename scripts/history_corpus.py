#!/usr/bin/env python3
"""Reconstruct committed release test sources and validate local .NET replay corpora."""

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
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
STAGING = ROOT / "build/history-corpus"
TESTS = Path("tests/Temporalio.Tests")
SOURCE_INPUTS = (
    "tests", "scripts", "Directory.Build.props", "Directory.Packages.props",
    ".editorconfig", "global.json",
)


def run(*args: str, cwd: Path = ROOT, env=None) -> str:
    return subprocess.check_output(args, cwd=cwd, env=env, text=True).strip()


def sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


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
    publication.add_argument("--output", type=Path, required=True)
    sub.add_parser("report").add_argument("corpus", type=Path)
    args = parser.parse_args()
    if args.command == "replay":
        replay(args.corpus, args.assembly, args.runner, args.runtime_version)
    elif args.command == "publication-plan":
        from history_publication import publication_plan

        publication_plan(
            args.corpora, args.core_history, args.validation_dir, args.current_sdk_sha256,
            args.output, args.source_analyzer, prepare_source_analysis, STAGING / "source-analysis",
        )
    else:
        report(args.corpus)


if __name__ == "__main__":
    main()
