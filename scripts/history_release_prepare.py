"""Package-only release harnesses; no SDK or native bridge rebuilds."""

from pathlib import Path
import hashlib
import json
import os
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

import history_corpus as corpus
from history_ci import commit, SOURCE_REPOSITORY


def package_feed(directory, output, version, revision):
    commit(revision)
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", version):
        raise ValueError("Expected a release package version")
    output.mkdir(parents=True, exist_ok=False)
    packages = {}
    for path in sorted(directory.rglob("*.nupkg")):
        with zipfile.ZipFile(path) as archive:
            spec = ET.fromstring(archive.read(next(n for n in archive.namelist() if n.endswith(".nuspec"))))
            fields = {n.tag.rsplit("}", 1)[-1]: n for n in spec.iter()}
            name = fields["id"].text
            repository = fields["repository"].attrib
            if fields["version"].text != version or repository.get("commit") != revision or \
                    repository.get("url", "").removesuffix(".git") != SOURCE_REPOSITORY.removesuffix(".git"):
                raise ValueError(f"Package is not the requested release artifact: {path}")
            if name in packages:
                raise ValueError(f"Repeated release package: {name}")
            target = output / path.name
            target.write_bytes(path.read_bytes())
            packages[name] = {"sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "file": path.name}
    if "Temporalio" not in packages:
        raise ValueError("Release artifact lacks Temporalio.nupkg")
    return packages


def prepare(packages, version, release_revision, source_revision, output):
    release_revision, source_revision = commit(release_revision), commit(source_revision)
    source = output / "source"
    corpus.extract(source_revision, source)
    if not (source / corpus.TESTS / "History/HistoryCapture.cs").is_file():
        raise ValueError("Release source has no opt-in history tooling; backport compatible tooling first")
    feed = output / "feed"
    verified = package_feed(packages, feed, version, release_revision)
    project_path = corpus.TESTS / "Temporalio.Tests.csproj"
    project = ET.parse(source / project_path)
    properties = project.find("PropertyGroup")
    ET.SubElement(properties, "NuGetLockFilePath").text = "history-capture.packages.lock.json"
    ET.SubElement(properties, "RestorePackagesWithLockFile").text = "true"
    references = []
    for group in project.findall("ItemGroup"):
        for reference in list(group.findall("ProjectReference")):
            name = Path(reference.attrib["Include"].replace("\\", "/")).stem
            if name not in verified:
                raise ValueError(f"Release artifact lacks original test dependency {name}")
            references.append(name)
            group.remove(reference)
            ET.SubElement(group, "PackageReference", {"Include": name})
        group[:] = sorted(group, key=lambda n: n.attrib.get("Include", "").lower())
    project.write(source / project_path, encoding="unicode")
    central_path = Path("Directory.Packages.props")
    central = ET.parse(source / central_path)
    for name in references:
        ET.SubElement(central.find("ItemGroup"), "PackageVersion", {"Include": name, "Version": f"[{version}]"})
    group = central.find("ItemGroup")
    group[:] = sorted(group, key=lambda n: n.attrib["Include"].lower())
    central.write(source / central_path, encoding="unicode")
    config = output / "restore.config"
    # Source mapping prevents a cached/public SDK with the same label winning the artifact restore.
    configuration = ET.Element("configuration")
    package_sources = ET.SubElement(configuration, "packageSources")
    ET.SubElement(package_sources, "clear")
    ET.SubElement(package_sources, "add", {"key": "artifact", "value": str(feed.resolve())})
    ET.SubElement(package_sources, "add", {"key": "nuget", "value": "https://api.nuget.org/v3/index.json"})
    mapping = ET.SubElement(configuration, "packageSourceMapping")
    artifact_source = ET.SubElement(mapping, "packageSource", {"key": "artifact"})
    for pattern in ("Temporalio", "Temporalio.*"):
        ET.SubElement(artifact_source, "package", {"pattern": pattern})
    public_source = ET.SubElement(mapping, "packageSource", {"key": "nuget"})
    ET.SubElement(public_source, "package", {"pattern": "*"})
    ET.ElementTree(configuration).write(config, encoding="unicode")
    environment = corpus.package_environment()
    environment["NUGET_PACKAGES"] = str(output / "nuget")
    subprocess.run(
        ["dotnet", "restore", str(project_path), "--configfile", str(config), "--force-evaluate", "--disable-parallel"],
        cwd=source, env=environment, check=True,
    )
    changed = [project_path, central_path, corpus.TESTS / "history-capture.packages.lock.json"]
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        env = dict(os.environ, GIT_INDEX_FILE=str(Path(temporary) / "index"))
        corpus.run("git", "read-tree", source_revision, env=env)
        for path in changed:
            blob = corpus.run("git", "hash-object", "-w", str(source / path))
            corpus.run("git", "update-index", "--add", "--cacheinfo", f"100644,{blob},{path.as_posix()}", env=env)
        tree = corpus.run("git", "write-tree", env=env)
        revision = subprocess.check_output(
            ["git", "commit-tree", tree, "-p", source_revision],
            input=f"Record {version} release-artifact history harness\n", cwd=corpus.ROOT, text=True,
        ).strip()
    ref = f"refs/heads/history-corpus-release/{version}-{revision[:12]}"
    corpus.run("git", "update-ref", ref, revision, "0" * 40)
    environment.update(
        TEMPORAL_HISTORY_REPOSITORY=str(corpus.ROOT), TEMPORAL_HISTORY_SOURCE_REVISION=revision,
        TEMPORAL_HISTORY_EXPECT_SDK_VERSION=version.split("-")[0],
    )
    subprocess.run(
        ["dotnet", "test", str(project_path), "--no-restore", "--tl:off", "-m:1",
         "-p:UseSharedCompilation=false", f"-p:SourceRevisionId={revision}",
         "--filter", "FullyQualifiedName~Temporalio.Tests.History.HistoryCaptureTests"],
        cwd=source, env=environment, check=True,
    )
    runner = source / corpus.TESTS / "bin/Debug/net10.0/Temporalio.Tests.dll"
    discovery = output / "discovery.json"
    subprocess.run(["dotnet", str(runner), "history-discover", str(discovery)], env=environment, check=True)
    cases = [c for c in json.loads(discovery.read_text())["cases"] if c.get("replay_factory")]
    if not cases:
        raise ValueError("Release has no opted-in history cases")
    fresh = output / "fresh"
    environment["TEMPORAL_TEST_HISTORY_DIR"] = str(fresh)
    subprocess.run(
        ["dotnet", "test", str(project_path), "--no-build", "--no-restore", "--tl:off", "-m:1",
         "--filter", "|".join("FullyQualifiedName=" + n for n in sorted({c["definition"] for c in cases}))],
        cwd=source, env=environment, check=True,
    )
    reports = [json.loads(p.read_text()) for p in (fresh / "reports").glob("*.json")]
    if {r["test_id"] for r in reports} != {c["test_id"] for c in cases}:
        raise ValueError("Full release opt-in coverage differs from discovery")
    result = {
        "version": version, "release_revision": release_revision, "source_revision": revision,
        "source_ref": ref, "packages": verified, "producer": str(runner), "fresh": str(fresh),
        "definitions": len({c["definition"] for c in cases}), "instances": len(cases),
        "dotnet_sdk": json.loads((source / "global.json").read_text())["sdk"]["version"],
    }
    (output / "capture.json").write_text(json.dumps(result, indent=2) + "\n")
    return result
