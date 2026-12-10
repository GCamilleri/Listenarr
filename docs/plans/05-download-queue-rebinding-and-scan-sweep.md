# Plan 05: Download queue rebinding and the scan boundary sweep

Branch: `fix/automatic-attribution-guards`, based on `feature/dev-setup`. Read `docs/plans/README.md` first.

## Why this matters

These are the two automatic mechanisms, outside Library Import, that attach files to the wrong book without anyone choosing. The download pipeline itself is sound: a grab stores the `AudiobookId` on the download record (`listenarr.application/Downloads/Submission/DownloadRecordFactory.cs:34`) and the processing job refuses to guess if it is missing (`DownloadProcessingJobProcessor.cs:180-195`). The hole is upstream of that: every queue poll re-decides which client item a download record belongs to, and a title-similarity match is enough to overwrite the stored torrent hash. Once that happens, completion imports the other torrent's files into the book.

The second mechanism is the authoritative scan. When an audiobook has a blank `BasePath` and a scan is queued with no path, the scan root silently becomes the whole default root folder, the sweep attributes every unowned file under any ancestor directory whose name equals the title, and `BasePath` is then set to that ancestor with none of the widening guards applying. One audiobook can swallow a whole series folder. This is the unfinished half of upstream #765.

## Confirmed defects

### Q1. Title-similarity match persists client identifiers over an existing binding

`listenarr.application/Downloads/Queue/DownloadQueueService.cs:126-139`: for each client queue row, `DownloadQueueMetadataMatcher.FindBestMatchingDownload` picks a download record, then `PersistDiscoveredClientIdentifiersAsync` is called unconditionally.

`:419-453`:

```csharp
if (matchedDownload == null ||
    string.IsNullOrWhiteSpace(originalClientId) ||
    string.Equals(originalClientId, matchedDownload.Id, StringComparison.OrdinalIgnoreCase))
{
    return;
}
...
var existingClientDownloadId = DownloadQueueMetadataMatcher.GetMetadataString(matchedDownload.Metadata, "ClientDownloadId");
if (!string.Equals(existingClientDownloadId, originalClientId, StringComparison.OrdinalIgnoreCase))
{
    matchedDownload.Metadata["ClientDownloadId"] = originalClientId;
    await downloadRepository.UpdateMetadataAsync(matchedDownload.Id, "ClientDownloadId", originalClientId);
}
...
    if (!string.Equals(existingTorrentHash, originalClientId, StringComparison.OrdinalIgnoreCase))
    {
        matchedDownload.Metadata["TorrentHash"] = originalClientId;
        await downloadRepository.UpdateMetadataAsync(matchedDownload.Id, "TorrentHash", originalClientId);
    }
```

There is no check that the record is already bound to a different, live client item. The score that authorises this write comes from `listenarr.domain/Downloads/Download.cs:408-452` `QueueItem.GetMatchScore`: 4 for id equality, 3 for `ClientDownloadId` or `TorrentHash` equality, 2 for `TitleUtils.TitlesExactlyMatch`, 2 for `IsMatchingTitle` plus `TitleContainsArtist`, lower for weaker title matches. `TitleUtils.AreTitlesSimilar` (`listenarr.domain/Common/TitleUtils.cs:85-90`) accepts a substring or in-order token subsequence. The ambiguity guard in `DownloadQueueMetadataMatcher.cs:54` only fires at score 1. The candidate pool is every non-failed download for that client (`listenarr.infrastructure/Persistence/EfDownloadRepository.cs:102-105`).

Scenario: a shared qBittorrent holds an unrelated "Brandon Sanderson - The Way of Kings Part 2 [MP3]". The poll scores it 2 against the Book 1 download record, rebinds `TorrentHash`, and on completion `DownloadItemService.cs:48` resolves the wrong torrent's files (`QbittorrentImportItemResolver.cs:80-90` prefers `Metadata["TorrentHash"]`) and `DownloadImportService` copies them into Book 1's folder.

`tests/Features/Application/Downloads/Queue/DownloadQueueServiceReconciliationTests.cs:1116` asserts persist-on-title-match as intended; `:1331` covers only the score-1 ambiguity case. Nothing covers overwriting an existing hash.

### S1. Blank `BasePath` plus default-root fallback lets the sweep claim a whole folder tree

Three pieces:

1. Scan root fallback. `listenarr.infrastructure/Library/Scanning/ScanJobProcessor.cs:190-193` uses `audiobook.BasePath` when the mode is `ResolveCurrentAudiobookPath`, else `job.Path`. `ScanPathAuthorizationService.cs:114-150` falls back to the default root folder when the preferred path is blank, while `ScanJobProcessor.cs:343-362` keeps `AllowReconciliation: true` and authoritative scope. `listenarr.api/Features/Library/LibraryScanQueueWorkflow.cs:75-77` reaches this with a null path, and `listenarr.application/Audiobooks/Jobs/ScanQueueService.cs:101-113` hardcodes `IsAuthoritativeScope: true` for the post-import overload.

