"""Tests for the CI docs-only classifier and its workflow wiring."""

from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

from classify_changes import (
    DOCS_ONLY,
    FULL,
    PORT_INDEX_BOT_EMAIL,
    PORT_INDEX_BOT_SUBJECT,
    classify,
    classify_packaging,
    classify_paths,
    repository_protected_paths,
    write_github_output,
)

ROOT = Path(__file__).resolve().parents[2]
CLASSIFIER = ROOT / "scripts" / "ci" / "classify_changes.py"
WORKFLOWS = ROOT / ".github" / "workflows"


def workflow_run_block(name, workflow="packaging.yml"):
    lines = (WORKFLOWS / workflow).read_text(encoding="utf-8").splitlines()
    for index, line in enumerate(lines):
        if line.strip() != f"- name: {name}":
            continue
        block = []
        for following in lines[index:]:
            if block and following.strip().startswith("- name:"):
                break
            block.append(following)
        for offset, following in enumerate(block):
            if following.strip() != "run: |":
                continue
            run_indent = len(following) - len(following.lstrip())
            body = []
            for candidate in block[offset + 1:]:
                if not candidate.strip():
                    body.append("")
                    continue
                if len(candidate) - len(candidate.lstrip()) <= run_indent:
                    break
                body.append(candidate)
            indent = min(len(item) - len(item.lstrip())
                         for item in body if item.strip())
            return "\n".join(item[indent:] if item.strip() else ""
                             for item in body)
        break
    raise AssertionError(f"packaging.yml has no runnable step named {name!r}")


def git(repo, *args, env=None):
    environment = os.environ.copy()
    if env:
        environment.update(env)
    return subprocess.run(["git", *args], cwd=repo, env=environment,
                          capture_output=True, text=True, check=True).stdout.strip()


class ClassifierTests(unittest.TestCase):
    def assert_classification(self, paths, expected, **kwargs):
        classification, reason = classify_paths(paths, **kwargs)
        self.assertEqual(expected, classification, reason)
        return reason

    def test_ordinary_documentation_and_unit_shards_are_docs_only(self):
        self.assert_classification([
            "docs/port/04-VERIFICATION.md",
            "docs/port/units/p4-001.queue.tsv",
            "docs/port/units/p4-001.ledger.d/295-session-history-v5.tsv",
            "README.md",
            "AGENTS.md",
        ], DOCS_ONLY)

    def test_mixed_documentation_and_code_is_full(self):
        self.assert_classification([
            "docs/port/04-VERIFICATION.md",
            "src/Playnite.Desktop/App.axaml.cs",
        ], FULL)

    def test_protected_documentation_is_full(self):
        for path in (
            "docs/formal/LibraryImport.tla",
            "docs/port/surface-parity.tsv",
            "docs/port/02-ARCHITECTURE.md",
            "docs/port/PORT-STATUS.md",
            "docs/port/units/ownership.paths",
            "docs/port/PORTING.md",
            "docs/port/LOCAL-PATH-EXCEPTIONS.md",
            "docs/port/BenchmarkHarnessAllowlist.props",
        ):
            with self.subTest(path=path):
                self.assert_classification([path], FULL)

    def test_behaviour_bearing_prefixes_are_full(self):
        for path in (
            ".github/workflows/linux-ci.yml",
            ".github/CODEOWNERS",
            ".agents/skills/example/SKILL.md",
            "scripts/ci/classify_changes.py",
            "src/Playnite.Core/Game.cs",
            "tests/Playnite.Core.Tests/GameTests.cs",
            "tests/baseline.json",
            "packaging/io.github.playnite_linux.Playnite.json",
            "tools/Playnite.Fuzz/FuzzRunner.cs",
            "legacy/Playnite/App.xaml",
            "oracle-lock/packages.lock.json",
            "BannedSymbols.txt",
        ):
            with self.subTest(path=path):
                self.assert_classification([path], FULL)

    def test_unknown_paths_and_extensions_are_full(self):
        for path in ("notes.md", "docsx/reference.md", "random.txt", "newtopdir/file"):
            with self.subTest(path=path):
                self.assert_classification([path], FULL)

    def test_empty_change_set_is_full(self):
        self.assert_classification([], FULL)

    def test_unsafe_paths_are_full(self):
        for path in ("/etc/passwd", "docs/../src/Playnite.Core/Game.cs"):
            with self.subTest(path=path):
                self.assert_classification([path], FULL)

    def test_port_index_bot_commit_is_docs_only(self):
        self.assert_classification([
            "docs/port/queue.tsv",
            "docs/port/ledger.tsv",
            "docs/port/PORT-STATUS.md",
            "docs/port/units/ownership.paths",
            "tests/baseline.json",
        ], DOCS_ONLY, bot_commit=True)

    def test_generated_commit_without_bot_identity_is_full(self):
        self.assert_classification([
            "docs/port/queue.tsv",
            "docs/port/PORT-STATUS.md",
            "tests/baseline.json",
        ], FULL)

    def test_bot_commit_cannot_hide_a_source_change(self):
        self.assert_classification([
            "docs/port/queue.tsv",
            "src/Playnite.Core/Game.cs",
        ], FULL, bot_commit=True)

    def test_protected_paths_are_read_from_plan_guards(self):
        with tempfile.TemporaryDirectory() as temporary:
            repo = Path(temporary)
            workflow = repo / ".github" / "workflows" / "plan-guards.yml"
            workflow.parent.mkdir(parents=True)
            workflow.write_text(
                "env:\n"
                "  PROTECTED_PATHS: >-\n"
                "    docs/port/queue.tsv docs/port/ledger.tsv\n"
                "\n"
                "jobs: {}\n",
                encoding="utf-8",
            )
            protected = repository_protected_paths(repo)
            self.assertEqual(
                ("docs/port/queue.tsv", "docs/port/ledger.tsv"), protected)
            self.assertEqual(
                DOCS_ONLY,
                classify_paths(["docs/port/queue.tsv"])[0],
            )
            self.assertEqual(
                FULL,
                classify_paths(["docs/port/queue.tsv"], protected=protected)[0],
            )


