# Fix plans: Library Import and automatic matching

Written 15/09/2026 against `feature/dev-setup` (`3eeb2736`, which is upstream `canary` `a630572e` plus the dev setup commit). Five read-only code audits produced 39 confirmed defects across the Library Import feature, the manual import endpoint, library add and naming, the unmatched scan, and the automatic download and scan paths. The five plans in this directory bundle those defects by root cause and are ordered by how much library damage each one causes.

Every claim in these plans was traced to code with a `file:line` reference at the time of writing. Line numbers drift. Re-read the quoted code before editing and treat a mismatch as a signal to re-verify, not to skip the step.

## How the Library Import feature works today

1. `POST api/v1/rootfolders/{id}/scan-unmatched` (`listenarr.api/Features/Library/RootFoldersController.cs:388`) queues an unmatched scan.
2. `UnmatchedScanProcessor.ScanAsync` (`listenarr.infrastructure/Library/Scanning/UnmatchedScanBackgroundService.cs:221`) walks the root, drops files already tracked, groups the rest by parent directory and then by filename stem or embedded `album` tag (`UnmatchedScanProcessor.Grouping.cs`), and emits one `UnmatchedFileResult` row per group with title, author, ASIN and series taken from one representative file.
3. The frontend store (`fe/src/stores/libraryImport.ts`) searches each row through `POST /search` with `{mode:'Advanced', title, author, cap:5}` or `{asin}`, takes the first result, and ticks the row.
4. "Import selected" calls `POST api/v1/library/add` with `destinationPath` set to the book's current folder (action `none`) or the root folder path (action `move` or `hardlink/copy`), then `POST api/v1/library/manual-import` with the files and the new audiobook id. On 409 it does `PUT api/v1/library/{id} {basePath: rootFolderPath}` and imports anyway.

The word "automatic matching" covers three separate mechanisms, and only the first is what Library Import uses:

- The frontend's auto-select in step 3. No threshold at all. Plan 01.
- Queue polling that rebinds a download record to whichever client item has a similar title. Plan 05.
- The scan sweep that attributes every unowned file under a title-matching ancestor folder to one audiobook. Plan 05.

`listenarr.application/Audiobooks/Matching/AudiobookMatchingService.cs` looks like the matcher but has no callers and no DI registration. It is dead code and is not involved in any of this.

## The plans, in priority order

| # | Plan | Root cause | Damage it prevents |
|---|---|---|---|
| 01 | [Library Import matching](01-library-import-auto-match-confidence.md) | The author-plus-title search walks the whole author catalogue (about 126 requests per row) and then drops the right book with a substring filter; no confidence gate on auto-select; the fallback scores against the raw `AUTHOR:x TITLE:y` string; the fix-up modal uses the same path | Obvious books matching nothing, the wrong book being imported, and the slow fix-up loop |
| 02 | [Unmatched scan grouping and detection](02-unmatched-scan-grouping-and-detection.md) | Grouping keys on filename stems and substring overlap; tag reading is silently skipped on NAS mounts and on any ffprobe failure; path parsing needs `YYYY - Title` folders | One book becoming 30 rows, two books becoming one row, rows with no title or author to search on |
| 03 | [Import destination and merge guards](03-import-destination-and-merge-guards.md) | Manual import registers files onto any audiobook and rewrites its BasePath without the guards the scan path has; the frontend sends the root folder as the destination and rebases existing books onto it | A wrong match merging two books into one entity and repointing the folder; existing books' DB paths rewritten away from disk |
| 04 | [Unify naming variables and the custom-BasePath predicate](04-unify-naming-and-custom-basepath.md) | Five naming-variable builders and two "is this path user-pinned" predicates disagree | Organise moving every in-place import out of its folder; import and rename planning different paths for the same book |
| 05 | [Download queue rebinding and scan sweep](05-download-queue-rebinding-and-scan-sweep.md) | Title-similarity match persists client identifiers over an existing binding; blank BasePath plus default-root fallback lets a scan claim a whole series folder | The wrong torrent's files imported into a book; one audiobook swallowing every sibling book |

| 06 | [Bulk series assignment](06-bulk-series-assignment.md) | Convenience, not a defect: fixing series one book at a time is the only option today | Lets the user repair series membership for many books in one action, with an Organize preview afterwards |

First pass agreed on 15/09/2026: plans 01 and 02 (Library Import and matching) plus 06 (bulk series repair, for cleaning up afterwards). Plans 03 to 05 wait.

Plans 01 and 02 are independent of each other and should go first. Plan 03 and plan 04 both touch `ManualImportPathPlanner.cs` and the frontend 409 branch, so merge one before starting the other, or coordinate on those two files. Plan 05 is independent.

## Running a plan in a worktree

Each plan is written for an agent with no session context. Give it the plan file and this README. Suggested prompt:

