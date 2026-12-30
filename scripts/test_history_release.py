import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import call, patch
import zipfile

from history_artifacts import case_artifacts
import history_release as release
import history_release_prepare as prepare
import publish_history_corpus as publisher


class HistoryReleaseTests(unittest.TestCase):
    def case(self, root, name, content=b"history", **metadata):
        directory = root / "1.23.0.0" / name / "history"
        directory.mkdir(parents=True)
        (directory / "history.json").write_bytes(content)
        (directory / "manifest.json").write_text(json.dumps({
            "history_sha256": hashlib.sha256(content).hexdigest(),
            **metadata,
        }))
        return directory / "manifest.json"

    def entry(self, root, manifest, decision="retain", representative=None):
        return {
            "case": str(manifest.resolve()), "decision": decision,
            "artifact_files": {p.relative_to(root).as_posix(): d for p, d in case_artifacts(manifest).items()},
            "representative": str(representative.resolve()) if representative else None,
        }

    def test_append_keeps_published_bytes_and_unresolved_cases(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old = self.case(root / "baseline", "old")
            fresh = self.case(root / "fresh", "new", b"different")
            before = old.read_bytes()
            count = release.append_candidate(
                root / "baseline", root / "fresh",
                {"cases": [self.entry(root / "baseline", old), self.entry(root / "fresh", fresh)]},
                root / "candidate",
            )
            self.assertEqual(1, len(count))
            self.assertEqual(before, (root / "candidate" / old.relative_to(root / "baseline")).read_bytes())

    def test_proven_baseline_duplicate_is_a_no_op(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old = self.case(root / "baseline", "old")
            fresh = self.case(root / "fresh", "new")
            entries = [self.entry(root / "baseline", old), self.entry(root / "fresh", fresh, "duplicate", old)]
            self.assertEqual([], release.append_candidate(
                root / "baseline", root / "fresh", {"cases": entries}, root / "candidate"))

    def test_changed_representative_is_rejected(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            old = self.case(root / "baseline", "old")
            fresh = self.case(root / "fresh", "new")
            entries = [self.entry(root / "baseline", old), self.entry(root / "fresh", fresh, "duplicate", old)]
            old.write_text(old.read_text() + "\n")
            with self.assertRaisesRegex(ValueError, "representative changed"):
                release.append_candidate(root / "baseline", root / "fresh", {"cases": entries}, root / "candidate")

    def test_conflicting_existing_case_is_never_overwritten(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            self.case(root / "baseline", "same", b"old")
            fresh = self.case(root / "fresh", "same", b"new")
            with self.assertRaisesRegex(ValueError, "overwrite"):
                release.append_candidate(
                    root / "baseline", root / "fresh",
                    {"cases": [self.entry(root / "fresh", fresh)]}, root / "candidate")

    def test_no_additions_publish_has_no_process_or_git_side_effects(self):
        with patch.object(publisher.subprocess, "run") as run, patch.object(publisher, "source_ref") as source:
            publisher.publish({"additions": 0}, Path("unused"), "")
            run.assert_not_called()
            source.assert_not_called()

    def test_strict_replay_checks_the_actual_loaded_sdk(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "Temporalio.dll").write_bytes(b"SDK under test")
            with patch.object(release.corpus, "replay", return_value={
                "loaded": [{"sdk_assembly": {"sha256": "wrong SDK"}}],
            }):
                with self.assertRaisesRegex(ValueError, "requested runner SDK"):
                    release.strict_replay(root, None, root / "runner.dll", "10.0.11")

    def test_release_replays_each_input_set_once_per_runner_on_the_catalog_runtime(self):
        for same_runner in (True, False):
            with self.subTest(same_runner=same_runner), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary).resolve()
                version, historical_revision, fresh_revision = "1.23.0", "a" * 40, "b" * 40
                baseline, fresh = root / "baseline", root / "fresh"
                old = self.case(baseline, "old", b"published", source_revision=historical_revision,
                                sdk_version="1.21.1.0")
                new = self.case(fresh, "new", b"captured", source_revision=fresh_revision,
                                sdk_version=version + ".0", workflow_environment="local")
                (baseline / "corpus.json").write_text("{}")
                producer = root / "producer/Tests.dll"
                runner = producer if same_runner else root / "candidate/Tests.dll"
                for path in {producer, runner}:
                    path.parent.mkdir()
                    path.write_bytes(b"identical managed runner")
                    (path.parent / "Temporalio.dll").write_bytes(b"identical managed SDK")
                    path.with_suffix(".runtimeconfig.json").write_text(json.dumps({"role": path.parent.name}))
                historical = root / "historical/Tests.dll"
                runtime = "10.0.11"
                catalog = {"sources": [{"revision": historical_revision}], "runtime_version": runtime}
                output = root / "output"
                args = argparse.Namespace(
                    checkout=root / "checkout", fresh=fresh, producer=producer, runner=runner,
                    packages=root / "packages", version=version, release_revision="c" * 40,
                    source_revision=fresh_revision, source_ref="refs/heads/history-corpus-release/test",
                    dotnet_sdk="10.0.400", core_history=root / "core-history",
                    source_analyzer=root / "HistorySource.dll", output=output, github_output=None,
                )
                args.core_history.touch()
                baseline_files, fresh_files = release.snapshot(baseline), release.snapshot(fresh)
                inputs = []

                def replay_input(directory, *_):
                    inputs.append(release.snapshot(directory))

                with patch.object(release.ci, "validate_checkout", return_value=("d" * 40, baseline, catalog)), \
                        patch.object(release.ci, "fetch_sources"), \
                        patch.object(release, "verify_artifact_sdk", return_value="sdk"), \
                        patch.object(release.corpus, "reconstruct", return_value=historical), \
                        patch.object(release, "strict_replay", side_effect=replay_input) as replay, \
                        patch.object(release, "publication_plan", return_value={
                            "cases": [self.entry(baseline, old), self.entry(fresh, new)],
                        }):
                    release.validate(args)

                view = output / "baseline-producers" / historical_revision
                staged = output / "dotnet"
                runners = [producer] if same_runner else [producer, runner]
                self.assertEqual([
                    call(view, None, historical, runtime),
                    *(call(baseline, None, path, runtime) for path in runners),
                    *(call(fresh, producer, path, runtime) for path in runners),
                    *(call(staged, None, path, runtime) for path in runners),
                ], replay.call_args_list)
                self.assertEqual(
                    [baseline_files] + [baseline_files] * len(runners) + [fresh_files] * len(runners) +
                    [baseline_files | fresh_files] * len(runners),
                    inputs,
                )
                self.assertEqual(1, json.loads((output / "validation.json").read_text())["additions"])

    def test_local_preview_cannot_be_published(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "validation.json"
            path.write_text(json.dumps({"version": 1, "local_validation": True}))
            with self.assertRaisesRegex(ValueError, "production-pinned"):
                publisher.validated(path)

    def test_candidate_metadata_is_bound_to_validation(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            manifest = self.case(root / "candidate", "case")
            validation = root / "validation.json"
            candidate = root / "candidate"
            validation.write_text(json.dumps({
                "version": 1, "local_validation": False, "source_revision": "a" * 40,
                "release_revision": "b" * 40, "baseline": "c" * 40,
                "candidate": str(candidate), "files": release.snapshot(candidate),
                "candidate_files": {},
            }))
            with self.assertRaisesRegex(ValueError, "metadata or file inventory"):
                publisher.validated(validation)

    def test_release_packages_require_the_exact_release_commit(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            with zipfile.ZipFile(root / "Temporalio.1.23.0.nupkg", "w") as archive:
                archive.writestr("Temporalio.nuspec", """
                    <package><metadata><id>Temporalio</id><version>1.23.0</version>
                    <repository url="https://github.com/temporalio/sdk-dotnet.git" commit="wrong"/>
                    </metadata></package>""")
            with self.assertRaisesRegex(ValueError, "requested release artifact"):
                prepare.package_feed(root, root / "feed", "1.23.0", "a" * 40)

    def test_preparation_builds_and_discovers_without_running_tests_or_replay(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            version, release_revision, harness_revision = "1.23.0", "a" * 40, "b" * 40

            def extract(revision, source):
                tests = source / prepare.corpus.TESTS
                (tests / "History").mkdir(parents=True)
                (tests / "History/HistoryCapture.cs").touch()
                (tests / "Temporalio.Tests.csproj").write_text("<Project><PropertyGroup/></Project>")
                (source / "Directory.Packages.props").write_text("<Project><ItemGroup/></Project>")
                (source / "global.json").write_text(json.dumps({"sdk": {"version": "10.0.400"}}))

            def run(command, **kwargs):
                if command[2] == "history-discover":
                    Path(command[-1]).write_text(json.dumps({"cases": [
                        {"definition": "Example.Enrolled", "replay_factory": "Factory"},
                        {"definition": "Example.Enrolled", "replay_factory": "Factory"},
                        {"definition": "Example.Unmarked"},
                    ]}))

            with patch.object(prepare.corpus, "extract", side_effect=extract), \
                    patch.object(prepare.corpus, "package_environment", return_value={}), \
                    patch.object(prepare.corpus, "run"), \
                    patch.object(prepare, "package_feed", return_value={}), \
                    patch.object(prepare.subprocess, "check_output", return_value=harness_revision), \
                    patch.object(prepare.subprocess, "run", side_effect=run) as dotnet:
                metadata = prepare.prepare(root / "packages", version, release_revision, release_revision, root)

            self.assertEqual([["dotnet", "restore"], ["dotnet", "build"]], [
                call.args[0][:2] for call in dotnet.call_args_list[:2]
            ])
            self.assertEqual(3, dotnet.call_count)
            self.assertEqual("history-discover", dotnet.call_args.args[0][2])
            self.assertEqual(
                "FullyQualifiedName=Example.Enrolled|FullyQualifiedName~Temporalio.Tests.History.HistoryCaptureTests",
                metadata["test_filter"],
            )
            self.assertEqual(metadata, json.loads((root / "harness.json").read_text()))
            self.assertFalse((root / "fresh").exists())

    def test_release_capture_selection_requires_an_opt_in(self):
        with self.assertRaisesRegex(ValueError, "No tests opted into history export"):
            prepare.release_test_filter({"cases": [{"definition": "Example.Unmarked"}]})

    def test_missing_comparator_is_rejected_before_replay(self):
        with tempfile.TemporaryDirectory() as temporary:
            args = argparse.Namespace(core_history=Path(temporary) / "missing-comparator")
            with patch.object(release.corpus, "replay") as replay:
                with self.assertRaisesRegex(ValueError, "Build core-history from this SDK's Core submodule"):
                    release.validate(args)
                replay.assert_not_called()

    def test_known_manual_protocol_failures_stop_release_before_staging(self):
        cases = (
            "WorkflowHandleTests.GetResultAsync_CanceledWithDetails_HasDetails(false)",
            "WorkflowHandleTests.GetResultAsync_CanceledWithDetails_HasDetails(true)",
            "ExternalStorageEndToEndTests.CancellationDetail_IsOffloadedAndRetrieved",
        )
        for case in cases:
            with self.subTest(case=case), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                fresh = root / "fresh"
                manifest = fresh / "1.23.0.0" / "recipe" / "history" / "manifest.json"
                manifest.parent.mkdir(parents=True)
                manifest.write_text(json.dumps({
                    "source_revision": "a" * 40, "workflow_environment": "local", "test_name": case,
                }))
                comparator = root / "core-history"
                comparator.touch()
                args = argparse.Namespace(
                    output=root / "output",
                    checkout=root / "checkout", fresh=fresh, packages=root / "packages",
                    producer=root / "producer.dll", runner=root / "current.dll",
                    version="1.23.0", release_revision="c" * 40, source_revision="a" * 40,
                    github_output=root / "github-output", core_history=comparator,
                )
                catalog = {"sources": [{"revision": "a" * 40}], "runtime_version": "10.0.11"}
                error = subprocess.CalledProcessError(
                    1, ["history-replay", case],
                    output="Complete workflow machine does not handle this event: "
                           "HistoryEvent(id: 5, WorkflowExecutionCanceled)",
                )
                with patch.object(release.ci, "validate_checkout",
                                  return_value=("b" * 40, root / "baseline", catalog)), \
                        patch.object(release.ci, "fetch_sources"), \
                        patch.object(release, "snapshot", return_value={"case": "digest"}), \
                        patch.object(release, "verify_artifact_sdk", return_value="sdk"), \
                        patch.object(release.corpus, "reconstruct", return_value=root / "baseline-producer.dll"), \
                        patch.object(release, "strict_replay", side_effect=[None, None, None, error]) as replay, \
                        patch.object(release, "publication_plan") as plan, \
                        patch.object(release, "append_candidate") as append:
                    with self.assertRaises(subprocess.CalledProcessError):
                        release.validate(args)
                    self.assertEqual(4, replay.call_count)
                    self.assertEqual((fresh, args.producer, args.producer), replay.call_args.args[:3])
                    plan.assert_not_called()
                    append.assert_not_called()
                self.assertFalse((args.output / "validation.json").exists())
                self.assertFalse((args.output / "dotnet").exists())
                self.assertFalse(args.github_output.exists())

    def test_workflow_requires_success_and_nonempty_additions_for_all_publish_steps(self):
        workflow = (release.corpus.ROOT / ".github/workflows/release-publish.yml").read_text()
        guard = "${{ success() && steps.validated.outputs.additions != '' && steps.validated.outputs.additions != '0' }}"
        self.assertEqual(3, workflow.count(guard))


if __name__ == "__main__":
    unittest.main()
