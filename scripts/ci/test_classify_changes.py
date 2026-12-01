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
    classify_paths,
    repository_protected_paths,
)

ROOT = Path(__file__).resolve().parents[2]
CLASSIFIER = ROOT / "scripts" / "ci" / "classify_changes.py"
WORKFLOWS = ROOT / ".github" / "workflows"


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

    def test_cli_mixed_diff_is_full(self):
        self.commit("mixed", {
            "docs/port/04-VERIFICATION.md": "docs\n",
            "src/Playnite.Core/Game.cs": "code\n",
        })
        values = self.run_classifier()
        self.assertEqual("false", values["docs_only"])
        self.assertEqual(FULL, values["classification"])

    def test_cli_empty_diff_is_full(self):
        values = self.run_classifier(head=self.base)
        self.assertEqual("false", values["docs_only"])
        self.assertEqual(FULL, values["classification"])

    def test_cli_missing_base_is_full(self):
        self.commit("documentation", {"docs/port/04-VERIFICATION.md": "docs\n"})
        values = self.run_classifier(base="")
        self.assertEqual("false", values["docs_only"])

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


class WorkflowFastPathTests(unittest.TestCase):
    def workflow(self, name):
        return (WORKFLOWS / name).read_text(encoding="utf-8")

    def test_required_workflows_classify_instead_of_path_filtering(self):
        for name in ("linux-ci.yml", "packaging.yml", "plan-guards.yml",
                     "port-unit-guard.yml"):
            with self.subTest(workflow=name):
                text = self.workflow(name)
                self.assertNotIn("\n    paths:", text)
                self.assertNotIn("\n    paths-ignore:", text)
        self.assertIn("scripts/ci/classify_changes.py", self.workflow("linux-ci.yml"))
        self.assertIn("scripts/ci/classify_changes.py", self.workflow("packaging.yml"))
        self.assertIn("scripts/ci/classify_changes.py", self.workflow("plan-guards.yml"))

    def test_fast_path_jobs_report_success_instead_of_disappearing(self):
        linux = self.workflow("linux-ci.yml")
        packaging = self.workflow("packaging.yml")
        guards = self.workflow("plan-guards.yml")
        self.assertIn("steps.changes.outputs.docs_only != 'true'", linux)
        self.assertIn("steps.changes.outputs.docs_only == 'true'", linux)
        self.assertIn("steps.changes.outputs.docs_only != 'true'", packaging)
        self.assertIn("steps.changes.outputs.docs_only == 'true'", packaging)
        self.assertIn("steps.changes.outputs.docs_only != 'true'", guards)
        self.assertIn("steps.changes.outputs.docs_only == 'true'", guards)
        for name in ("AppImage packaging smoke", "Flatpak packaging smoke"):
            self.assertIn(name, packaging)
        for name in ("guard-inventory", "inventory-and-parity", "formal"):
            self.assertIn(name, guards)
        self.assertIn("unit-evidence", self.workflow("port-unit-guard.yml"))

    def test_bot_commit_is_marked_skip_and_nightly_verifies_main(self):
        self.assertIn("[skip ci]", self.workflow("port-index.yml"))
        nightly = self.workflow("full-verify.yml")
        self.assertIn("schedule:", nightly)
        for workflow in ("linux-ci.yml", "packaging.yml", "plan-guards.yml"):
            self.assertIn(f"uses: ./.github/workflows/{workflow}", nightly)


if __name__ == "__main__":
    unittest.main()
