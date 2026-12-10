# Plan 03: Import destination handling and merge guards

Branch: `fix/import-destination-guards`, based on `feature/dev-setup`. Read `docs/plans/README.md` first. Coordinate with plan 04 on `ManualImportPathPlanner.cs` and the frontend 409 branch; merge one before the other.

## Why this matters

Plan 01 stops most wrong matches. This plan makes the ones that still get through recoverable instead of permanent. Today a wrong match does three things at once: it registers book B's files onto audiobook A which already owns book A's files (nothing checks), it overwrites A's `BasePath` with whatever the planner produced (the scan path refuses exactly this, the manual path does not), and, if A was already in the library, the frontend first rebases every one of A's registered file paths onto the root folder without moving anything. The library then has one entity with two books' files, a folder pointer that matches neither, and DB paths that do not exist on disk.

Separately, the frontend sends the root folder itself as the destination for move imports, so the audiobook briefly claims the root, and a second move import into the same root is refused as `destination_path_blocked` if the first one's manual import failed.

## Confirmed defects

### M1. Manual import rewrites `BasePath` with no relatedness guard

`listenarr.application/Audiobooks/Files/AudiobookFileService.Registration.cs:413-450` `ApplyAuthoritativeBasePathAsync` overwrites `BasePath` with the planner's value, guarded only by optimistic concurrency. Compare the scan path in `listenarr.infrastructure/Library/Scanning/AudiobookScanService.Paths.cs`: `:223-233` rejects widening, `:235-244` returns the existing base and records `BasePathConflict` when the audiobook already has files and the planned root is unrelated. Manual import bypasses all of it. Caller: `listenarr.api/Features/Downloads/ManualImportController.ProcessItem.cs:225` and `:335-342` via `ManualImportController.Registration.cs:12`.

The only existing test is for action `none`: `tests/Features/Api/Features/Downloads/ManualImportControllerTests.cs:3197` `FileActionNone_DoesNotRewriteMismatchedAudiobookBasePath`.

### M2. Any file can be registered against any audiobook

`ManualImportController.ProcessItem.cs:207-212` calls `CheckAudiobookFileOwnershipAsync`, which resolves to `listenarr.application/Audiobooks/Files/AudiobookFileService.Claims.cs:54-58` `CheckOwnershipAsync(currentAudiobook.Id, null, identity, token)`. That is a per-destination-path identity check. There is no check that the target audiobook has no existing files from a different folder, no duration or file-count sanity check. `OwnedByOtherAudiobook` (`ProcessItem.cs:246`) fires only when the destination pathname is already claimed, which a freshly planned destination never is.

Existing test: `ManualImportControllerTests.cs:1466` `InteractiveManualImport_OwnershipConflict_DoesNotMutateFilesystem` covers the path-conflict case only.

### M3. The frontend rebases an existing audiobook onto the root folder

`fe/src/stores/libraryImport.ts:523-529`:

```ts
if (action.value !== 'none' && rootFolderPath) {
  try {
    await apiService.updateAudiobook(audiobookId, { basePath: rootFolderPath })
  } catch { /* Non-critical */ }
}
```

`listenarr.api/Features/Library/LibraryUpdateWorkflow.cs:65-107` logs "Deprecated PUT /library/{AudiobookId} BasePath update received" at `:76-78` and performs it anyway through `IAudiobookDestinationRewriteService.RewriteDestinationAsync`. `listenarr.application/Audiobooks/Moving/AudiobookDestinationRewriteService.cs:124-140` calls `RewritePathReferencesAsync`; `listenarr.infrastructure/Library/Moving/AudiobookPathReferenceRewriter.cs:46-112` rebases `FilePath`, `ImageUrl` and every `AudiobookFile.Path` from the old base onto the new one. No files move, no existence check, no guard against the destination being a configured root. A book at `/audiobooks/Sanderson/Mistborn 1/x.m4b` ends up registered at `/audiobooks/x.m4b`.

### M4. The root folder is sent as the destination and stored as `BasePath`

`fe/src/components/domain/audiobook/LibraryImportFooter.vue:145-148` computes the destination as the raw root folder path and passes it to `importSelected` at `:185`; the store uses it at `libraryImport.ts:509`. `listenarr.application/Audiobooks/Catalog/LibraryAddService.Destination.cs:63` stores it verbatim (`audiobook.BasePath = normalizedRequestedBaseDirectory;`); the pattern branch at `:66-98` only runs when no destination is supplied. `ManualImportPathPlanner.cs:223-241` special-cases a base equal to a root and applies the folder pattern, and `ProcessItem.cs:225` corrects `BasePath` afterwards, so files do land in `<root>/{Author}/{Series}/{Title}/`. But between the add and the registration the audiobook points at the root, and if the manual import fails the row keeps `BasePath = /audiobooks`. The next move-mode add then hits `FindExistingDestinationOwnerAsync` (`Destination.cs:102-122`), `RepresentsSameDestinationAudiobook` returns false for a different ASIN (`LibraryAddService.DestinationDeduplication.cs:13-16`, `:48-68`), and the add returns 400 `destination_path_blocked`. The frontend only special-cases 409 (`libraryImport.ts:516`), so every remaining row fails.

