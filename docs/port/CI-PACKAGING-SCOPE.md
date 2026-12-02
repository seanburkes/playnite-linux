# CI packaging scope

Phase 2 of the CI cost work. Phase 1 added the docs-only fast path and the nightly
`full-verify` backstop; this split keeps the required packaging contexts reporting while
stopping the complete AppImage/Flatpak matrix from running on every pull request.

## Required, nightly and release split

| Surface | Trigger | What runs | Failure visibility |
| --- | --- | --- | --- |
| `packaging` / `packaging-scope` | Every PR, `main` push, merge group, manual dispatch, reusable call | Reads the base-commit classifier and emits `packaging_sensitive`. An empty, unreadable, unknown or forced report is sensitive. | A failed scope job leaves the required packaging contexts skipped, so the PR cannot merge. |
| `packaging` / `AppImage packaging smoke`, `Flatpak packaging smoke` | Every PR | Required x64 contexts. A non-sensitive change set runs an explicit `Packaging not required for this change` step and reports success; a sensitive change set runs the unchanged x64 build and smoke. | A failed build or smoke fails the required context. |
| `packaging` / `AppImage ARM64 packaging smoke`, `Flatpak ARM64 packaging smoke` | Packaging-sensitive PRs only | Advisory ARM64 smoke on `ubuntu-24.04-arm`. On a non-sensitive PR the job is skipped without allocating an ARM runner; the check name still appears as skipped. | A failure fails the workflow; the contexts stay advisory. |
| `packaging-nightly` / `packaging` | Schedule `43 6 * * *`, manual dispatch | Forces the complete four-job matrix: AppImage and Flatpak on `ubuntu-24.04` and `ubuntu-24.04-arm`. | `verify-result` fails the run unless `needs.packaging.result` is `success`. |
| `release` / `packaging`, `release checksums` | `v*` tag push, manual dispatch | Reuses `packaging.yml` with `force_full: true`, uploads all four complete artifacts, downloads them into one directory, fails unless exactly four artifacts are present, and uploads `SHA256SUMS`. | A missing artifact, failed smoke or checksum step fails the run. |
| `full-verify` / `linux`, `guards` | Schedule `17 5 * * *` | Unchanged full compile/test/fuzz/formal/guards backstop. It no longer calls `packaging.yml`; the packaging matrix lives in `packaging-nightly` so it is not run twice a night. | `verify-result` fails the run unless both reusable workflows succeed. |

The seven required contexts are unchanged: `inventory-and-parity`, `formal`,
`linux-build-and-test`, `AppImage packaging smoke`, `Flatpak packaging smoke`,
`guard-inventory` and `unit-evidence`. The packaging workflows still use no workflow-level
`paths`/`paths-ignore` filters and no `continue-on-error`, so a required context reports rather
than staying pending.

## Packaging-sensitive paths

The classifier (`scripts/ci/classify_changes.py`) uses a narrow non-sensitive allowlist. Every
path outside it is packaging-sensitive, which makes a new top-level directory or file a
packaging build by default.

Packaging-sensitive (examples, not an exhaustive list):

- `.github/workflows/**` — any workflow change, including `packaging.yml`, `release.yml`,
  `packaging-nightly.yml`, `linux-ci.yml` and the guards. The change could otherwise skip the
  very check that is meant to catch it.
- `packaging/**` — AppImage/Flatpak manifests, `assemble.sh`, `AppRun`, installers, verifiers,
  `flatpak-runtime-lock.json` and the packaging tests.
- `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`,
  `global.json`, `Playnite.slnx`, `BannedSymbols*.txt`, and any other root build input.
- Published project sources: `src/Playnite.Cli/**`, `src/Playnite.Desktop/**`,
  `src/Playnite.Core/**`, `src/Playnite.SDK/**`, `src/Playnite.SDK.Abstractions/**`,
  `src/Playnite.Platform/**`, `src/Playnite.Platform.Linux/**`,
  `src/Playnite.LegacyImport/**`, `src/Playnite.LegacyImport.Contracts/**`, and their
  `packages.lock.json` files.
