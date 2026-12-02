#!/usr/bin/env python3
"""Classify a change set for the CI fast paths.

Only ordinary documentation and unit queue/ledger shards qualify as
``docs-only``. Every protected, behaviour-bearing, unknown, or unreadable
change set is ``full`` so the compiler, tests, packaging and formal checks keep
running. Classification is by path prefix, never by file extension.

The same diff also decides ``packaging_sensitive``: the packaged AppImage and
Flatpak inputs are the published projects, their native and managed
dependencies, packaging manifests and scripts, and the build/runtime inputs
that feed them. Documentation, tests and CI-only scripts cannot change the
published bytes, so a change limited to those paths reports the required
packaging contexts without building. Every unknown path, workflow change,
empty diff and unreadable diff is packaging-sensitive (fail closed).
"""

from __future__ import annotations

import argparse
import fnmatch
import json
from pathlib import Path
import subprocess
import sys

DOCS_ONLY = "docs-only"
FULL = "full"

# Root documentation is named explicitly: an extension match would let an
# unknown .md file outside docs/ claim the fast path.
ROOT_DOCUMENTATION = frozenset({
    "AGENTS.md",
    "CHANGELOG.md",
    "CLAUDE.md",
    "CODE_OF_CONDUCT.md",
    "CONTRIBUTING.md",
    "LICENSE.md",
    "README.md",
    "SECURITY.md",
})

# Prefixes that can change compiled behaviour, policy, or the test oracle. A
# docs-only claim must never cover them.
BEHAVIOUR_PREFIXES = (
    ".agents/",
    ".github/",
    "legacy/",
    "oracle-lock/",
    "packaging/",
    "scripts/",
    "src/",
    "tests/",
    "tools/",
)

PROTECTED_DOCUMENTATION = frozenset({
    "docs/port/02-ARCHITECTURE.md",
    "docs/port/BenchmarkHarnessAllowlist.props",
    "docs/port/LOCAL-PATH-EXCEPTIONS.md",
    "docs/port/PORT-STATUS.md",
    "docs/port/PORTING.md",
    "docs/port/surface-parity.tsv",
    "docs/port/units/ownership.paths",
})
PROTECTED_DOCUMENTATION_PREFIXES = ("docs/formal/",)

# Paths that cannot change the published AppImage/Flatpak bytes. Everything
# else - including source, tools, packaging, build props, dependency locks,
# workflows and unknown paths - is packaging-sensitive. The allowlist is
# deliberately narrow so a new top-level directory fails closed.
PACKAGING_INSENSITIVE_PREFIXES = (
    ".agents/",
    "docs/",
    "scripts/",
    "tests/",
)

# Exceptions to the documentation allowlist: this MSBuild file is imported by
# Directory.Build.props into every published project, so it can change the
# packaged build even though it lives under docs/.
PACKAGING_SENSITIVE_EXACT = frozenset({
    "docs/port/BenchmarkHarnessAllowlist.props",
})
PACKAGING_SENSITIVE_DOC_SUFFIXES = (".props", ".targets")

# Mirrors plan-guards.yml PROTECTED_PATHS. The workflow block is read at run
# time as well, so a newly protected path is never missed by a stale copy.
DEFAULT_PROTECTED_PATHS = (
    "tests/golden",
    "tests/fixtures",
    "tests/baseline.json",
    "docs/formal",
    "docs/port/surface-parity.tsv",
    "docs/port/02-ARCHITECTURE.md",
    "docs/port/PORTING.md",
    "docs/port/BenchmarkHarnessAllowlist.props",
    "BannedSymbols*.txt",
    "src/Playnite.SDK.Abstractions/PublicAPI.Shipped.txt",
    "src/Playnite.SDK.Abstractions/PublicAPI.Unshipped.txt",
    "src/Playnite.SDK.Abstractions/api-baseline",
    "tools/LegacyOracle",
    "tools/V10LibraryFixture",
    ".github/workflows",
    "packaging",
    ".github/CODEOWNERS",
    "scripts/ci",
    "scripts/port",
    "scripts/formal",
    "docs/port/LOCAL-PATH-EXCEPTIONS.md",
)

PORT_INDEX_BOT_EMAIL = "41898282+github-actions[bot]@users.noreply.github.com"
PORT_INDEX_BOT_SUBJECT = "chore(port-index): regenerate aggregates from unit shards"

# A genuine aggregate commit may update the generated docs and the captured
# test-count baseline. Nothing else is eligible, even with the bot identity.
BOT_ALLOWED_EXACT = frozenset({"tests/baseline.json"})


class ClassifierError(RuntimeError):
    """A git query could not produce a trustworthy change set."""


def _git(repo: Path, *args: str) -> str:
    result = subprocess.run(["git", *args], cwd=repo, capture_output=True,
                            text=True, check=False)
    if result.returncode != 0:
        raise ClassifierError(result.stderr.strip() or "git command failed")
    return result.stdout


