You are running the first fix pass on the Listenarr fork at /Users/gianni.camilleri/Solutions/personal/Listenarr. The goal of this pass is to make Library Import and book matching work, and to give the user a fast way to repair series membership afterwards. Nothing else.

Start by reading, in full, before touching anything:

1. CLAUDE.md at the repo root and the three files under .claude/rules/
2. docs/plans/README.md
3. docs/plans/01-library-import-auto-match-confidence.md
4. docs/plans/02-unmatched-scan-grouping-and-detection.md
5. docs/plans/06-bulk-series-assignment.md

The plans were written on 15/09/2026 against branch feature/dev-setup at commit 3eeb2736. Every claim in them carries a file:line reference. Line numbers drift, so re-read the quoted code before you edit it. If the code no longer matches the quote, stop and re-verify the finding rather than skipping the step.

## How to run it

Use three git worktrees, each on its own branch based on feature/dev-setup (not canary; the container test script and NuGet.config only exist on feature/dev-setup):

- .claude/worktrees/plan-01 on branch fix/library-import-matching, implementing plan 01
- .claude/worktrees/plan-02 on branch fix/unmatched-scan-grouping, implementing plan 02
- .claude/worktrees/plan-06 on branch feat/bulk-series-assignment, implementing plan 06

Spawn one subagent per worktree and run them in parallel. Give each subagent the README and its plan file, tell it which worktree and branch it owns, and tell it not to touch the other worktrees. Each subagent implements its plan completely, runs the gates listed below, commits on its branch with clear messages, and reports every acceptance criterion in its plan as met or not met with the test output that proves it.

Known overlap: plans 01 and 02 both edit fe/src/types/index.ts and fe/src/stores/libraryImport.ts, and plan 01 consumes the durationSeconds field that plan 02 adds to unmatched rows. Plan 01 must treat that field as optional so it can land first. When both are done, integrate in this order on a new branch integration/first-pass based on feature/dev-setup: merge plan 01, run the full gates; rebase plan 02 onto that and merge, run the full gates; merge plan 06, run the full gates. Resolve conflicts yourself. Do not squash away the per-plan history.

## Rules that are not negotiable

- Do not narrow the scope of a plan. If a step turns out to be blocked or wrong, finish everything else, then say exactly what you left out and why. Scaling down is the user's call.
- Do not comment out, delete or weaken an existing test to make it pass. Several tests pin the buggy behaviour on purpose (the plans name them). Rewrite those to pin the fixed behaviour and say so in the commit message.
- Backend tests run only through scripts/test-backend-docker.sh. Never run dotnet test on this Mac; it deadlocks. Docker must be running. Baseline is 3116 passed, 2 failed, 130 skipped. The two known failures are listed in CLAUDE.md and are container-as-root artifacts. Any other failure is yours.
- Frontend gates: cd fe && npm run type-check && npm run test:unit && npm run lint:check. If every test file fails at import, run npm ci in fe/ first.
- Run dotnet format listenarr.slnx --no-restore before every commit. The formatter rejects alignment padding.
- Layering is enforced by the pre-commit hook: listenarr.api may not reference Listenarr.Infrastructure except in Program.cs, and listenarr.application may not reference it at all. No async void.
- Every changed API response shape gets its matching type in fe/src/types/index.ts in the same commit.
- Follow .claude/rules/tests.md for test shape: class named {TestedClass}Tests inheriting BaseTests, Init() before test data, builders from tests/Builders/.
- The API dev server is plain dotnet run, not watch. Restart it after backend edits when you do the manual checks.
- You cannot reach Audible from the test container. Plan 01 lists the four real Audible responses to capture as fixtures; use them.
- Push branches to origin only. Do not open pull requests against the upstream repository, and do not open any pull request until the user asks.

## Manual verification

Plan 01 acceptance criterion 10 and plan 06 acceptance criterion 4 are manual checks in the running app. Run npm run dev from the repo root of the integration worktree, use the dev SQLite database under .env/development/config/, and check: a Library Import row with author "Brandon Sanderson" and title "Mistborn, The Final Empire" auto-matches to ASIN B004SOK2SE; a doubtful row can be corrected from the row itself without opening a modal; two duplicate series tiles can be merged from a series page and the Organize preview shows the folder moves without performing them. Say plainly if a manual check could not be performed and why.

## Report

When finished, report:

- For each plan: the branch, the commit range, each acceptance criterion as met or not met with the proving test names, and anything left undone with the reason.
- The integration branch name and the final gate output (backend counts, frontend results).
- Any finding in a plan that turned out to be wrong or already fixed, with the evidence.
- Anything you found along the way that is worth a follow-up but was out of scope.

Do not report completion until every gate has been run on the integration branch and passed, with output to show for it.
