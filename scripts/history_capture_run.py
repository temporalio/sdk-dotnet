"""Shared full enrollment, capture accounting, and strict replay for PRs and releases."""

import json
from pathlib import Path
import subprocess
import time

import history_corpus as corpus
from history_artifacts import case_artifacts, digest, unique_object


POLICY = corpus.ROOT / corpus.TESTS / "History/capture-policy.json"


def identity(case):
    return json.dumps({
        "definition": case["definition"], "arguments": case.get("arguments") or [],
    }, sort_keys=True)


def enroll(discovery, policy):
    if policy.get("version") != 1:
        raise ValueError("Unsupported capture enrollment policy")
    cases = [c for c in discovery["cases"] if c.get("replay_factory")]
    ids = [c["test_id"] for c in cases]
    if not cases or any(not value for value in ids) or len(set(ids)) != len(ids):
        raise ValueError("Empty or ambiguous full capture enrollment")
    if len(cases) < policy["minimum_instances"] or \
            len({c["definition"] for c in cases}) < policy["minimum_definitions"]:
        raise ValueError("Full capture enrollment decreased; review the committed enrollment policy")
    if any(c.get("deferred_theory") or c.get("skip_reason") for c in cases):
        raise ValueError("Full capture requires concrete, non-skipped test instances")
    rules = policy["non_producers"]
    keys = [identity(r) for r in rules]
    if len(keys) != len(set(keys)) or any(not r.get("reason") for r in rules):
        raise ValueError("Non-producers need unique concrete rows and explicit reasons")
    if set(keys) - {identity(c) for c in cases}:
        raise ValueError("Non-producer policy contains unenrolled instances")
    return cases


def verify_capture(cases, policy, fresh, runner):
    expected = {c["test_id"]: c for c in cases}
    reports = {}
    for path in (fresh / "reports").glob("*.json"):
        report = json.loads(path.read_text(), object_pairs_hook=unique_object)
        key = report["test_id"]
        if key in reports:
            raise ValueError("Repeated capture report for a test instance")
        reports[key] = report
    if set(reports) != set(expected):
        raise ValueError("Incomplete capture: reports differ from full discovery enrollment")
    manifests = list(fresh.glob("*/*/*/manifest.json"))
    if not manifests:
        raise ValueError("Empty fresh history corpus")
    grouped = {key: [] for key in expected}
    artifacts = {}
    for path in manifests:
        data = json.loads(path.read_text(), object_pairs_hook=unique_object)
        if data["test_id"] not in grouped or data["workflow_environment"] != "local" or not data["run_id"]:
            raise ValueError("Unexpected or nonlocal fresh workflow execution")
        if data["test_assembly"]["sha256"] != digest(runner) or \
                data["sdk_assembly"]["sha256"] != digest(runner.parent / "Temporalio.dll"):
            raise ValueError("Fresh histories were not produced by this test/SDK build")
        grouped[data["test_id"]].append(data)
        artifacts.update({p.relative_to(fresh).as_posix(): d for p, d in case_artifacts(path).items()})
    non_producers = {identity(r): r for r in policy["non_producers"]}
    exclusions = []
    for key, case in expected.items():
        report = reports[key]
        histories = grouped[key]
        if report["retained"] != len(histories) or report["exact_duplicates"] != 0 or \
                report["candidates"] != len(histories) + report["no_completed_workflow_task"]:
            raise ValueError(f"Incomplete execution/history accounting: {case['test_name']}")
        executions = report["executions"]
        if len(executions) != report["candidates"] or any(not e["run_id"] for e in executions):
            raise ValueError("Capture execution census is incomplete")
        if len({(e["namespace"], e["workflow_id"], e["run_id"]) for e in executions}) != len(executions):
            raise ValueError("Capture execution census has duplicate concrete runs")
        if sum(bool(e["replayable"]) for e in executions) != len(histories):
            raise ValueError("Completed workflow-task census differs from saved histories")
        rule = non_producers.get(identity(case))
        if histories:
            if rule:
                raise ValueError(f"Declared non-producer now produced histories; review policy: {case['test_name']}")
            if any(h["source_revision"] != report["source_revision"] for h in histories):
                raise ValueError("Fresh source provenance differs from its capture report")
        elif rule is None:
            raise ValueError(f"Producer emitted no replayable histories: {case['test_name']}")
        elif report["candidates"] != rule["candidates"] or \
                report["no_completed_workflow_task"] != rule["candidates"]:
            raise ValueError(f"Non-producer behavior changed: {case['test_name']}")
        else:
            exclusions.append({"test_id": key, "test_name": case["test_name"], "reason": rule["reason"]})
    return {"histories": len(manifests), "files": artifacts, "non_producers": exclusions}


