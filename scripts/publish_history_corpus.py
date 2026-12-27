#!/usr/bin/env python3
"""Explicit publishing boundary for a strictly validated release corpus."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess

import history_ci as ci
from history_artifacts import digest, unique_object
from history_release import snapshot


def run(*args, cwd=None):
    return subprocess.check_output(args, cwd=cwd, text=True).strip()


def validated(path, allow_local=False):
    data = json.loads(path.read_text(), object_pairs_hook=unique_object)
    if data.get("version") != 1 or (data.get("local_validation") and not allow_local):
        raise ValueError("Only production-pinned validation may be published")
    ci.commit(data["source_revision"])
    ci.commit(data["release_revision"])
    ci.commit(data["baseline"])
    candidate = Path(data["candidate"])
    if snapshot(candidate) != data["files"]:
        raise ValueError("Validated candidate artifacts changed")
    if {p.relative_to(candidate).as_posix(): digest(p) for p in candidate.rglob("*") if p.is_file()} != \
            data["candidate_files"]:
        raise ValueError("Validated candidate metadata or file inventory changed")
    catalog = json.loads((candidate / "corpus.json").read_text(), object_pairs_hook=unique_object)
    for name, checksum in catalog["files"].items():
        target = candidate / name
        if target.is_symlink() or not target.resolve().is_relative_to(candidate.resolve()) or digest(target) != checksum:
            raise ValueError("Candidate catalog changed or escaped its directory")
    allowed = set(data["files"]) | {"README.md", "capture-filter.txt", "corpus.json"}
    actual = {p.relative_to(candidate).as_posix() for p in candidate.rglob("*") if p.is_file()}
    if actual != allowed:
        raise ValueError("Unexpected diagnostics or unvalidated files in candidate")
    return data


def source_ref(data, publish=False):
    ref = data["source_ref"]
    if not re.fullmatch(r"refs/heads/history-corpus-release/[0-9A-Za-z.-]+", ref):
        raise ValueError("Release source branch is outside the allowed namespace")
    if publish:
        origin = run("git", "remote", "get-url", "origin", cwd=ci.ROOT).removesuffix(".git")
        if origin != ci.SOURCE_REPOSITORY.removesuffix(".git"):
            raise ValueError("SDK origin is not the canonical SDK repository")
        subprocess.run(
            ["git", "merge-base", "--is-ancestor", data["release_revision"], data["source_revision"]],
            cwd=ci.ROOT, check=True,
        )
        subprocess.run([
            "git", "-c", "credential.helper=", "-c", "credential.helper=!gh auth git-credential",
            "push", "origin", data["source_revision"] + ":" + ref,
        ], cwd=ci.ROOT, check=True)
    remote = run("git", "ls-remote", ci.SOURCE_REPOSITORY, ref)
    if not remote or remote.split()[0] != data["source_revision"]:
        raise ValueError("Exact SDK source ref is not durably available")


def publish(data, checkout, run_url):
    if not data["additions"]:
        print("No new replay cases; no branch, push, or pull request.")
        return
    source_ref(data)
    origin = run("git", "remote", "get-url", "origin", cwd=checkout).removesuffix(".git").rstrip("/")
    if origin != "https://github.com/temporalio/sdk-history-corpus":
        raise ValueError("Corpus origin is not the canonical corpus repository")
    if run("git", "status", "--porcelain", "--untracked-files=all", cwd=checkout):
        raise ValueError("Corpus publication requires a clean checkout")
    subprocess.run(["git", "fetch", "origin", "main"], cwd=checkout, check=True)
    subprocess.run(
        ["git", "merge-base", "--is-ancestor", data["baseline"], "origin/main"], cwd=checkout, check=True,
    )
    subprocess.run(
        ["git", "diff", "--exit-code", data["baseline"], "origin/main", "--", "dotnet"], cwd=checkout, check=True,
    )
    version = data["package_version"]
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", version):
        raise ValueError("Invalid release version")
    branch = f"dotnet-histories/{version}"
    remote = run("git", "ls-remote", "origin", "refs/heads/" + branch, cwd=checkout)
    if remote:
        subprocess.run(["git", "fetch", "origin", "refs/heads/" + branch], cwd=checkout, check=True)
        # A rerun must not append another set of uncertain/timing-sensitive cases
        # to an already prepared release branch.
        difference = run("git", "diff", "--name-only", "origin/main", "FETCH_HEAD", cwd=checkout).splitlines()
        if any(not name.startswith("dotnet/") for name in difference):
            raise ValueError("Existing release branch changes files outside dotnet/")
        if not difference:
            print("Release corpus branch is already represented on main.")
            return
    else:
        subprocess.run(["git", "switch", "-c", branch, "origin/main"], cwd=checkout, check=True)
        before = snapshot(checkout / "dotnet")
        shutil.copytree(Path(data["candidate"]), checkout / "dotnet", dirs_exist_ok=True)
        if any(digest(checkout / "dotnet" / name) != checksum for name, checksum in before.items()):
            raise ValueError("Publication would modify a published case")
        subprocess.run(["git", "add", "--", "dotnet"], cwd=checkout, check=True)
        changed = run("git", "diff", "--cached", "--name-only", cwd=checkout).splitlines()
        if not changed:
            print("All release cases are already represented.")
            return
        if any(not name.startswith("dotnet/") for name in changed):
            raise ValueError("Unexpected staged publication path")
        env = dict(
            os.environ, GIT_AUTHOR_NAME="github-actions[bot]", GIT_COMMITTER_NAME="github-actions[bot]",
            GIT_AUTHOR_EMAIL="41898282+github-actions[bot]@users.noreply.github.com",
            GIT_COMMITTER_EMAIL="41898282+github-actions[bot]@users.noreply.github.com",
            GIT_EDITOR="true",
        )
        subprocess.run(["git", "commit", "-m", f"Add .NET {version} replay histories"], cwd=checkout, env=env, check=True)
        subprocess.run([
            "git", "-c", "credential.helper=", "-c", "credential.helper=!gh auth git-credential",
            "push", "origin", branch,
        ], cwd=checkout, check=True)
    repository = "temporalio/sdk-history-corpus"
    existing = json.loads(run("gh", "pr", "list", "--repo", repository, "--head", branch,
                              "--state", "open", "--json", "url", cwd=checkout))
    if existing:
        print(existing[0]["url"])
        return
    print(run(
        "gh", "pr", "create", "--repo", repository, "--base", "main", "--head", branch,
        "--title", f"Add .NET {version} replay histories", "--body",
        f"Append {data['additions']} unchanged cases captured with the verified .NET {version} release artifact "
        f"and strictly replayed against the pinned baseline, fresh batch, and staged corpus.\n\n"
        f"Recorded SDK sources: `{data['source_revision']}`.\nSource run: {run_url}\n\n"
        "SDK corpus pin updates remain a separate reviewed change after merge.", cwd=checkout,
    ))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--validation", type=Path, required=True)
    parser.add_argument("--publish-source", action="store_true")
    parser.add_argument("--publish-corpus", action="store_true")
    parser.add_argument("--checkout", type=Path)
    parser.add_argument("--run-url", default="")
    args = parser.parse_args()
    if args.publish_source and args.publish_corpus:
        raise ValueError("SDK and corpus credentials belong in separate publishing steps")
    data = validated(args.validation, allow_local=not (args.publish_source or args.publish_corpus))
    if not data["additions"]:
        print("No new replay cases; no publication.")
    elif args.publish_source:
        source_ref(data, publish=True)
    elif args.publish_corpus:
        if args.checkout is None:
            raise ValueError("Corpus checkout is required for publication")
        publish(data, args.checkout, args.run_url)
    else:
        print(json.dumps({"validated_additions": data["additions"], "publishing": False}))


if __name__ == "__main__":
    main()