```
Read docs/plans/README.md and docs/plans/NN-<name>.md in full before touching anything.
Work in a git worktree on a new branch named as the plan suggests, based on feature/dev-setup.
Implement the plan completely. Do not narrow the scope. Do not comment out or delete existing
tests to make them pass; if a test pins the buggy behaviour, rewrite it to pin the fixed
behaviour and say so in the commit message. Run the backend suite in the container and the
frontend checks before you finish. Report every acceptance criterion as met or not met, with
the test output that proves it.
```

Base the branch on `feature/dev-setup`, not `canary`. The dev setup commit carries `NuGet.config`, `scripts/test-backend-docker.sh` and `CLAUDE.md`, none of which are on `canary` yet. Once that branch is merged, rebase onto `canary`.

## Non-negotiable environment facts

- Backend tests: `scripts/test-backend-docker.sh [--filter FullyQualifiedName~ClassName]`. Never `dotnet test` on the Mac. Docker must be running. Baseline is 3116 passed, 2 failed, 130 skipped. The two failures (`MoveSourceManifestServiceTests.BuildAsync_CompanionAuthorizationRootTemporarilyUnavailable_DoesNotSilentlyOmitCompanion`, `FileSystemSafetyDeletionTests.TryDeleteFile_InaccessibleParent_IsNotTreatedAsMissing`) are container-as-root artifacts. Anything else is yours.
- Frontend: `cd fe && npm run type-check && npm run test:unit && npm run lint:check`. If everything fails at import, `npm ci` in `fe/`.
- Formatting: `dotnet format listenarr.slnx --no-restore` before pushing. The formatter rejects alignment padding.
- Layering is enforced by the pre-commit hook: `listenarr.api/**` may not mention `Listenarr.Infrastructure` except `Program.cs`; `listenarr.application/**` may not mention it at all. No `async void`.
- Test conventions are in `.claude/rules/tests.md`: class named `{TestedClass}Tests` inheriting `BaseTests`, `Init()` before test data, builders under `tests/Builders/`.
- Every API response shape change needs the matching type in `fe/src/types/index.ts` updated in the same commit.
- `npm run dev` is plain `dotnet run`, so restart the API after backend edits.

## Findings not covered by the five plans

These are confirmed and worth fixing, but they are not in the top five because they block work or mislead rather than damage the library. Each has a file:line trail in the audit notes below.

- One unreadable directory or one concurrent write anywhere in the library aborts the whole unmatched scan, and the user sees only "Review the server logs" (`UnmatchedScanBackgroundService.cs:286-292`, `UnmatchedScanQueueService.cs:47-50`). Per-path issues should become per-row diagnostics.
- Companion file failures during manual import are invisible: `importedCount` counts audio only and the response never mentions companions (`ManualImportController.cs:323-340`, `:385-393`). Upstream #831.
- `matchedAudiobookId` of 0 or absent gives an opaque 500 and kills the whole batch, because the lock preamble throws before the per-item guard (`ManualImportController.Coordination.cs:15-33`, `FileRegistrationRecoveryService.cs:85-88`). Upstream #958.
- `registration_recovery_pending` can never clear when a committed move cannot retire its source: nothing marks the journal NeedsAttention and restart reconciles with `failWhenStillPending: false` (`FileRegistrationRecoveryService.cs:345-378`, `FileRegistrationRecoveryProbe.cs:21-28`). Upstream #891.
- Four distinct publication failures return the identical string "The file could not be published and registered safely." (`ManualImportController.ProcessItem.cs:142, 319, 348, 369`). The DTO already has `WarningCode` and `SkipReason` fields that nothing sets.
- `AudiobookFile.Size` is read from the `/proc/<pid>/fd/<n>` path, which is a 64-byte magic symlink (`AudiobookFileService.cs:330-333`, `AudiobookFileService.PhysicalGeneration.cs:277-280`). Upstream #821, upstream PR #901 is open.
- A 429 or timeout from Audible returns an empty 200 and the row is marked searched, so "Start matching" never retries it (`AudibleApiClient.cs:83-101`, `libraryImport.ts:383-386`). Partly addressed inside plan 01; upstream PR #910 is open.
- `AudiobookMatchingService.cs` and its interface are dead code. Delete them so nobody wires fuzzy download-to-audiobook attribution back in.
- Preview path (`LibraryPreviewPathWorkflow.cs:41-51`) and the real add use different planners, so the preview describes a path the add never computes when a destination is supplied.
- Author ASIN list is positional but skips failed lookups, so `authors[i]` and `authorAsins[i]` can disagree (`LibraryAddService.Enrichment.cs:110-125`). Upstream #938.

## Upstream state worth knowing

Upstream `Listenarrs/Listenarr` has open PRs touching some of this: #915 (destination equal to a root plans the book folder), #984 (naming table casing), #910 (Audible timeout vs zero-match), #901 (proc-fd file size), #933 (retry a failed import), #964 (DbContext race during polling). None of them addresses the auto-match threshold, the grouping logic, the rename-vs-import predicate split, the merge guard, or the queue rebinding. Check whether any have merged before duplicating them, but do not wait on them.