def discover_enrollment(runner, discovery_path, environment, policy):
    subprocess.run(
        ["dotnet", str(runner), "history-discover", str(discovery_path)], env=environment, check=True,
    )
    return enroll(json.loads(discovery_path.read_text(), object_pairs_hook=unique_object), policy)


def record_capture(cases, policy, fresh, runner, policy_path, *, capture_seconds=None):
    result = verify_capture(cases, policy, fresh, runner)
    result.update(
        directory=str(fresh), definitions=len({c["definition"] for c in cases}),
        instances=len(cases), policy_sha256=digest(policy_path),
        test_assembly_sha256=digest(runner), sdk_sha256=digest(runner.parent / "Temporalio.dll"),
    )
    if capture_seconds is not None:
        result["capture_seconds"] = capture_seconds
    (fresh.parent / "capture-accounting.json").write_text(json.dumps(result, indent=2) + "\n")
    return result


def capture_full(runner, project, source, output, environment, policy_path=POLICY):
    started = time.monotonic()
    if environment.get("TEMPORAL_TEST_CLIENT_TARGET_HOST") or environment.get("TEMPORAL_TEST_ENV_CONFIG_SERVER"):
        raise ValueError("Fresh replay requires fixture-owned local servers, not external configuration")
    runner, output = runner.resolve(), output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    fresh = output / "fresh"
    discovery_path = output / "discovery.json"
    if fresh.exists() or discovery_path.exists():
        raise ValueError("Fresh capture output must not contain a previous run")
    policy = json.loads(policy_path.read_text(), object_pairs_hook=unique_object)
    build = digest(runner), digest(runner.parent / "Temporalio.dll")
    cases = discover_enrollment(runner, discovery_path, environment, policy)
    environment = dict(environment, TEMPORAL_TEST_HISTORY_DIR=str(fresh))
    subprocess.run(
        ["dotnet", "test", str(project), "--no-build", "--no-restore", "--tl:off", "-m:1",
         "--filter", "|".join("FullyQualifiedName=" + name for name in sorted({c["definition"] for c in cases}))],
        cwd=source, env=environment, check=True,
    )
    if build != (digest(runner), digest(runner.parent / "Temporalio.dll")):
        raise ValueError("Capture rebuilt or replaced the selected SDK/test binaries")
    return record_capture(
        cases, policy, fresh, runner, policy_path, capture_seconds=time.monotonic() - started,
    )


def strict_replay(directory, assembly, runner, runtime=None, validation_directory=None):
    expected = digest(runner.parent / "Temporalio.dll")
    report = corpus.replay(directory, assembly, runner, runtime, validation_directory)
    if digest(runner.parent / "Temporalio.dll") != expected or not report["loaded"] or any(
        item["sdk_assembly"]["sha256"] != expected for item in report["loaded"]
    ):
        raise ValueError("Replay loaded an SDK other than the requested runner SDK")
    return report


def replay_capture(runner, output, result, started):
    receipt = strict_replay(
        Path(result["directory"]), runner, runner, validation_directory=output / "validation",
    )
    result.update(
        replayed=sum(item["cases"] for item in receipt["loaded"]),
        replay_failures=sum(item["failures"] for item in receipt["loaded"]),
        runtimes=sorted({
            json.loads(p.read_text())["runtime"]
            for p in Path(result["directory"]).glob("*/*/*/manifest.json")
        }),
        total_seconds=time.monotonic() - started,
    )
    (output / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps({k: v for k, v in result.items() if k != "files"}, indent=2))
    return result


def capture_and_replay(runner, project, source, output, environment, policy_path=POLICY):
    started = time.monotonic()
    runner, output = runner.resolve(), output.resolve()
    result = capture_full(runner, project, source, output, environment, policy_path)
    return replay_capture(runner, output, result, started)