2. The sweep. `ScanFileDiscovery.cs:208-236`:

```csharp
foreach (var boundary in strongBoundaries)
{
    foreach (var candidate in enumeration.Candidates)
    {
        ...
        if (CanClaimNewPath(candidate, selectedStableIdentifierBoundary, owned, semantics)
            && FileSystemPathIdentity.IsSameOrInside(candidate, boundary, semantics))
        {
            attributed.Add(candidate);
            boundaries[candidate] = boundary;
        }
    }
}
```

Every unowned candidate inside the boundary is attributed with no per-file test. The boundary comes from `ScanFileDiscovery.Metadata.cs:109-133` `TryFindTitleBoundary`, which walks ancestors and accepts any directory whose normalised segment equals a title token.

3. Widening. `AudiobookScanService.Paths.cs:184-187`:

```csharp
if (string.IsNullOrWhiteSpace(existingBasePath))
{
    return plannedBasePath;
}
```

A blank existing base skips every guard below it (`MoveOwned`, `FocusedScan`, `BasePathWideningRejected` at `:223-233`, `BasePathConflict` at `:235-244`). `ConfiguredRootBasePathRejected` (`:122-137`) fires only when the planned base equals the scan root, so a series folder one level down passes.

Scenario: audiobook 77 "The Stormlight Archive" with blank `BasePath`. A scan with no path resolves to the whole library. Files under `/library/Brandon Sanderson/The Stormlight Archive/Book 03 - Oathbringer/` are inside a boundary whose segment equals the title. The sweep attributes all five books, `BasePath` becomes the series directory, `ClaimAttributedFilesAsync` registers everything to 77.

The guards that already exist and must be preserved: `ScanFileDiscovery.cs:60-69` skips files owned by another audiobook; `:145-154` discards evidence on multiple strong boundaries; `MetadataMatchesAudiobook` (`Metadata.cs:64-78`) requires exact normalised title equality; `IsSameOrInside` appends the separator before `StartsWith` (`FileSystemPathIdentity.cs:193-197`) so `/lib/Author/Book` does not match `/lib/Author/Book 2`. Reconciliation deletion is well guarded (`AudiobookScanService.Reconciliation.cs:19-27`, `:80-107`, `:244-257`) and no mass-deletion path was found.

## Approach

### Step 1. Never overwrite a live binding on a title match (Q1)

In `DownloadQueueService.PersistDiscoveredClientIdentifiersAsync`, pass in the match score (change `FindBestMatchingDownload` to return the score alongside the download, or recompute it) and apply:

- Score 3 or 4 (identity): the identifiers already agree by definition; nothing to write except filling a missing `TorrentHash` for a torrent client.
- Score 2 or lower (title-based): write `ClientDownloadId`/`TorrentHash` only when the record has no binding yet (`existingClientDownloadId` and `existingTorrentHash` both blank). If it already has one, do not overwrite. Log at DEBUG that a title-similar client item was seen and ignored. Enrichment of the queue view (`:141-158`, title, author, audiobook id, language) may still use the title match for display; that is what it was for.
- Additionally, when the record's existing binding still resolves to a live item in the current client snapshot (the poll has the full `clientQueue` in scope at `:116`), never rebind regardless of score.

Consider tightening `DownloadQueueMetadataMatcher.FindBestMatchingDownload` so the ambiguity guard applies to score 2 as well as 1 when more than one candidate ties. Read `DownloadQueueServiceReconciliationTests.cs:1116` and `:1331` first and rewrite the one that pins overwrite-on-title-match, stating why in the commit.

Tests to add in `DownloadQueueServiceReconciliationTests.cs`: a record bound to hash A, a queue snapshot containing A and a title-similar B, after the poll the record still has hash A; a record with no binding and a title-similar item gets bound (current behaviour, kept); a record bound to hash A where A is absent from the snapshot and a title-similar B is present, still not rebound (a stalled or removed torrent is not evidence for B).

### Step 2. Stop the blank-BasePath widening and the default-root fallback for audiobook-scoped scans (S1)

- `ScanPathAuthorizationService.cs:114-150`: when the request is audiobook-scoped (`ResolveCurrentAudiobookPath`) and the audiobook's `BasePath` is blank, do not fall back to the default root as an authoritative scan. Either refuse with a clear diagnostic ("audiobook has no library folder; set one or import files first") or downgrade to a non-authoritative, non-reconciling discovery pass whose only permitted outcome is to propose a `BasePath` for a human to confirm. Trace who queues these: `LibraryScanQueueWorkflow.cs:75-77`, `ScanQueueService.cs:101-113` (post-import overload), and `ScanJobProcessor.cs:343-362` where `AllowReconciliation` and scope are set.
- `AudiobookScanService.Paths.cs:184-187`: a blank `existingBasePath` must not accept any planned base unconditionally. Require that the planned base is the immediate parent directory of the attributed files (or the parent of disc subfolders, see `IsDiscDirectory` at `AudiobookScanService.Metadata.cs:201-216`), not an arbitrary ancestor, and run the `ConfiguredRootBasePathRejected` check against every configured root, not only the scan root.
- `ScanFileDiscovery.cs:208-236`: when the boundary was found only through a title-segment ancestor match (not through the audiobook's own `BasePath` or an owned file's directory), require per-file evidence before attributing: either the file's embedded metadata matches (`MetadataMatchesAudiobook`) or the file sits in the boundary directory itself or a disc subfolder of it, not in a deeper sibling book folder. Look at how `strongBoundaries` is built in `:145-154` and add an origin marker so this rule can tell the two cases apart.

