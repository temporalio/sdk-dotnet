#!/usr/bin/env python3
"""Replay an immutable, trusted .NET corpus. Never starts a server or exports histories."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess

from history_artifacts import case_artifacts, unique_object
import history_corpus


ROOT = Path(__file__).resolve().parents[1]
PIN = ROOT / "tests/Temporalio.Tests/History/corpus-pin.json"
CORPUS_REPOSITORY = "temporalio/sdk-history-corpus"
SOURCE_REPOSITORY = "https://github.com/temporalio/sdk-dotnet.git"


def commit(value):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{40}", value):
        raise ValueError("A full immutable commit ID is required")
    return value


def read_pin(local_revision=None):
    pin = json.loads(PIN.read_text(), object_pairs_hook=unique_object)
    if pin.get("version") != 1 or pin.get("repository") != CORPUS_REPOSITORY or \
            pin.get("source_repository") != SOURCE_REPOSITORY or pin.get("directory") != "dotnet":
        raise ValueError("Unsupported trusted corpus pin")
    if local_revision is not None:
        if os.environ.get("GITHUB_ACTIONS") == "true":
            raise ValueError("Local validation pin substitution is prohibited in CI")
        pin["revision"] = commit(local_revision)
    if pin.get("revision") is None:
        raise ValueError("Required .NET corpus pin is pending publication; set the approved corpus commit before landing")
    commit(pin["revision"])
    return pin


def git(*args, cwd=ROOT):
    return subprocess.check_output(["git", *args], cwd=cwd, text=True).strip()


def validate_checkout(checkout, pin):
    checkout = checkout.resolve()
    if git("rev-parse", "HEAD", cwd=checkout) != pin["revision"]:
        raise ValueError("Corpus checkout does not match the approved immutable pin")
    if git("status", "--porcelain", "--untracked-files=all", cwd=checkout):
        raise ValueError("Corpus checkout has uncommitted or untracked changes")
    directory = checkout / pin["directory"]
    catalog = json.loads((directory / "corpus.json").read_text(), object_pairs_hook=unique_object)
    if catalog.get("version") != 1 or \
            catalog.get("source_repository") != SOURCE_REPOSITORY or catalog.get("runtime_version") != "10.0.11":
        raise ValueError("Unsupported .NET corpus catalog")
    sources = catalog.get("sources", [])
    if not sources:
        raise ValueError("Corpus catalog has no pinned source revisions")
    revisions = {commit(source["revision"]) for source in sources}
    sdk_versions = {
        source["revision"]: source.get("sdk_version", source["release"] + ".0")
        for source in sources
    }
    files = catalog.get("files", {})
    if not files:
        raise ValueError("Empty corpus artifact catalog")
    for name, expected in files.items():
        path = directory / name
        if not path.resolve().is_relative_to(directory.resolve()) or path.is_symlink():
            raise ValueError(f"Corpus artifact escapes its trusted directory: {name}")
        if hashlib.sha256(path.read_bytes()).hexdigest() != expected:
            raise ValueError(f"Corpus artifact checksum mismatch: {name}")
    manifests = sorted(directory.glob("*/*/*/manifest.json"))
    if not manifests or len(manifests) != catalog.get("case_count"):
        raise ValueError("Corpus case count is empty or differs from the pinned catalog")
    used = set()
    for path in manifests:
        manifest = json.loads(path.read_text(), object_pairs_hook=unique_object)
        if manifest.get("source_revision") not in revisions or \
                manifest.get("sdk_version") != sdk_versions.get(manifest.get("source_revision")) or \
                manifest.get("workflow_environment") != "local":
            raise ValueError(f"Unexpected source, producing SDK, or environment: {path}")
        used.add(manifest["source_revision"])
        for artifact, digest in case_artifacts(path).items():
            if files.get(str(artifact.relative_to(directory))) != digest:
                raise ValueError(f"Uncatalogued replay artifact: {artifact}")
    if used != revisions:
        raise ValueError("Catalog source list does not match its cases")
    return directory, catalog


def require_approved(checkout, pin):
    subprocess.run(
        ["git", "fetch", "--no-tags", "https://github.com/temporalio/sdk-history-corpus.git",
         "refs/heads/main"], cwd=checkout, check=True,
    )
    subprocess.run(
        ["git", "merge-base", "--is-ancestor", pin["revision"], "FETCH_HEAD"],
        cwd=checkout, check=True,
    )


def fetch_sources(catalog):
    for source in catalog["sources"]:
        revision = commit(source["revision"])
        exists = subprocess.run(
            ["git", "cat-file", "-e", revision + "^{commit}"], cwd=ROOT,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        ).returncode == 0
        if not exists:
            subprocess.run(
                ["git", "fetch", "--no-tags", SOURCE_REPOSITORY, revision], cwd=ROOT, check=True,
            )
        if git("rev-parse", "--verify", revision + "^{commit}") != revision:
            raise ValueError("Recorded SDK source revision is unavailable")


def replay(directory, runner, runtime_version="10.0.11"):
    if os.environ.get("TEMPORAL_TEST_HISTORY_DIR"):
        raise ValueError("Live history export must be disabled for corpus replay")
    before = {
        path: digest for manifest in directory.glob("*/*/*/manifest.json")
        for path, digest in case_artifacts(manifest).items()
    }
    expected_sdk = hashlib.sha256((runner.parent / "Temporalio.dll").read_bytes()).hexdigest()
    report = history_corpus.replay(directory, None, runner, runtime_version)
    if not report["loaded"] or any(
        item["sdk_assembly"]["sha256"] != expected_sdk for item in report["loaded"]
    ):
        raise ValueError("Replay did not load the current SDK under test")
    if any(hashlib.sha256(path.read_bytes()).hexdigest() != digest for path, digest in before.items()):
        raise ValueError("Pinned corpus bytes changed during replay")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--local-validation-revision", help="Explicit local-only substitute for a not-yet-published corpus commit")
    sub = parser.add_subparsers(dest="command", required=True)
    ref = sub.add_parser("ref")
    ref.add_argument("--github-output", type=Path)
    for operation in ("validate", "fetch-sources", "replay"):
        command = sub.add_parser(operation)
        command.add_argument("checkout", type=Path)
        if operation == "replay":
            command.add_argument("--runner", type=Path, required=True)
    args = parser.parse_args()
    pin = read_pin(args.local_validation_revision)
    if args.command == "ref":
        print(pin["revision"])
        if args.github_output:
            with args.github_output.open("a") as output:
                output.write(f"sha={pin['revision']}\n")
        return
    directory, catalog = validate_checkout(args.checkout, pin)
    if args.local_validation_revision is None:
        require_approved(args.checkout, pin)
    if args.command in {"fetch-sources", "replay"}:
        fetch_sources(catalog)
    if args.command == "replay":
        replay(directory, args.runner.resolve(), catalog["runtime_version"])
    print(f"Validated {catalog['case_count']} pinned .NET cases at {pin['revision']}")


if __name__ == "__main__":
    main()
