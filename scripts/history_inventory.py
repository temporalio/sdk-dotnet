#!/usr/bin/env python3
"""Discover xUnit cases and join source reachability with per-case capture evidence."""

import argparse
import collections
import hashlib
import json
import os
from pathlib import Path

import history_corpus as corpus


ROOT = Path(__file__).resolve().parents[1]


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def account(case, reports, manifests, decisions):
    test = case["test"]
    result = dict(case)
    definition = test["definition"]
    evidence = reports.get(test["test_id"], [])
    saved = manifests.get(test["test_id"], [])
    result["capture_reports"] = evidence
    result["manifests"] = saved
    if evidence:
        result["status"] = "exported" if saved else "passed-without-replayable-history"
    elif definition in decisions:
        decision = decisions[definition]
        if not decision.get("reason") or not decision.get("evidence"):
            raise ValueError(f"Decision for {definition} needs a reason and concrete evidence")
        result["status"] = "blocked"
        result["blocker"] = decision
    elif case["classification"] == "no-reachable-start":
        result["status"] = "no-reachable-start"
    elif test.get("replay_factory"):
        result["status"] = "factory-present-not-captured"
    else:
        result["status"] = "unreviewed"
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runner", type=Path, required=True)
    parser.add_argument("--source-analyzer", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--capture", type=Path, action="append", default=[])
    parser.add_argument("--decisions", type=Path)
    parser.add_argument("--require-accounted", action="store_true")
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    commands = []

    def execute(command):
        commands.append(command)
        return corpus.run(*command, cwd=ROOT, env=corpus.package_environment())

    discovery = output / "discovery.json"
    execute(["dotnet", str(args.runner.resolve()), "history-discover", str(discovery)])
    command = [
        "dotnet", "msbuild", "tests/Temporalio.Tests/Temporalio.Tests.csproj",
        "-t:ResolveReferences", "-p:BuildProjectReferences=false",
        "-getItem:Compile,ReferencePath,Using",
        "-getProperty:DefineConstants,LangVersion,Nullable,AllowUnsafeBlocks,CheckForOverflowUnderflow,Optimize",
        "-nologo", "-m:1",
    ]
    text = execute(command)
    evaluation, _ = json.JSONDecoder().raw_decode(text[text.index("{"):])
    project = output / "project.json"
    project.write_text(json.dumps({
        "directory": str(ROOT / "tests/Temporalio.Tests"), "evaluation": evaluation,
    }, indent=2))
    raw = output / "source-inventory.json"
    execute(["dotnet", str(args.source_analyzer.resolve()), "--inventory",
             str(project), str(discovery), str(raw)])
    source = json.loads(raw.read_text())
    decisions = json.loads(args.decisions.read_text()) if args.decisions else {}
    reports = collections.defaultdict(list)
    manifests = collections.defaultdict(list)
    for capture in args.capture:
        for path in (capture / "reports").glob("*.json"):
            report = json.loads(path.read_text())
            reports[report["test_id"]].append({"path": str(path.resolve()), **report})
        for path in capture.glob("*/*/*/manifest.json"):
            manifest = json.loads(path.read_text())
            history = path.parent / manifest["history"]
            if digest(history) != manifest["history_sha256"]:
                raise ValueError(f"History checksum mismatch: {history}")
            manifests[manifest["test_id"]].append({
                "path": str(path.resolve()), "sha256": digest(path),
                "history_sha256": manifest["history_sha256"],
                "source_revision": manifest["source_revision"],
                "factory": manifest["replay_factory"],
                "run_id": manifest["run_id"],
            })
    cases = [account(case, reports, manifests, decisions) for case in source["cases"]]
    revision = execute(["git", "rev-parse", "HEAD"]).strip()
    changes = execute(["git", "status", "--porcelain", "--untracked-files=all",
                       "--", "tests", "scripts", "Directory.Build.props",
                       "Directory.Packages.props", ".editorconfig", "global.json"])
    inputs = [
        Path(item["FullPath"]) for item in evaluation["Items"]["Compile"]
        if Path(item["FullPath"]).is_file()
    ]
    result = {
        "schema_version": 1,
        "source_revision": revision,
        "uncommitted_inputs": changes,
        "commands": commands,
        "runner_sha256": digest(args.runner),
        "source_analyzer_sha256": digest(args.source_analyzer),
        "source_files": {os.path.relpath(path, ROOT): digest(path) for path in inputs},
        "summary": dict(collections.Counter(case["status"] for case in cases)),
        "definition_count": len({case["test"]["definition"] for case in cases}),
        "cases": cases,
        "all_application_start_sites": source["all_application_start_sites"],
        "limitations": [
            "Source reachability is an over-approximation, not a semantic proof of non-generation.",
            "Runtime loops and branch conditions are retained as evidence; discovery does not execute test bodies.",
            "Capture reports do not replace hash-bound producing/current replay receipts.",
        ],
    }
    (output / "inventory.json").write_text(json.dumps(result, indent=2))
    print(json.dumps(result["summary"], indent=2))
    if args.require_accounted and any(case["status"] in {
        "unreviewed", "factory-present-not-captured",
    } for case in cases):
        raise SystemExit("Inventory still contains unreviewed or uncaptured potential producers")


if __name__ == "__main__":
    main()