`tests/Features/Api/Features/Library/LibraryController_AddToLibraryTests.cs:943` `AddToLibrary_WithCustomPath_StoresCustomPathAsBasePath` pins the verbatim store. Upstream PR #915 (`fix/root-destination-add`) targets this; check whether it merged.

### M5. A custom base path that is a shared parent dumps files into it

`ManualImportPathPlanner.cs:196-250` `IsCustomBasePath` treats anything that is not exactly `OutputPath` or a configured root as custom. The custom branch at `:78-84` applies only the file pattern (default `{Title}`), and `ResolveAudiobookBasePath` (`:126-136`) returns the base unchanged. An audiobook whose `BasePath` is `/books/Author` (from an earlier scan, manual edit or prior bad import) gets `/books/Author/{Title}.m4b` and the author folder committed as its folder, after which every scan, move, rename and delete treats the shared folder as that one book's. Reachability from Library Import is reduced by M3's forced rebase (which this plan removes), so fix the planner too.

## Approach

### Step 1. Refuse to merge books (M2)

In `ManualImportController.ProcessItem.cs`, before planning a destination for a mutation action (and before `RegisterExistingFileAsync` for action `none`), load the target audiobook's existing tracked files (`IAudiobookFileRepository`, find the method the scan uses). If the audiobook already has files and none of them resolve to the same folder as the incoming file's planned base (for mutation) or current folder (for `none`), fail the item with a new, specific error code, for example `audiobook_already_has_files_elsewhere`, and do not mutate. Put the decision in a pure, testable method (`ManualImportMergeGuard` or similar in `listenarr.api/Features/Downloads/`) that takes the existing file paths, the planned base, and the semantics comparer.

Add an explicit request flag (`allowMergeIntoExistingAudiobook: bool`, default false) on `ManualImportRequestDto` so a human who really means to add an upgrade or a missing part can override. Wire it through to the frontend type in `fe/src/types/index.ts`; do not expose a UI toggle in this plan, just the contract.

Optional sanity check, behind the same flag: if the matched metadata has a runtime and the incoming files have a summed duration (plan 02 adds `durationSeconds` to the rows; the manual import step already extracts metadata at `ProcessItem.cs:148-155`), warn when they disagree by more than 25 percent. Warning only, not a failure.

### Step 2. Guard `BasePath` rewrites on the manual path (M1)

Before `ApplyAuthoritativeBasePathAsync` is reached from the manual import path, apply the same rules the scan applies in `AudiobookScanService.Paths.cs:184-244`: if the audiobook has existing files and the planned base is unrelated to them, keep the existing base and record a conflict rather than overwriting. The cleanest way is to move that decision (`SelectMonotonicBasePath` or whatever the scan calls it; read `Paths.cs:150-250` to find the name) into `listenarr.application` so both the infrastructure scan and the API controller can call it without breaking layering. Do not call infrastructure from the controller.

Note the ordering: Step 1 makes most of Step 2 unreachable during Library Import, but Step 2 also protects direct API callers and future UI paths.

### Step 3. Delete the 409 rebase, send no destination for move imports (M3, M4)

Frontend:
- Delete `libraryImport.ts:523-529` entirely. On 409 the existing audiobook is used as-is; the manual import step then plans from its current `BasePath`, and Step 1 refuses if that would merge books.
- For actions `move` and `hardlink/copy`, stop sending the root folder as `destinationPath`. Either send nothing and let `LibraryAddService` generate `<default root>/<folder pattern>` (`Destination.cs:66-98`), or, if the selected destination folder is not the default root, send the pattern-resolved path. Check whether `POST api/v1/library/add` has a way to name a root folder by id rather than by path (grep `RootFolderId` in `LibraryController.Models.cs` and `LibraryAddOperationRequest`); if it does, use it. If it does not, add an optional `rootFolderId` to the add request and have `LibraryAddService.Destination.cs` treat it as "generate the pattern path under this root". Update `fe/src/types/index.ts` and `fe/src/services/api.ts` in the same commit.
- Keep `destinationPath = item.folderPath` for action `none`. That is correct and plan 04 makes organise respect it.

Backend:
- In `LibraryAddService.Destination.cs:27-64`, when the requested destination is equivalent to a configured root (use `FileSystemPathIdentity.AreEquivalent` with the destination semantics, mirroring `ManualImportPathPlanner.cs:231-240`), plan `<root>/<folder pattern>` instead of storing the root. Rewrite `LibraryController_AddToLibraryTests.cs:943` to pin the new behaviour and say so in the commit message. Add a test for two different books added with the same root destination both succeeding.
- Same file, `:102-122`: the exclusive-destination check also blocks the second in-place add from a folder that legitimately holds several books (loose `.m4b` files under an author folder). For an in-place add (destination supplied, not a root, files already present), do not require exclusive ownership of the folder; `FileAction.None` registers by file, not by folder, so two audiobooks sharing a `BasePath` is safe there. `LibraryController_AddToLibraryTests.cs:205` asserts the exclusive rule for the general case; keep it for pattern-generated destinations and add the in-place exception explicitly.
- In `LibraryUpdateWorkflow.cs:65-107`, reject a `basePath` equal to a configured root with 400, and require that the registered files exist under the new base before rebasing (or that the audiobook has no files). The endpoint is already logged as deprecated; tightening it is consistent.