Tests: `tests/Features/Infrastructure/Library/Scanning/AudiobookScanServiceTests.cs`, `ScanFileDiscoveryTests.cs`, `ScanFileDiscoveryRegressionTests.cs`, `ScanPathAuthorizationServiceTests.cs`, `ScanJobProcessorTests.cs`, `AudiobookScanServiceMetadataBoundaryTests.cs`. Add: a series folder containing five book folders, an audiobook titled as the series with blank `BasePath`, scan with null path, assert zero files attributed and `BasePath` still blank (or a proposal recorded, depending on your Step 2 choice); the same layout with the audiobook's `BasePath` set to one book folder, assert only that folder's files are attributed.

### Step 3. Delete the dead matcher

`listenarr.application/Audiobooks/Matching/AudiobookMatchingService.cs` and `listenarr.application/Audiobooks/Contracts/IAudiobookMatchingService.cs` have no callers, no DI registration and no tests (grep `FindBestAudiobookMatchAsync`, `CalculateMatchConfidence`, `PopulateDownloadFromSearchResult`, `IAudiobookMatchingService` repo-wide to confirm before deleting). Remove both so nobody wires fuzzy download-to-audiobook attribution back in. If `TitleUtils.NormalizeTitle` or anything else is only referenced from there, leave those helpers; they are harmless.

## Files you will touch

- `listenarr.application/Downloads/Queue/DownloadQueueService.cs`, `DownloadQueueMetadataMatcher.cs`
- `listenarr.infrastructure/Library/Scanning/ScanPathAuthorizationService.cs`, `ScanJobProcessor.cs`, `ScanFileDiscovery.cs`, `ScanFileDiscovery.Metadata.cs`, `AudiobookScanService.Paths.cs`
- `listenarr.application/Audiobooks/Jobs/ScanQueueService.cs`, `listenarr.api/Features/Library/LibraryScanQueueWorkflow.cs`
- Deleted: `AudiobookMatchingService.cs`, `IAudiobookMatchingService.cs`
- Tests listed above

## Gotchas

- `DownloadQueueService` is scoped and runs both from `QueueMonitorService` (own scope at `:91`) and from every Activity API call. Persisting identifiers is a side effect of a read path; keep any new writes minimal and idempotent.
- `Download.GetExternalId()` (`Download.cs:146-168`) reads `ClientDownloadId` then `TorrentHash`. Both are written by the code you are changing; keep them consistent with each other.
- Transmission's request planner always scopes `torrent-get` to exactly one id (`TransmissionRequestPlanner.cs:53-61`), so the resolver cannot pick a stranger by itself; the only way it imports the wrong torrent is a wrong stored id. Same for qBittorrent. That is why Q1 is the whole story for those clients.
- The scan's reconciliation and deletion guards are correct. Do not loosen anything in `AudiobookScanService.Reconciliation.cs`.
- `IsSameOrInside` is separator-safe already. Do not add your own prefix comparisons; reuse it.
- `.claude/rules/backend.md`: scan code is platform-sensitive and the container runs tests on Linux with `--tmpfs /tmp`. Run the scanning test classes with a filter first, then the whole suite.

## Acceptance criteria

1. `DownloadQueueServiceReconciliationTests`: a bound record is not rebound by a title-similar client item; an unbound record still gets bound; a bound record whose item vanished is not rebound to a similar item.
2. Scan tests: blank-`BasePath` audiobook plus null-path scan attributes nothing and does not set `BasePath` to a series or author folder; a set `BasePath` limits attribution to that folder and its disc subfolders.
3. `AudiobookScanService.Paths` test: a blank existing base does not accept a planned base that is an ancestor of the attributed files' folders.
4. `AudiobookMatchingService.cs` and its interface are gone and the solution builds.
5. Backend suite: baseline plus your tests, same 2 known failures.

## Out of scope

Library Import matching (plan 01), unmatched scan rows (plan 02), import guards (plan 03), naming (plan 04), the `/proc` fd file size defect (README backlog, upstream PR #901), multi-book torrents flattening into one folder (suspected, not confirmed; note it in the commit if you see it while in `DownloadImportService.cs:118-142`).