def repository_protected_paths(repo: Path) -> tuple[str, ...]:
    """Read the protected-path list from plan-guards.yml when it is present."""
    workflow = repo / ".github" / "workflows" / "plan-guards.yml"
    try:
        lines = workflow.read_text(encoding="utf-8").splitlines()
    except OSError:
        return DEFAULT_PROTECTED_PATHS
    for index, line in enumerate(lines):
        if line.strip() != "PROTECTED_PATHS: >-":
            continue
        indent = len(line) - len(line.lstrip())
        values: list[str] = []
        for following in lines[index + 1:]:
            if not following.strip():
                continue
            if len(following) - len(following.lstrip()) <= indent:
                break
            values.extend(following.split())
        return tuple(values)
    return DEFAULT_PROTECTED_PATHS


def is_protected(path: str, patterns: tuple[str, ...]) -> bool:
    for pattern in patterns:
        cleaned = pattern.rstrip("/")
        if not cleaned:
            continue
        if path == cleaned or path.startswith(cleaned + "/"):
            return True
        if fnmatch.fnmatchcase(path, pattern):
            return True
    return False


def _is_safe_relative(path: str) -> bool:
    candidate = Path(path)
    return not candidate.is_absolute() and ".." not in candidate.parts


def is_docs_only_path(path: str, protected: tuple[str, ...] = ()) -> bool:
    """Return True only for ordinary documentation paths."""
    if path in ROOT_DOCUMENTATION:
        return True
    if not path.startswith("docs/"):
        return False
    if any(path.startswith(prefix) for prefix in BEHAVIOUR_PREFIXES):
        return False
    if path in PROTECTED_DOCUMENTATION:
        return False
    if any(path.startswith(prefix) for prefix in PROTECTED_DOCUMENTATION_PREFIXES):
        return False
    if is_protected(path, protected):
        return False
    return True


def is_packaging_sensitive_path(path: str) -> bool:
    """Return True unless the path is known to be outside the publish output."""
    if path in PACKAGING_SENSITIVE_EXACT:
        return True
    if path.startswith("docs/") and path.endswith(PACKAGING_SENSITIVE_DOC_SUFFIXES):
        return True
    if path in ROOT_DOCUMENTATION:
        return False
    return not path.startswith(PACKAGING_INSENSITIVE_PREFIXES)


def _normalise(paths: list[str]) -> list[str] | None:
    normalised: list[str] = []
    for raw in paths:
        path = str(raw).strip().replace("\\", "/")
        if not path:
            continue
        # A control character (notably an embedded newline) has no place in a
        # repository path and could forge a line in GITHUB_OUTPUT. Fail closed.
        if any(ord(character) < 0x20 or ord(character) == 0x7F for character in path):
            return None
        if path.startswith("./"):
            path = path[2:]
        if not _is_safe_relative(path):
            return None
        normalised.append(path)
    return normalised


def _bot_paths_are_generated(paths: list[str]) -> bool:
    return all(path.startswith("docs/") or path in BOT_ALLOWED_EXACT
               for path in paths)


def classify_paths(paths: list[str], protected: tuple[str, ...] = (),
                   bot_commit: bool = False) -> tuple[str, str]:
    """Classify explicit paths, failing closed to ``full``."""
    normalised = _normalise(paths)
    if normalised is None:
        return FULL, "unsafe or absolute path in the change set"
    if not normalised:
        return FULL, "empty change set"
    if bot_commit and _bot_paths_are_generated(normalised):
        return DOCS_ONLY, "port-index aggregate bot commit"
    for path in normalised:
        if not is_docs_only_path(path, protected):
            return FULL, f"{path} is behaviour-bearing, protected, or unknown"
    return DOCS_ONLY, f"{len(normalised)} documentation path(s)"


def classify_packaging(paths: list[str]) -> tuple[bool, str]:
    """Decide whether the change set can alter the packaged output.

    Fails closed: an unsafe path, an empty change set, or any path outside the
    known documentation/test/CI-script allowlist is packaging-sensitive.
    """
    normalised = _normalise(paths)
    if normalised is None:
        return True, "unsafe or absolute path in the change set"
    if not normalised:
        return True, "empty change set"
    for path in normalised:
        if is_packaging_sensitive_path(path):
            return True, f"{path} can change the packaged output"
    return False, f"{len(normalised)} non-packaging path(s)"


def commit_metadata(repo: Path, head: str) -> tuple[str, str]:
    """Return the head commit's author email and subject."""
    output = _git(repo, "log", "-1", "--format=%ae%n%s", head)
    lines = output.splitlines()
    email = lines[0].strip() if lines else ""
    subject = lines[1].strip() if len(lines) > 1 else ""
    return email, subject