class PackagingSensitivityTests(unittest.TestCase):
    def assert_sensitive(self, paths, expected):
        sensitive, reason = classify_packaging(paths)
        self.assertEqual(expected, sensitive, reason)
        return reason

    def test_packaging_inputs_are_sensitive(self):
        for path in (
            ".github/workflows/packaging.yml",
            ".github/workflows/release.yml",
            ".github/workflows/packaging-nightly.yml",
            "packaging/assemble.sh",
            "packaging/AppRun",
            "packaging/io.github.playnite_linux.Playnite.json",
            "packaging/flatpak-runtime-lock.json",
            "packaging/verify-flatpak.py",
            "Directory.Packages.props",
            "Directory.Build.props",
            "Directory.Build.targets",
            "global.json",
            "Playnite.slnx",
            "src/Playnite.Cli/Program.cs",
            "src/Playnite.Desktop/App.axaml",
            "src/Playnite.Platform.Linux/NativeMethods.cs",
            "src/Playnite.Core/packages.lock.json",
            "tools/p5-008-launch/Playnite.Launch.csproj",
            "tools/p5-008-steam-portal/Playnite.Steam.Import.csproj",
            "tools/p5-008/SteamAcceptance/SteamAcceptance.csproj",
            "docs/port/BenchmarkHarnessAllowlist.props",
            "docs/other/Build.targets",
            "oracle-lock/packages.lock.json",
            "legacy/source/Playnite/App.xaml",
        ):
            with self.subTest(path=path):
                self.assert_sensitive([path], True)

    def test_published_source_change_is_sensitive(self):
        self.assert_sensitive(["src/Playnite.Core/Game.cs"], True)

    def test_documentation_is_not_packaging_sensitive(self):
        for path in (
            "README.md",
            "AGENTS.md",
            "docs/port/04-VERIFICATION.md",
            "docs/port/units/p4-001.queue.tsv",
            "docs/formal/LibraryImport.tla",
        ):
            with self.subTest(path=path):
                self.assert_sensitive([path], False)

    def test_tests_and_ci_scripts_are_not_packaging_sensitive(self):
        for path in (
            "tests/Playnite.Core.Tests/GameTests.cs",
            "tests/fixtures/v10/library.json",
            "scripts/ci/classify_changes.py",
            "scripts/port/build_port_index.py",
            ".agents/skills/example/SKILL.md",
        ):
            with self.subTest(path=path):
                self.assert_sensitive([path], False)

    def test_workflow_and_unknown_paths_fail_closed(self):
        for path in (
            ".github/workflows/linux-ci.yml",
            ".github/CODEOWNERS",
            "notes.md",
            "random.txt",
            "newtopdir/file",
            "spikes/experiment/notes.md",
        ):
            with self.subTest(path=path):
                self.assert_sensitive([path], True)

    def test_empty_and_unsafe_change_sets_fail_closed(self):
        self.assert_sensitive([], True)
        self.assert_sensitive(["/etc/passwd"], True)
        self.assert_sensitive(["docs/../src/Playnite.Core/Game.cs"], True)
        self.assert_sensitive(["docs/evil\npackaging_sensitive=false.md"], True)
        self.assert_sensitive(["docs/evil\rdocs_only=true.md"], True)

    def test_mixed_documentation_and_source_is_sensitive(self):
        self.assert_sensitive([
            "docs/port/04-VERIFICATION.md",
            "src/Playnite.Core/Game.cs",
        ], True)

    def test_docs_only_change_set_is_not_packaging_sensitive(self):
        self.assert_sensitive([
            "docs/port/04-VERIFICATION.md",
            "docs/port/units/p4-001.queue.tsv",
            "README.md",
        ], False)

    def test_reported_path_cannot_inject_a_github_output_key(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary) / "github-output"
            write_github_output(
                output,
                FULL,
                "src/evil\npackaging_sensitive=false\nGame.cs is unsafe",
                True,
                "src/evil\npackaging_sensitive=false\nGame.cs is unsafe",
            )
            values = {}
            for line in output.read_text().splitlines():
                key, _, value = line.partition("=")
                values[key] = value
            self.assertEqual("true", values["packaging_sensitive"])
            self.assertEqual(
                "src/evil packaging_sensitive=false Game.cs is unsafe",
                values["reason"],
            )
            self.assertEqual(len(values), 5)


class ClassifierCliTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.repo = Path(self.temporary.name)
        git(self.repo, "init", "-q")
        git(self.repo, "config", "user.email", "author@example.invalid")
        git(self.repo, "config", "user.name", "Author")
        (self.repo / "README.md").write_text("base\n")
        git(self.repo, "add", ".")
        git(self.repo, "commit", "-q", "-m", "base")
        self.base = git(self.repo, "rev-parse", "HEAD")

    def run_classifier(self, head="HEAD", base=None):
        output = self.repo / "github-output"
        result = subprocess.run([
            sys.executable, str(CLASSIFIER),
            "--repo", str(self.repo),
            "--base", self.base if base is None else base,
            "--head", head,
            "--github-output", str(output),
        ], capture_output=True, text=True, check=False)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        values = {}
        for line in output.read_text().splitlines():
            key, _, value = line.partition("=")
            values[key] = value
        return values

    def commit(self, message, files, email="author@example.invalid"):
        for relative, content in files.items():
            path = self.repo / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content)
        git(self.repo, "add", ".")
        git(self.repo, "-c", f"user.email={email}", "commit", "-q", "-m", message,
            env={"GIT_AUTHOR_EMAIL": email, "GIT_COMMITTER_EMAIL": email})
        return git(self.repo, "rev-parse", "HEAD")

    def test_cli_docs_only_diff(self):
        self.commit("documentation", {"docs/port/04-VERIFICATION.md": "docs\n"})
        values = self.run_classifier()
        self.assertEqual("true", values["docs_only"])
        self.assertEqual(DOCS_ONLY, values["classification"])
        self.assertEqual("false", values["packaging_sensitive"])

    def test_cli_test_only_diff_is_not_packaging_sensitive(self):
        self.commit("tests", {"tests/Playnite.Core.Tests/GameTests.cs": "test\n"})
        values = self.run_classifier()
        self.assertEqual(FULL, values["classification"])
        self.assertEqual("false", values["packaging_sensitive"])

    def test_cli_rename_from_source_into_docs_is_sensitive(self):
        self.commit("add source", {
            "src/Playnite.Core/Localization/English.json": "{}\n",
        })
        base = git(self.repo, "rev-parse", "HEAD")
        (self.repo / "docs").mkdir()
        git(self.repo, "mv",
            "src/Playnite.Core/Localization/English.json",
            "docs/English.json")
        git(self.repo, "commit", "-q", "-m", "rename into docs")
        values = self.run_classifier(base=base)
        self.assertEqual("true", values["packaging_sensitive"])

    def test_cli_mixed_diff_is_full_and_sensitive(self):
        self.commit("mixed", {
            "docs/port/04-VERIFICATION.md": "docs\n",
            "src/Playnite.Core/Game.cs": "code\n",
        })
        values = self.run_classifier()
        self.assertEqual("false", values["docs_only"])
        self.assertEqual(FULL, values["classification"])
        self.assertEqual("true", values["packaging_sensitive"])

    def test_cli_empty_diff_is_full_and_sensitive(self):
        values = self.run_classifier(head=self.base)
        self.assertEqual("false", values["docs_only"])
        self.assertEqual(FULL, values["classification"])
        self.assertEqual("true", values["packaging_sensitive"])

    def test_cli_missing_base_is_full_and_sensitive(self):
        self.commit("documentation", {"docs/port/04-VERIFICATION.md": "docs\n"})
        values = self.run_classifier(base="")
        self.assertEqual("false", values["docs_only"])
        self.assertEqual("true", values["packaging_sensitive"])

    def test_cli_port_index_bot_commit(self):
        self.commit(
            f"{PORT_INDEX_BOT_SUBJECT}\n\n[skip ci]\n",
            {
                "docs/port/queue.tsv": "queue\n",
                "docs/port/PORT-STATUS.md": "status\n",
                "tests/baseline.json": "{}\n",
            },
            email=PORT_INDEX_BOT_EMAIL,
        )
        values = self.run_classifier()
        self.assertEqual("true", values["docs_only"])
        self.assertEqual(DOCS_ONLY, values["classification"])


