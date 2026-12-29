"""Capture and strictly replay the release SDK's opted-in tests."""

import json
import subprocess
import time

import history_corpus as corpus
from history_artifacts import digest, unique_object


def capture_release(runner, project, source, output, environment):
    if environment.get("TEMPORAL_TEST_CLIENT_TARGET_HOST") or environment.get("TEMPORAL_TEST_ENV_CONFIG_SERVER"):
        raise ValueError("Fresh replay requires fixture-owned local servers, not external configuration")
    output.mkdir(parents=True, exist_ok=True)
    fresh = output / "fresh"
    discovery_path = output / "discovery.json"
    if fresh.exists() or discovery_path.exists():
        raise ValueError("Fresh capture output must not contain a previous run")
    build = digest(runner), digest(runner.parent / "Temporalio.dll")
    subprocess.run(
        ["dotnet", str(runner), "history-discover", str(discovery_path)], env=environment, check=True,
    )
    discovery = json.loads(discovery_path.read_text(), object_pairs_hook=unique_object)
    definitions = sorted({case["definition"] for case in discovery["cases"] if case.get("replay_factory")})
    if not definitions:
        raise ValueError("No tests opted into history export")
    subprocess.run(
        ["dotnet", "test", str(project), "--no-build", "--no-restore", "--tl:off", "-m:1",
         "--filter", "|".join("FullyQualifiedName=" + name for name in definitions)],
        cwd=source, env=dict(environment, TEMPORAL_TEST_HISTORY_DIR=str(fresh)), check=True,
    )
    if build != (digest(runner), digest(runner.parent / "Temporalio.dll")):
        raise ValueError("Capture rebuilt or replaced the selected SDK/test binaries")
    return fresh


def strict_replay(directory, assembly, runner, runtime=None, validation_directory=None):
    expected = digest(runner.parent / "Temporalio.dll")
    report = corpus.replay(directory, assembly, runner, runtime, validation_directory)
    if digest(runner.parent / "Temporalio.dll") != expected or not report["loaded"] or any(
        item["sdk_assembly"]["sha256"] != expected for item in report["loaded"]
    ):
        raise ValueError("Replay loaded an SDK other than the requested runner SDK")
    return report


def capture_and_replay(runner, project, source, output, environment):
    started = time.monotonic()
    runner, output = runner.resolve(), output.resolve()
    fresh = capture_release(runner, project, source, output, environment)
    receipt = strict_replay(fresh, runner, runner, validation_directory=output / "validation")
    result = {
        "directory": str(fresh),
        "replayed": sum(item["cases"] for item in receipt["loaded"]),
        "replay_failures": sum(item["failures"] for item in receipt["loaded"]),
        "total_seconds": time.monotonic() - started,
    }
    (output / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps(result, indent=2))
    return result