- Packaged tools: `tools/p5-008-steam-portal/**`, `tools/p5-008-launch/**`,
  `tools/p5-008/SteamAcceptance/**`, plus any native library, `.so`, helper binary or
  `runtimes/**` payload they or the published projects load.
- Unknown paths, empty change sets, unreadable diffs, absolute paths and `..` paths.

Not packaging-sensitive (cannot reach the published bytes):

- Ordinary documentation, including `docs/**`, the root `README.md`/`AGENTS.md`/`LICENSE.md`
  set, and `docs/formal/**`. Protected status does not matter here: a doc change still cannot
  change the packaged bytes.
- `tests/**`, including fixtures, goldens and `tests/baseline.json`.
- `scripts/**`, including the CI policy scripts and this classifier.
- `.agents/**`.

Notes:

- This axis is independent of the docs-only fast path. A test-only PR is `full` for
  `linux-ci` (tests are behaviour-bearing) but not packaging-sensitive, so it skips packaging.
- The port-index bot commit is docs-only and therefore not packaging-sensitive; it also carries
  `[skip ci]`.
- The classifier is read from the base commit, so a PR cannot weaken the classifier to make its
  own packaging skip. Until this change is merged, the base classifier emits no
  `packaging_sensitive` value; the workflow treats that empty value as sensitive and runs the
  full matrix. The bootstrap run for this PR shows the notice
  `Keeping the complete packaging matrix (classifier reported packaging_sensitive='<empty>')`.

## Measurement

Method: GitHub Actions REST API (`/repos/{owner}/{repo}/actions/runs/{id}/jobs`). Wall time is
the earliest job `started_at` to the latest job `completed_at` in the run. Runner-minutes are
the sum of each job's `started_at` to `completed_at`, so they include queue-free job setup and
teardown but not the time a job waits for a runner. Values are rounded to one decimal minute.
The command used to read them was `gh-axi api .../runs/<id>/jobs --jq ...` on the run ids below.

| Case | Before | After | Reduction |
| --- | --- | --- | --- |
| Non-packaging PR (test + unit-shard changes, PR #280, run `46224224380`) | 220 s wall, 10.1 runner-min (four-job matrix) | about 15 s wall, about 0.3 runner-min (one scope job plus two x64 early-exit jobs; modelled, see note) | about 93% wall, about 97% runner-min |
| Packaging-sensitive PR (PR #304, run `46771112547` → PR #305, run `46787820858`) | 199 s wall, 9.4 runner-min | 295 s wall, 11.8 runner-min | dominated by Flatpak run variance (+10 s scope job; observed Flatpak x64 ranged 191-283 s across runs) |
| Nightly full matrix (`full-verify` run `46774248549` → `packaging-nightly` shape) | 260 s wall, 11.0 runner-min | about 300 s wall, about 11.9 runner-min | unchanged matrix plus the 10 s scope job and a 5 s `verify-result` job |

The non-packaging "after" row is modelled rather than measured because this PR's own diff
changes workflows and the classifier, so every run of it is packaging-sensitive by design. The
model uses the measured `packaging-scope` job (10 s) plus two x64 jobs that contain only the
`Packaging not required for this change` echo and job setup/teardown (about 5 s each, no
checkout, no Python, no .NET, no runner for ARM64). The first non-sensitive PR after merge will
confirm the measured number. The packaging-sensitive and nightly rows use measured job
durations from the linked runs; the Flatpak job is the dominant, variable term.

ARM64 is not dropped: it runs on every packaging-sensitive PR, every nightly matrix and every
release. The ordinary-PR saving is the absence of both ARM runners plus the three build/publish
bodies that no longer run.

## Signing follow-up

The release workflow emits SHA-256 checksums only. It does not invent or load a signing key,
does not claim an unsigned artifact is signed, and leaves the minisign/cosign decision and key
custody to a follow-up. The accepted follow-up question is: SHA-256 plus a detached
minisign/cosign signature over `SHA256SUMS`, with the public key committed and the private key
held outside the repository; until that decision is recorded, `packaging/README.md` continues
to say no signing or update channel is provided.