class PackagingScopeStepTests(unittest.TestCase):
    def run_scope(self, reported, source):
        script = workflow_run_block("Decide the packaging scope (fail closed)")
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary) / "output"
            env = os.environ.copy()
            env.update({
                "REPORTED": reported,
                "CLASSIFIER_SOURCE": source,
                "GITHUB_OUTPUT": str(output),
            })
            result = subprocess.run(["bash", "-e", "-c", script], env=env,
                                    capture_output=True, text=True, check=False)
            values = {}
            if output.exists():
                for line in output.read_text().splitlines():
                    key, _, value = line.partition("=")
                    values[key] = value
            return result, values

    def test_only_a_base_classifier_explicit_false_skips_packaging(self):
        result, values = self.run_scope("false", "base")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual("false", values["sensitive"])

    def test_empty_head_and_non_false_reports_fail_closed(self):
        for reported, source in (
            ("", "base"),
            ("true", "base"),
            ("False", "base"),
            ("false ", "base"),
            ("false", "head"),
            ("false", ""),
            ("0", "base"),
        ):
            with self.subTest(reported=reported, source=source):
                result, values = self.run_scope(reported, source)
                self.assertEqual(0, result.returncode,
                                 result.stdout + result.stderr)
                self.assertEqual("true", values["sensitive"])


