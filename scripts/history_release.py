#!/usr/bin/env python3
"""Validate release-artifact histories and prepare an append-only corpus candidate."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import urllib.request
import zipfile

import history_ci as ci
import history_corpus as corpus
from history_artifacts import case_artifacts, digest, unique_object
from history_publication import publication_plan
from history_release_prepare import prepare


TOOLS = corpus.ROOT / "tests/Temporalio.Tests/History/release-tools.json"


def tool_pin():
    pin = json.loads(TOOLS.read_text(), object_pairs_hook=unique_object)
    if pin.get("version") != 1 or pin.get("repository") != "temporalio/sdk-rust":
        raise ValueError("Unsupported comparator repository")
    ci.commit(pin.get("source_revision"))
    if not isinstance(pin.get("release_tag"), str) or not re.fullmatch(r"[A-Za-z0-9._-]+", pin["release_tag"]) or \
            not re.fullmatch(r"[0-9a-f]{64}", pin.get("sha256") or ""):
        raise ValueError("Published Core comparator release/tag/checksum pin is required before landing")
    if pin.get("asset") != "core-history-linux-x64":
        raise ValueError("Unsupported comparator asset")
    return pin


def download_comparator(output):
    pin = tool_pin()
    remote = subprocess.check_output(
        ["git", "ls-remote", "--exit-code", "https://github.com/temporalio/sdk-rust.git",
         f"refs/tags/{pin['release_tag']}", f"refs/tags/{pin['release_tag']}^{{}}"], text=True,
    )
    refs = dict(line.split()[::-1] for line in remote.splitlines())
    revision = refs.get(f"refs/tags/{pin['release_tag']}^{{}}", refs.get(f"refs/tags/{pin['release_tag']}"))
    if revision != pin["source_revision"]:
        raise ValueError("Published comparator tag does not match the approved source revision")
    url = f"https://github.com/{pin['repository']}/releases/download/{pin['release_tag']}/{pin['asset']}"
    with urllib.request.urlopen(url, timeout=120) as response:
        data = response.read()
    if hashlib.sha256(data).hexdigest() != pin["sha256"]:
        raise ValueError("Published comparator checksum mismatch")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(data)
    output.chmod(0o755)


def snapshot(directory):
    return {
        path.relative_to(directory).as_posix(): value
        for manifest in directory.glob("*/*/*/manifest.json")
        for path, value in case_artifacts(manifest).items()
    }


def strict_replay(directory, assembly, runner, runtime):
    expected = digest(runner.parent / "Temporalio.dll")
    report = corpus.replay(directory, assembly, runner, runtime)
    if digest(runner.parent / "Temporalio.dll") != expected or not report["loaded"] or any(
        item["sdk_assembly"]["sha256"] != expected for item in report["loaded"]
    ):
        raise ValueError("Replay loaded an SDK other than the requested runner SDK")
    return report


def verify_artifact_sdk(packages, producer, fresh, version, revision):
    managed = set()
    native = set()
    from history_release_prepare import package_feed

    # The package metadata was checked during preparation. Recheck at validation
    # so a changed input artifact cannot validate somebody else's capture.
    with tempfile.TemporaryDirectory(dir=corpus.STAGING) as temporary:
        package_feed(packages, Path(temporary) / "feed", version, revision)
    for path in packages.rglob("*.nupkg"):
        with zipfile.ZipFile(path) as archive:
            for name in archive.namelist():
                if name.startswith("lib/") and name.endswith("/Temporalio.dll"):
                    managed.add(hashlib.sha256(archive.read(name)).hexdigest())
                if name.startswith("runtimes/") and "sdk_core_c_bridge" in name:
                    native.add(hashlib.sha256(archive.read(name)).hexdigest())
    actual = digest(producer.parent / "Temporalio.dll")
    if actual not in managed:
        raise ValueError("Producer did not load the actual release artifact SDK")
    native_files = [p for p in producer.parent.rglob("*sdk_core_c_bridge*") if p.is_file()]
    if not native_files or not native or any(digest(p) not in native for p in native_files):
        raise ValueError("Producer native bridge does not match the release artifact")
    for path in fresh.glob("*/*/*/manifest.json"):
        manifest = json.loads(path.read_text())
        if manifest["sdk_assembly"]["sha256"] != actual or manifest["test_assembly"]["sha256"] != digest(producer):
            raise ValueError("Fresh capture is not bound to the verified release producer")
    return actual


def append_candidate(baseline, fresh, plan, output):
    if output.exists():
        raise ValueError("Candidate output must not already exist")
    shutil.copytree(baseline, output)
    additions = []
    entries = {Path(item["case"]).resolve(): item for item in plan["cases"]}
    for manifest in sorted(fresh.glob("*/*/*/manifest.json")):
        entry = entries[manifest.resolve()]
        artifacts = case_artifacts(manifest)
        if any(entry["artifact_files"].get(p.relative_to(fresh).as_posix()) != checksum
               for p, checksum in artifacts.items()):
            raise ValueError("Publication inputs changed after validated planning")
        destination = output / manifest.parent.relative_to(fresh)
        if destination.exists():
            existing = case_artifacts(destination / "manifest.json")
            if {p.relative_to(destination).as_posix(): d for p, d in existing.items()} != \
                    {p.relative_to(manifest.parent).as_posix(): d for p, d in artifacts.items()}:
                raise ValueError("Refusing to overwrite an existing published case")
            continue
        if entry["decision"] == "duplicate":
            representative = entries.get(Path(entry["representative"]).resolve())
            if representative is None or representative["decision"] != "retain":
                raise ValueError("Deduplication representative is not retained")
            representative_path = Path(representative["case"])
            representative_files = case_artifacts(representative_path)
            expected = representative["artifact_files"]
            if {p.relative_to(representative_path.parents[3]).as_posix(): d
                    for p, d in representative_files.items()} != expected:
                raise ValueError("Deduplication representative changed after planning")
            continue
        if entry["decision"] != "retain":
            raise ValueError("Unknown publication decision")
        for artifact in artifacts:
            target = destination / artifact.relative_to(manifest.parent)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(artifact, target)
        additions.append(manifest)
    for name, checksum in snapshot(baseline).items():
        if digest(output / name) != checksum:
            raise ValueError("Append operation changed a published artifact")
    return additions


def validate(args):
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    pin = ci.read_pin(args.local_validation_revision)
    baseline, catalog = ci.validate_checkout(args.checkout, pin)
    if args.local_validation_revision is None and digest(args.core_history) != tool_pin()["sha256"]:
        raise ValueError("Release planning requires the approved published comparator")
    ci.fetch_sources(catalog)
    before = snapshot(baseline), snapshot(args.fresh)
    if not before[1]:
        raise ValueError("Release capture produced no replayable histories")
    sdk = verify_artifact_sdk(args.packages, args.producer, args.fresh, args.version, ci.commit(args.release_revision))
    for manifest in args.fresh.glob("*/*/*/manifest.json"):
        data = json.loads(manifest.read_text())
        if data["source_revision"] != ci.commit(args.source_revision) or data["workflow_environment"] != "local":
            raise ValueError("Fresh cases do not identify the exact original local release sources")
    # Baseline producing evidence is rebuilt independently; the new release must
    # also replay the entire approved baseline, not just its own new cases.
    for source in catalog["sources"]:
        view = output / "baseline-producers" / source["revision"]
        for manifest in baseline.glob("*/*/*/manifest.json"):
            if json.loads(manifest.read_text())["source_revision"] == source["revision"]:
                destination = view / manifest.parent.relative_to(baseline)
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.symlink_to(manifest.parent.resolve(), target_is_directory=True)
        producer = corpus.reconstruct(source["revision"])
        strict_replay(view, None, producer, catalog["runtime_version"])
    strict_replay(baseline, None, args.producer, catalog["runtime_version"])
    strict_replay(baseline, None, args.runner, catalog["runtime_version"])
    strict_replay(args.fresh, args.producer, args.producer, catalog["runtime_version"])
    strict_replay(args.fresh, args.producer, args.runner, catalog["runtime_version"])
    # A release artifact is the baseline compatibility axis during publication.
    # Extra current-source replay above remains a strict independent check.
    plan = publication_plan(
        [baseline, args.fresh], args.core_history, corpus.STAGING / "validation", sdk,
        output / "deduplication.json", args.source_analyzer,
        corpus.prepare_source_analysis, output / "analysis",
    )
    candidate = output / "dotnet"
    additions = append_candidate(baseline, args.fresh, plan, candidate)
    if additions:
        sources = {s["revision"]: s for s in catalog["sources"]}
        revision = args.source_revision
        source_sdk = json.loads(additions[0].read_text())["sdk_version"]
        sources[revision] = {
            "revision": revision, "release_revision": args.release_revision, "release": args.version,
            "sdk_version": source_sdk, "reference": args.source_ref, "dotnet_sdk": args.dotnet_sdk,
        }
        catalog["sources"] = list(sources.values())
        catalog.pop("producing_sdk", None)
        catalog["producing_sdk_versions"] = sorted({
            json.loads(p.read_text())["sdk_version"] for p in candidate.glob("*/*/*/manifest.json")
        })
        catalog["case_count"] = len(list(candidate.glob("*/*/*/manifest.json")))
        catalog["files"] = {
            p.relative_to(candidate).as_posix(): digest(p)
            for p in sorted(candidate.rglob("*")) if p.is_file() and p != candidate / "corpus.json"
        }
        (candidate / "corpus.json").write_text(json.dumps(catalog, indent=2) + "\n")
        strict_replay(candidate, None, args.producer, catalog["runtime_version"])
        strict_replay(candidate, None, args.runner, catalog["runtime_version"])
    if before != (snapshot(baseline), snapshot(args.fresh)):
        raise ValueError("Release validation mutated baseline or fresh inputs")
    if sdk != verify_artifact_sdk(args.packages, args.producer, args.fresh, args.version, args.release_revision):
        raise ValueError("Release producer artifacts changed during validation")
    result = {
        "version": 1, "package_version": args.version, "release_revision": args.release_revision,
        "source_revision": args.source_revision, "source_ref": args.source_ref,
        "baseline": pin["revision"], "additions": len(additions), "candidate": str(candidate),
        "files": snapshot(candidate), "current_sdk_sha256": digest(args.runner.parent / "Temporalio.dll"),
        "release_sdk_sha256": sdk, "local_validation": args.local_validation_revision is not None,
        "candidate_files": {
            p.relative_to(candidate).as_posix(): digest(p) for p in candidate.rglob("*") if p.is_file()
        },
    }
    (output / "validation.json").write_text(json.dumps(result, indent=2) + "\n")
    if args.github_output:
        with args.github_output.open("a") as stream:
            stream.write(f"additions={len(additions)}\n")
    print(json.dumps({"additions": len(additions), "no_op": not additions}))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    comparator = commands.add_parser("comparator")
    comparator.add_argument("--output", type=Path, required=True)
    harness = commands.add_parser("prepare")
    harness.add_argument("--packages", type=Path, required=True)
    harness.add_argument("--version", required=True)
    harness.add_argument("--release-revision", required=True)
    harness.add_argument("--source-revision", required=True)
    harness.add_argument("--output", type=Path, required=True)
    harness.add_argument("--github-output", type=Path)
    check = commands.add_parser("validate")
    for name in ("checkout", "fresh", "producer", "runner", "packages", "core-history", "source-analyzer", "output"):
        check.add_argument("--" + name, type=Path, required=True)
    for name in ("version", "release-revision", "source-revision", "source-ref", "dotnet-sdk"):
        check.add_argument("--" + name, required=True)
    check.add_argument("--github-output", type=Path)
    check.add_argument("--local-validation-revision")
    args = parser.parse_args()
    if args.command == "comparator":
        download_comparator(args.output)
    elif args.command == "prepare":
        args.output.resolve().mkdir(parents=True, exist_ok=False)
        result = prepare(
            args.packages.resolve(), args.version, args.release_revision, args.source_revision, args.output.resolve(),
        )
        if args.github_output:
            with args.github_output.open("a") as stream:
                for key in ("source_revision", "source_ref", "producer", "fresh", "dotnet_sdk", "test_filter"):
                    stream.write(f"{key}={result[key]}\n")
    else:
        validate(args)


if __name__ == "__main__":
    main()
