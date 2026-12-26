"""Read-only publication decisions using the explicitly supplied Core comparator."""

from __future__ import annotations

from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import subprocess
from history_artifacts import case_artifacts


def digest_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def core_fingerprints(executable: Path, histories: list[Path]) -> tuple[dict, list]:
    results = {}
    diagnostics = []
    for offset in range(0, len(histories), 128):
        batch = histories[offset:offset + 128]
        process = subprocess.run(
            [str(executable), "fingerprint", *(str(path) for path in batch)],
            text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        )
        requested = {str(path) for path in batch}
        for line in process.stdout.splitlines():
            item = json.loads(line)
            path = item.get("path")
            if path not in requested or path in results:
                raise ValueError(f"Core comparator returned an unexpected or repeated path: {path}")
            if bool(item.get("fingerprint")) == bool(item.get("error")):
                raise ValueError(f"Core comparator must return one fingerprint or error: {path}")
            if item.get("fingerprint") and not isinstance(item["fingerprint"], str):
                raise ValueError(f"Core fingerprint must be an opaque string: {path}")
            results[path] = item
        for path in requested - results.keys():
            results[path] = {"path": path, "error": "Core comparator returned no result"}
        if process.returncode or process.stderr:
            diagnostics.append({"exit_code": process.returncode, "stderr": process.stderr})
    return results, diagnostics


def application_identity(manifest: dict, analysis: dict) -> tuple[str | None, str]:
    if analysis.get("error"):
        return None, f"Scoped application source unresolved: {analysis['error']}"
    required = ("implementation", "configuration")
    if any(not re.fullmatch("[0-9a-f]{64}", analysis.get(key, "")) for key in required):
        return None, "Scoped application analyzer did not return complete implementation/configuration proofs"
    identity = {
        "policy": "scoped-application-source-v1",
        "implementation": analysis["implementation"],
        "configuration": analysis["configuration"],
        "workflow_type": manifest["workflow_type"],
        "environment": manifest["workflow_environment"],
        "runtime": manifest["runtime"],
        "in_memory_storage": manifest.get("in_memory_storage"),
    }
    return hashlib.sha256(json.dumps(identity, sort_keys=True).encode()).hexdigest(), (
        "Matching scoped workflow/helper source, resolved dependencies and effective factory configuration"
    )


def analyze_application_sources(cases: list[dict], executable: Path, prepare, directory: Path) -> dict:
    executable = executable.resolve()
    if not executable.is_file():
        raise ValueError("An explicit prebuilt scoped application source analyzer is required")
    projects = {}
    requests = {}
    results = {}
    for case in cases:
        manifest = case["manifest"]
        revision = manifest["source_revision"]
        request = {
            "factory": manifest["replay_factory"], "workflow_type": manifest["workflow_type"],
            "source_revision": revision,
        }
        identity = hashlib.sha256(json.dumps(request, sort_keys=True).encode()).hexdigest()
        case["source_analysis_id"] = identity
        if identity in requests or identity in results:
            continue
        try:
            if not re.fullmatch("[0-9a-f]{40}", revision):
                raise ValueError("Expected an immutable SDK source commit")
            if revision not in projects:
                projects[revision] = str(prepare(revision))
            requests[identity] = {
                "id": identity, "project": projects[revision],
                "factory": request["factory"], "workflow_type": request["workflow_type"],
            }
        except (OSError, ValueError, subprocess.CalledProcessError) as error:
            results[identity] = {"error": f"Unable to resolve committed application inputs: {error}"}
    executable_hash = digest_file(executable)
    directory.mkdir(parents=True, exist_ok=True)
    request_file = directory / f"requests-{hashlib.sha256(json.dumps(requests, sort_keys=True).encode()).hexdigest()}.json"
    request_file.write_text(json.dumps(list(requests.values()), indent=2) + "\n")
    diagnostics = []
    if requests:
        process = subprocess.run(
            ["dotnet", str(executable), str(request_file.resolve())],
            text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
        )
        for line in process.stdout.splitlines():
            item = json.loads(line)
            identity = item.get("id")
            if identity not in requests or identity in results:
                raise ValueError("Scoped source analyzer returned an unrequested or repeated case")
            results[identity] = item
        diagnostics.append({"exit_code": process.returncode, "stderr": process.stderr})
    if digest_file(executable) != executable_hash:
        raise ValueError("Scoped source analyzer changed during planning")
    for case in cases:
        analysis = results.get(case["source_analysis_id"], {"error": "Scoped analyzer returned no result"})
        identity, reason = application_identity(case["manifest"], analysis)
        case["source_configuration_key"] = identity
        case["source_identity_reason"] = reason
        case["source_analysis"] = analysis
    return {"executable": str(executable), "sha256": executable_hash, "diagnostics": diagnostics}


