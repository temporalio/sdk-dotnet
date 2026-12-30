"""Hash-bound, case-local replay artifacts. No history or payload rewriting."""

import hashlib
import json
from pathlib import Path
import re


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Ambiguous duplicate JSON key: {key}")
        result[key] = value
    return result


def case_artifacts(manifest_path: Path) -> dict[Path, str]:
    manifest = json.loads(manifest_path.read_text(), object_pairs_hook=unique_object)
    root = manifest_path.parent.resolve()
    history = root / "history.json"
    if digest(history) != manifest["history_sha256"]:
        raise ValueError(f"History checksum mismatch: {history}")
    result = {manifest_path: digest(manifest_path), manifest_path.parent / "history.json": digest(history)}
    storage = manifest.get("in_memory_storage")
    if storage is None:
        return result
    if storage.get("version") != 1 or storage.get("file") != "in-memory-storage.json":
        raise ValueError("Unsupported in-memory storage descriptor")
    if set(storage) != {"version", "file", "sha256"}:
        raise ValueError("Unsupported in-memory storage descriptor fields")

    def artifact(name, expected):
        path = manifest_path.parent / name
        if not path.resolve().is_relative_to(root):
            raise ValueError(f"Storage artifact escapes its case: {path}")
        actual = digest(path)
        if actual != expected:
            raise ValueError(f"Storage artifact checksum mismatch: {path}")
        result[path] = actual
        return path

    index = artifact(storage["file"], storage["sha256"])
    snapshot = json.loads(index.read_text(), object_pairs_hook=unique_object)
    if snapshot.get("version") != 1 or not snapshot.get("drivers"):
        raise ValueError("Unsupported or empty in-memory storage snapshot")
    if set(snapshot) != {"version", "drivers"}:
        raise ValueError("Unsupported storage snapshot fields")
    drivers = set()
    for driver in snapshot["drivers"]:
        if set(driver) != {"name", "type", "implementation", "claims"}:
            raise ValueError("Unsupported storage driver fields")
        name = driver["name"]
        if not name or name in drivers or not driver["type"] or not driver["implementation"]:
            raise ValueError("Ambiguous in-memory storage driver")
        drivers.add(name)
        claims = set()
        for claim in driver["claims"]:
            if set(claim) != {"key", "file", "sha256", "size"}:
                raise ValueError("Unsupported storage claim fields")
            key = claim["key"]
            if not key or key in claims:
                raise ValueError("Ambiguous in-memory storage claim")
            claims.add(key)
            filename = claim["file"]
            if not re.fullmatch(r"storage/[0-9a-f]{64}\.payload", filename):
                raise ValueError("Invalid case-local storage filename")
            payload = artifact(filename, claim["sha256"])
            if payload.stat().st_size != claim["size"]:
                raise ValueError("Storage payload size mismatch")
    return result