class WorkflowFastPathTests(unittest.TestCase):
    def workflow(self, name):
        return (WORKFLOWS / name).read_text(encoding="utf-8")

    def test_required_workflows_classify_instead_of_path_filtering(self):
        for name in ("linux-ci.yml", "packaging.yml", "plan-guards.yml",
                     "port-unit-guard.yml", "packaging-nightly.yml",
                     "release.yml"):
            with self.subTest(workflow=name):
                text = self.workflow(name)
                self.assertNotIn("\n    paths:", text)
                self.assertNotIn("\n    paths-ignore:", text)
        self.assertIn("scripts/ci/classify_changes.py", self.workflow("linux-ci.yml"))
        self.assertIn("scripts/ci/classify_changes.py", self.workflow("packaging.yml"))
        self.assertIn("scripts/ci/classify_changes.py", self.workflow("plan-guards.yml"))

    def test_fast_path_jobs_report_success_instead_of_disappearing(self):
        linux = self.workflow("linux-ci.yml")
        guards = self.workflow("plan-guards.yml")
        self.assertIn("steps.changes.outputs.docs_only != 'true'", linux)
        self.assertIn("steps.changes.outputs.docs_only == 'true'", linux)
        self.assertIn("steps.changes.outputs.docs_only != 'true'", guards)
        self.assertIn("steps.changes.outputs.docs_only == 'true'", guards)
        for name in ("guard-inventory", "inventory-and-parity", "formal"):
            self.assertIn(name, guards)
        self.assertIn("unit-evidence", self.workflow("port-unit-guard.yml"))

    def test_required_packaging_contexts_report_on_every_pull_request(self):
        packaging = self.workflow("packaging.yml")
        self.assertIn("packaging_sensitive", packaging)
        self.assertIn("needs.classify.outputs.sensitive", packaging)
        for name in ("job_name: AppImage packaging smoke",
                     "job_name: Flatpak packaging smoke",
                     "job_name: AppImage ARM64 packaging smoke",
                     "job_name: Flatpak ARM64 packaging smoke"):
            self.assertIn(name, packaging)
        # One matrix job keeps all four check names expanding on every PR; a
        # job-level skip would remove the name instead of reporting it.
        self.assertIn("  package:\n", packaging)
        self.assertNotIn("  package-x64:", packaging)
        self.assertNotIn("  package-arm64:", packaging)
        self.assertIn("if: always()", packaging)
        # The required x64 jobs report success explicitly when not sensitive.
        self.assertIn("name: Packaging not required for this change", packaging)
        self.assertIn(
            "if: needs.classify.result == 'success' && "
            "needs.classify.outputs.sensitive != 'true'", packaging)
        # A failed scope job is a red required context, not a silent skip.
        self.assertIn(
            "name: Fail when the packaging scope could not be classified",
            packaging)
        self.assertIn("if: needs.classify.result != 'success'", packaging)
        # ARM64-named legs stay on x64 without a sensitive change set.
        self.assertIn(
            "runs-on: ${{ needs.classify.outputs.sensitive == 'true' && "
            "matrix.runner || 'ubuntu-24.04' }}", packaging)
        self.assertIn("if: needs.classify.outputs.sensitive == 'true'", packaging)
        self.assertIn("printf 'source=base\\n'", packaging)
        self.assertIn("printf 'source=head\\n'", packaging)
        self.assertNotIn("continue-on-error", packaging)

    def test_nightly_runs_the_full_packaging_matrix_and_fails_visibly(self):
        nightly = self.workflow("packaging-nightly.yml")
        self.assertIn("schedule:", nightly)
        self.assertIn("workflow_dispatch:", nightly)
        self.assertIn("uses: ./.github/workflows/packaging.yml", nightly)
        self.assertIn("force_full: true", nightly)
        self.assertIn("needs.packaging.result", nightly)
        self.assertIn("exit 1", nightly)

    def test_release_builds_complete_artifacts_only_for_tags_or_manual(self):
        release = self.workflow("release.yml")
        self.assertIn("tags:", release)
        self.assertIn('"v[0-9]*"', release)
        self.assertIn("workflow_dispatch:", release)
        self.assertIn("uses: ./.github/workflows/packaging.yml", release)
        self.assertIn("force_full: true", release)
        self.assertIn("SHA256SUMS", release)
        self.assertIn("sha256sum", release)
        self.assertIn("merge-multiple: true", release)
        self.assertIn('-ne 4', release)
        self.assertIn("name: Playnite-Linux-release", release)
        self.assertIn("actions/upload-artifact@v4", release)
        self.assertNotIn("pull_request", release)

    def test_bot_commit_is_marked_skip_and_nightly_verifies_main(self):
        self.assertIn("[skip ci]", self.workflow("port-index.yml"))
        nightly = self.workflow("full-verify.yml")
        self.assertIn("schedule:", nightly)
        for workflow in ("linux-ci.yml", "plan-guards.yml"):
            self.assertIn(f"uses: ./.github/workflows/{workflow}", nightly)
        self.assertNotIn("packaging.yml", nightly)
        self.assertIn("uses: ./.github/workflows/packaging.yml",
                      self.workflow("packaging-nightly.yml"))


if __name__ == "__main__":
    unittest.main()