def validation_evidence(cases: list[dict], directory: Path, current_sdk: str) -> None:
    receipts = []
    for path in sorted(directory.glob("*.json")):
        receipt = json.loads(path.read_text())
        if receipt.get("version") != 1 or not isinstance(receipt.get("files"), dict):
            continue
        loaded = receipt.get("loaded", [])
        loaded = loaded if isinstance(loaded, list) else [loaded]
        count = sum(item.get("cases", 0) for item in loaded)
        manifests = sum(name.endswith("/manifest.json") for name in receipt["files"])
        if loaded and count > 0 and count == manifests and \
                all(item.get("failures") == 0 for item in loaded):
            receipts.append((path, receipt["files"], loaded))
    for case in cases:
        manifest = case["manifest"]
        relative = case["relative_manifest"]
        history_relative = str(Path(relative).with_name("history.json"))
        artifact_files = case.get("artifact_files", {})
        evidence = {"producing": [], "current": []}
        for path, files, loaded in receipts:
            if files.get(relative) != case["manifest_sha256"] or \
                    files.get(history_relative) != case["history_sha256"]:
                continue
            if any(files.get(name) != value for name, value in artifact_files.items()):
                continue
            for item in loaded:
                assembly = item.get("test_assembly", {})
                version = assembly.get("informational_version", "")
                if not version.endswith(manifest["source_revision"]) or \
                        assembly.get("full_name") != manifest["test_assembly"]["full_name"]:
                    continue
                sdk = item.get("sdk_assembly", {}).get("sha256")
                for role, expected in (
                    ("producing", manifest["sdk_assembly"]["sha256"]),
                    ("current", current_sdk),
                ):
                    if sdk == expected:
                        evidence[role].append(str(path))
        if not all(evidence.values()):
            raise ValueError(f"Missing hash-bound producing/current replay evidence: {case['case']}")
        case["validation"] = evidence


def retain_decisions(entries: list[dict]) -> None:
    representatives = {}
    groups = {}
    for entry in entries:
        if entry.get("core_fingerprint"):
            groups.setdefault(entry["core_fingerprint"], []).append(entry)
    for entry in entries:
        entry["decision"] = "retain"
        if not entry.get("core_fingerprint"):
            entry["reason"] = f"Core structural comparison unresolved: {entry.get('core_error')}"
            continue
        identity = entry.get("source_configuration_key")
        if not identity:
            entry["reason"] = entry["source_identity_reason"]
            continue
        key = (entry["core_fingerprint"], identity)
        previous = representatives.setdefault(key, entry["case"])
        if previous != entry["case"]:
            entry["decision"] = "duplicate"
            entry["representative"] = previous
            entry["reason"] = "Matching Core structure and scoped application/configuration proof"
        else:
            others = [other for other in groups[entry["core_fingerprint"]]
                      if other.get("source_configuration_key") != identity]
            if others:
                implementation = entry.get("source_analysis", {}).get("implementation")
                if any(other.get("source_analysis", {}).get("implementation") != implementation for other in others):
                    entry["reason"] = "Reachable application implementation/dependencies not proven equal"
                else:
                    entry["reason"] = "Effective factory configuration/dependencies or replay runtime not proven equal"
            else:
                entry["reason"] = "First representative of the matching Core/application/configuration group"