def is_port_index_bot_email(email: str, subject: str) -> bool:
    return (email.strip().lower() == PORT_INDEX_BOT_EMAIL
            and subject.strip().startswith(PORT_INDEX_BOT_SUBJECT))


def changed_files(repo: Path, base: str, head: str) -> list[str]:
    """Return files changed between the merge base and head.

    An empty base, an all-zero SHA, or a missing object raises
    ClassifierError so the caller can fail closed instead of guessing.
    """
    base = (base or "").strip()
    head = (head or "").strip() or "HEAD"
    if not base or set(base) == {"0"}:
        raise ClassifierError("no comparison base")
    _git(repo, "cat-file", "-e", f"{base}^{{commit}}")
    _git(repo, "cat-file", "-e", f"{head}^{{commit}}")
    fork = _git(repo, "merge-base", base, head).strip()
    if not fork:
        raise ClassifierError("no merge base")
    # Rename detection would report only the destination, so a rename out of a
    # packaging input into docs/tests/scripts could hide the payload change.
    # Disable it: both the deletion and the addition are classified.
    output = _git(repo, "diff", "--name-only", "-z", "--no-renames",
                  "--diff-filter=ACDMRTUXB", fork, head)
    return [item for item in output.split("\0") if item]


def classify_with_packaging(repo: Path, base: str,
                            head: str = "HEAD") -> tuple[str, str, bool, str]:
    """Classify a git change set on both axes, failing closed on git errors."""
    try:
        files = changed_files(repo, base, head)
        email, subject = commit_metadata(repo, head)
        bot_commit = is_port_index_bot_email(email, subject)
    except (ClassifierError, OSError, UnicodeError):
        reason = "change set or commit metadata could not be read"
        return FULL, reason, True, reason
    classification, reason = classify_paths(
        files,
        protected=repository_protected_paths(repo),
        bot_commit=bot_commit,
    )
    packaging_sensitive, packaging_reason = classify_packaging(files)
    return classification, reason, packaging_sensitive, packaging_reason


def classify(repo: Path, base: str, head: str = "HEAD") -> tuple[str, str]:
    """Classify a git change set, failing closed on any git error."""
    classification, reason, _, _ = classify_with_packaging(repo, base, head)
    return classification, reason


def _github_output_value(value: str) -> str:
    """Keep a reported path or reason on one line so it cannot inject a key."""
    return value.replace("\r", " ").replace("\n", " ")


def write_github_output(path: Path, classification: str, reason: str,
                        packaging_sensitive: bool,
                        packaging_reason: str) -> None:
    docs_only = "true" if classification == DOCS_ONLY else "false"
    sensitive = "true" if packaging_sensitive else "false"
    with path.open("a", encoding="utf-8") as handle:
        handle.write(f"docs_only={docs_only}\n")
        handle.write(f"classification={classification}\n")
        handle.write(f"reason={_github_output_value(reason)}\n")
        handle.write(f"packaging_sensitive={sensitive}\n")
        handle.write(
            f"packaging_reason={_github_output_value(packaging_reason)}\n")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", default="",
                        help="comparison base commit; empty forces the full path")
    parser.add_argument("--head", default="HEAD")
    parser.add_argument("--repo", type=Path, default=Path.cwd())
    parser.add_argument("--github-output", type=Path,
                        help="append docs_only/classification/reason outputs")
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--force-full", action="store_true",
                        help="force full even if the diff looks docs-only")
    parser.add_argument("--files", nargs="*",
                        help="classify an explicit file list instead of a diff")
    args = parser.parse_args(argv)

    if args.force_full:
        classification, reason = FULL, "full path forced for this event"
        packaging_sensitive, packaging_reason = True, "full path forced for this event"
    elif args.files is not None:
        try:
            email, subject = commit_metadata(args.repo, args.head)
            bot_commit = is_port_index_bot_email(email, subject)
        except (ClassifierError, OSError):
            bot_commit = False
        classification, reason = classify_paths(
            args.files,
            protected=repository_protected_paths(args.repo),
            bot_commit=bot_commit,
        )
        packaging_sensitive, packaging_reason = classify_packaging(args.files)
    else:
        classification, reason, packaging_sensitive, packaging_reason = \
            classify_with_packaging(args.repo, args.base, args.head)

    if args.json:
        print(json.dumps({
            "classification": classification,
            "reason": reason,
            "packaging_sensitive": packaging_sensitive,
            "packaging_reason": packaging_reason,
        }))
    else:
        print(f"classification={classification}")
        print(f"reason={reason}")
        print(f"packaging_sensitive={str(packaging_sensitive).lower()}")
        print(f"packaging_reason={packaging_reason}")
    if args.github_output:
        write_github_output(args.github_output, classification, reason,
                            packaging_sensitive, packaging_reason)
    return 0


if __name__ == "__main__":
    sys.exit(main())