### Step 4. Stop treating a shared parent as a book folder (M5)

In `ManualImportPathPlanner`, when the base path is custom (not a root, not `OutputPath`) and another audiobook's `BasePath` or tracked file lives strictly inside it, or the base is a strict ancestor of another audiobook's `BasePath`, refuse with a specific error rather than planning `{Title}.m4b` directly into it. The controller already has the root folder list and an audiobook repository in scope (`ManualImportController.cs:217-223`); pass what the planner needs. Plan 04 changes what "custom" means; coordinate so the predicate is shared.

### Step 5. Make the response and the frontend error handling honest

`fe/src/stores/libraryImport.ts:513-535` treats every non-409 error as fatal for the row with a generic message. Surface the backend error code (`destination_path_blocked`, the new merge-guard code) in the row error so the user can act. The backend `ManualImportResultDto` already has `WarningCode` and `SkipReason` (`listenarr.api/Dtos/ManualImport/ManualImportResultDto.cs:28-34`); populate `WarningCode` for the new refusals.

## Files you will touch

- `listenarr.api/Features/Downloads/ManualImportController.ProcessItem.cs`, `ManualImportController.cs`, `ManualImportPathPlanner.cs`, new merge-guard class
- `listenarr.api/Dtos/ManualImport/ManualImportRequestDto.cs`, `ManualImportResultDto.cs`
- `listenarr.application/Audiobooks/Files/AudiobookFileService.Registration.cs`
- `listenarr.application/Audiobooks/...` (relocated base-path monotonicity rule from `AudiobookScanService.Paths.cs`)
- `listenarr.infrastructure/Library/Scanning/AudiobookScanService.Paths.cs` (call the relocated rule)
- `listenarr.application/Audiobooks/Catalog/LibraryAddService.Destination.cs`
- `listenarr.api/Features/Library/LibraryUpdateWorkflow.cs`, `LibraryController.Models.cs`
- `fe/src/stores/libraryImport.ts`, `fe/src/components/domain/audiobook/LibraryImportFooter.vue`, `fe/src/services/api.ts`, `fe/src/types/index.ts`
- Tests: `ManualImportControllerTests.cs`, `LibraryController_AddToLibraryTests.cs`, `LibraryUpdateWorkflowTests.cs`, `LibraryController_BasePathTests.cs`, `AudiobookScanServiceTests` (for the relocated rule), `fe/src/__tests__/libraryImport.store.spec.ts`

## Gotchas

- Action `none` is sound today: `ProcessItem.cs:66-107` refuses unless the source directory identifies the same path as `BasePath` and registers in place. Do not change that branch beyond adding the merge guard.
- `RegisterExistingFileAsync` lives in infrastructure (`AudiobookScanService.ExistingRegistration.cs`) and is reached through an application interface. Keep the layering hook happy.
- Partial success is already recoverable on retry (`FileRegistrationRecoveryService.Receipts.cs:8-69`, `ManualImportController.Recovery.cs:8-97`), so do not add rollback.
- Companion files are handled by `ManualImportCompanionImporter` after the audio loop and their failures are silent (README backlog). Not in scope, but do not make the merge guard block companions that belong to the same book.
- `LibraryAddService.AddToLibraryAsync` re-runs destination resolution inside the mutation lock at commit (`LibraryAddService.cs:248-256`). Your change in `Destination.cs` runs twice; keep it idempotent.
- The frontend test `libraryImport.store.spec.ts:289` covers only the `none` destination case. Add move cases.

## Acceptance criteria

1. Controller test: importing files for audiobook A, which already owns files in a different folder, is refused with the new code and mutates nothing on disk or in the DB. With `allowMergeIntoExistingAudiobook: true` it proceeds.
2. Controller test: a mutation import whose planned base is unrelated to the audiobook's existing files does not rewrite `BasePath`.
3. `LibraryController_AddToLibraryTests`: adding with `destinationPath` equal to a configured root stores `<root>/<pattern>` as `BasePath`; two different books with the same root destination both succeed.
4. `LibraryUpdateWorkflowTests`: `PUT library/{id} {basePath: <root>}` returns 400; a rebase to a folder that does not contain the registered files is refused.
5. Frontend test: the store no longer calls `updateAudiobook` on 409, and move imports do not send the raw root as `destinationPath`.
6. `ManualImportPathPlanner` test: a custom base that is a strict ancestor of another audiobook's `BasePath` is refused.
7. Backend suite: baseline plus your tests, same 2 known failures. Frontend checks clean.

## Out of scope

Naming variable divergence and the rename predicate (plan 04), match quality (plan 01), companion reporting and `registration_recovery_pending` (README backlog).
