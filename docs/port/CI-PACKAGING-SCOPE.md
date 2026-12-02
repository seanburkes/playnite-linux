# CI packaging scope

Phase 2 of the CI cost work. Phase 1 added the docs-only fast path and the nightly
`full-verify` backstop; this split keeps the required packaging contexts reporting while
stopping the complete AppImage/Flatpak matrix from running on every pull request.

## Required, nightly and release split

| Surface | Trigger | What runs | Failure visibility |
| --- | --- | --- | --- |
| `packaging` / `packaging-scope` | Every PR, `main` push, merge group, manual dispatch, reusable call | Reads the base-commit classifier and emits `packaging_sensitive`. An empty, unreadable, unknown, head-only or forced report is sensitive. | A failed scope job makes each required packaging leg start and fail its explicit "scope could not be classified" step, so the PR is red rather than silently skipped. |
| `packaging` / `AppImage packaging smoke`, `Flatpak packaging smoke` | Every PR | Required x64 contexts. A non-sensitive change set runs an explicit `Packaging not required for this change` step and reports success; a sensitive change set runs the unchanged x64 build and smoke. | A failed build or smoke fails the required context. |
| `packaging` / `AppImage ARM64 packaging smoke`, `Flatpak ARM64 packaging smoke` | Every PR; real ARM build only when packaging-sensitive | Advisory ARM64 smoke on `ubuntu-24.04-arm` for a sensitive change set. On a non-sensitive PR the same named leg runs the logged `Packaging not required for this change` early exit on an x64 runner, so the context reports success with no ARM runner and no ARM packaging. | A failure fails the workflow; the contexts stay advisory. |
| `packaging-nightly` / `packaging` | Schedule `43 6 * * *`, manual dispatch | Forces the complete four-job matrix: AppImage and Flatpak on `ubuntu-24.04` and `ubuntu-24.04-arm`. | `verify-result` fails the run unless `needs.packaging.result` is `success`. |
| `release` / `packaging`, `release checksums` | `v*` tag push, manual dispatch | Reuses `packaging.yml` with `force_full: true`, downloads all four complete artifacts into one directory, fails unless exactly four are present, writes `SHA256SUMS`, and uploads the complete set as `Playnite-Linux-release`. | A missing artifact, failed smoke or checksum step fails the run. |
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
- `docs/port/BenchmarkHarnessAllowlist.props` and any other `.props`/`.targets` under `docs/`:
  `Directory.Build.props` imports the allowlist into every published project, so the
  documentation prefix is not sufficient.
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
- The classifier script is read from the base commit, so a PR cannot rewrite the classifier to
  make its own packaging skip. The workflow wiring itself remains a protected path gated by
  `plan-guards` and the `oracle-change` label. Until this change is merged, the base classifier
  emits no `packaging_sensitive` value; the workflow treats that empty value (and a classifier
  that could only be read from the head commit) as sensitive and runs the full matrix. The
  bootstrap run for this PR shows the notice
  `Keeping the complete packaging matrix (classifier source='base', reported='<empty>')`.
- Rename detection is disabled for the change set, so a rename is classified as a deletion plus
  an addition. Renaming a packaged input into `docs/`, `tests/` or `scripts/` therefore stays
  sensitive instead of hiding behind the new path.
- Paths containing control characters are rejected as unsafe and classified sensitive; a
  reported path is kept on one line so it cannot forge a `GITHUB_OUTPUT` key.
- A failed `packaging-scope` job does not silently skip the required x64 contexts: each matrix
  leg starts, fails the explicit "scope could not be classified" step, and reports red.

## Measurement

Method: GitHub Actions REST API (`/repos/{owner}/{repo}/actions/runs/{id}/jobs`). Wall time is
the earliest job `started_at` to the latest job `completed_at` in the run. Runner-minutes are
the sum of each job's `started_at` to `completed_at`, so they include queue-free job setup and
teardown but not the time a job waits for a runner. Values are rounded to one decimal minute.
The command used to read them was `gh-axi api .../runs/<id>/jobs --jq ...` on the run ids below.

| Case | Before | After | Reduction |
| --- | --- | --- | --- |
| Non-packaging PR (test + unit-shard changes, PR #280, run `46224224380`) | 220 s wall, 10.1 runner-min (four-job matrix) | about 20 s wall, about 0.5 runner-min (one scope job plus four check-name early exits; modelled, see note) | about 91% wall, about 95% runner-min |
| Packaging-sensitive PR (PR #304, run `46771112547` → PR #305, runs `46789885461` and final-HEAD `46790765342`) | 199 s wall, 9.4 runner-min | 264-330 s wall, 10.5-11.8 runner-min | dominated by Flatpak run variance (+9-12 s scope job; observed Flatpak x64 ranged 191-319 s across runs) |
| Nightly full matrix (`full-verify` run `46774248549` → `packaging-nightly` shape) | 260 s wall, 11.0 runner-min | about 270-330 s wall, about 10.5-11.8 runner-min | unchanged matrix plus the scope job and a 5 s `verify-result` job; run variance dominates |

The non-packaging "after" row is modelled rather than measured because this PR's own diff
changes workflows and the classifier, so every run of it is packaging-sensitive by design. The
model uses the measured `packaging-scope` job (10 s) plus four check-name legs that contain only
the `Packaging not required for this change` echo and job setup/teardown (about 5 s each, no
checkout, no Python, no .NET; the two ARM64-named legs stay on an x64 runner). The first
non-sensitive PR after merge will confirm the measured number. The packaging-sensitive and
nightly rows use measured job durations from the linked runs; the Flatpak job is the dominant,
variable term.

ARM64 is not dropped: it runs on every packaging-sensitive PR, every nightly matrix and every
release. The ordinary-PR saving is the absence of both ARM runners plus the three build/publish
bodies that no longer run.

## Signing follow-up

The release workflow emits SHA-256 checksums only and uploads the artifacts plus `SHA256SUMS`
to the Actions run. Attaching that set to a GitHub Release and publishing an update channel are
part of the same follow-up, not this slice. It does not invent or load a signing key and does
not claim an unsigned artifact is signed. The accepted follow-up question is: SHA-256 plus a
detached minisign/cosign signature over `SHA256SUMS`, with the public key committed and the
private key held outside the repository; until that decision is recorded,
`packaging/README.md` continues to say no signing or update channel is provided.