def publication_plan(
    corpora: list[Path],
    executable: Path,
    validations: Path,
    current_sdk: str,
    output: Path,
    source_analyzer: Path,
    prepare_source,
    analysis_directory: Path,
    case_list: Path | None = None,
) -> dict:
    executable = executable.resolve()
    if not executable.is_file() or not re.fullmatch("[0-9a-f]{64}", current_sdk):
        raise ValueError("An explicit prebuilt Core executable and current SDK SHA-256 are required")
    binary_hash = digest_file(executable)
    cases = []
    seen = set()
    selection = None
    if case_list:
        selected = json.loads(case_list.read_text())
        selected = selected.get("cases", []) if isinstance(selected, dict) else selected
        selection = {str(Path(item["case"] if isinstance(item, dict) else item).resolve()) for item in selected}
    for corpus in corpora:
        corpus = corpus.resolve()
        if output.resolve().is_relative_to(corpus):
            raise ValueError("Publication plans must be written outside corpus inputs")
        for path in sorted(corpus.glob("*/*/*/manifest.json")):
            if any(part.startswith(".") for part in path.relative_to(corpus).parts):
                continue
            if selection is not None and str(path) not in selection:
                continue
            if path in seen:
                raise ValueError(f"Repeated corpus input: {path}")
            seen.add(path)
            manifest = json.loads(path.read_text())
            if manifest.get("schema_version") != 1 or manifest.get("history") != "history.json":
                raise ValueError(f"Unsupported .NET case: {path}")
            history = path.with_name("history.json")
            checksum = digest_file(history)
            if checksum != manifest["history_sha256"]:
                raise ValueError(f"History checksum mismatch: {history}")
            cases.append({
                "case": str(path), "relative_manifest": str(path.relative_to(corpus)),
                "manifest_sha256": digest_file(path), "history_sha256": checksum,
                "history_path": str(history), "manifest": manifest,
                "artifact_files": {
                    str(artifact.relative_to(corpus)): digest
                    for artifact, digest in case_artifacts(path).items()
                },
            })
    if not cases:
        raise ValueError("No publication candidates")
    if selection is not None and {str(path) for path in seen} != selection:
        raise ValueError("Explicit case selection contains missing corpus cases")
    if output.resolve() in {Path(case[key]) for case in cases for key in ("case", "history_path")}:
        raise ValueError("Publication output cannot overwrite corpus files")
    validation_evidence(cases, validations.resolve(), current_sdk)
    fingerprints, diagnostics = core_fingerprints(
        executable, [Path(case["history_path"]) for case in cases],
    )
    for case in cases:
        result = fingerprints[case["history_path"]]
        case["core_fingerprint"] = result.get("fingerprint")
        case["core_error"] = result.get("error")
    groups = Counter(case["core_fingerprint"] for case in cases if case["core_fingerprint"])
    comparison_cases = [case for case in cases if groups.get(case["core_fingerprint"], 0) > 1]
    source_tool = analyze_application_sources(
        comparison_cases, source_analyzer, prepare_source, analysis_directory,
    )
    for case in cases:
        if case not in comparison_cases:
            case["source_configuration_key"] = None
            case["source_identity_reason"] = "No matching Core structure; application comparison unnecessary"
    retain_decisions(cases)
    retained = [case for case in cases if case["decision"] == "retain"]
    retained_groups = {
        (case.get("core_fingerprint"), case.get("source_configuration_key") or case["case"])
        for case in retained
    }
    result = {
        "version": 1,
        "comparator": {"executable": str(executable), "sha256": binary_hash},
        "source_policy": "scoped-application-source-v1",
        "source_analyzer": source_tool,
        "before": {
            "cases": len(cases), "core_groups": len(groups),
            "core_duplicate_groups": sum(count > 1 for count in groups.values()),
            "core_only_candidate_reductions": sum(count - 1 for count in groups.values()),
        },
        "after": {
            "retained_cases": len(retained), "retained_source_core_groups": len(retained_groups),
            "proven_duplicates": len(cases) - len(retained),
            "core_errors": sum(not case["core_fingerprint"] for case in cases),
            "source_unresolved_cases": sum(
                not case.get("source_configuration_key") for case in comparison_cases
            ),
            "retain_reasons": dict(Counter(case["reason"] for case in retained)),
        },
        "diagnostics": diagnostics,
        "cases": cases,
    }
    if digest_file(executable) != binary_hash:
        raise ValueError("Core executable changed during planning")
    for case in cases:
        if digest_file(Path(case["case"])) != case["manifest_sha256"] or \
                digest_file(Path(case["history_path"])) != case["history_sha256"]:
            raise ValueError(f"Corpus changed during planning: {case['case']}")
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(result, indent=2) + "\n")
    print(json.dumps({"before": result["before"], "after": result["after"]}, indent=2))
    return result
