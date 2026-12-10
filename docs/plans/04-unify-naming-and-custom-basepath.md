# Plan 04: One naming-variable builder and one custom-BasePath predicate

Branch: `fix/unify-naming-planners`, based on `feature/dev-setup`. Read `docs/plans/README.md` first. Coordinate with plan 03 on `ManualImportPathPlanner.cs`; merge one before the other.

## Why this matters

There are five places that turn an audiobook into naming-pattern variables and two places that decide whether a `BasePath` is "user-pinned" or "pattern-managed". They disagree, and every disagreement turns into a file move: import plans one path, the next rename or organise run plans a different one and moves the folder. The most damaging case is that an in-place Library Import (the user explicitly said "leave my files where they are") pins the book to its existing folder, and the first organise run relocates it, because rename treats any path inside a root as pattern-managed while manual import treats only a path equal to a root that way.

## Confirmed defects

### N1. Rename and manual import disagree about what "custom BasePath" means

`listenarr.application/Audiobooks/Renaming/RenameService.Helpers.cs:257-266` (`ResolveNamingBasePath`):

```csharp
var matchingRootPath = rootFolders
    .Select(root => TryResolveStoredAbsolutePathForHost(root.Path))
    .Where(path => path != null
        && IsSamePathOrWithin(normalizedCurrent, path, semantics))
    .OrderByDescending(path => path!.Length)
    .FirstOrDefault();
if (matchingRootPath != null)
{
    return (matchingRootPath, false);
}
```

Anything inside a root is non-custom and is re-planned from the root with the folder pattern.

`listenarr.api/Features/Downloads/ManualImportPathPlanner.cs:196-250` (`IsCustomBasePath`) treats a base as non-custom only when it is exactly `OutputPath` or exactly a configured root (`:223-241`).

Scenario: import `/audiobooks/Brandon Sanderson/Mistborn 1 - The Final Empire` in place. `BasePath` is that folder. Organise plans `/audiobooks/Brandon Sanderson/Mistborn/The Final Empire` and moves the directory. `tests/Features/Application/Audiobooks/Renaming/RenameServiceTests.cs` has no test for a base path strictly inside a root that the user pinned.

The domain model has no way to record "the user chose this folder" versus "the pattern produced this folder". That is the actual gap.

### N2. `{SeriesNumber}` is missing from the manual import variables

`ManualImportPathPlanner.cs:252-307` `BuildNamingVariables` never sets `SeriesNumber` (or `Quality`). Every other builder does: `RenameService.Helpers.cs:204`, `listenarr.api/Features/Library/LibraryPathPlanner.cs:91`, `listenarr.application/Common/FileNamingService.Helpers.cs:89` and `:117`. An unknown token becomes the empty sentinel and is stripped with its separators (`FileNamingService.cs:251-267`). Pattern `{Author}/{Series}/{SeriesNumber} - {Title}` yields `.../Mistborn/The Final Empire` on import and `.../Mistborn/1 - The Final Empire` on rename. Upstream #816.

### N3. Only rename's variable table is case-insensitive

`RenameService.Helpers.cs:193` creates its dictionary with `StringComparer.OrdinalIgnoreCase`. These four use the default ordinal comparer: `FileNamingService.Helpers.cs:75`, `:106`, `LibraryPathPlanner.cs:80`, `ManualImportPathPlanner.cs:261`. The token regex at `FileNamingService.cs:206` is `IgnoreCase`, so `{author}` matches the pattern, misses the lookup, and is stripped (`:251-254`). A lowercase pattern imports flat into the root and rename then moves everything. Upstream #976, upstream PR #984.

### N4. Subtitle is appended to Title in two of five builders

`RenameService.Helpers.cs:185-190`:

```csharp
var combinedTitle = !usesSubtitleToken
    && !string.IsNullOrWhiteSpace(audiobook.Subtitle)
    && !string.IsNullOrWhiteSpace(audiobook.Title)
    && !audiobook.Title.Contains(audiobook.Subtitle, StringComparison.OrdinalIgnoreCase)
    ? $"{audiobook.Title}: {audiobook.Subtitle}"
    : audiobook.Title;
```

Byte-identical at `ManualImportPathPlanner.cs:280-285`. Neither `LibraryPathPlanner.cs:84` nor `FileNamingService.Helpers.cs:82`/`:110` does it. The colon becomes " - " in `SanitizePathComponent` (`FileNamingService.Helpers.cs:33-35`). Preview shows `The Final Empire`, import writes `The Final Empire - Mistborn Book 1`. Upstream #945.

### N5. Download import joins all authors into `{Author}`

`listenarr.application/Downloads/Import/DownloadImportService.Naming.cs:12-13`:

```csharp
var author = audiobook.Authors is { Count: > 0 }
    ? string.Join(", ", audiobook.Authors)
    : FirstNonEmpty(ChooseAuthorFromMetadata(extractedMetadata), "Unknown Author");
```

Every other planner takes `Authors[0]` (`LibraryPathPlanner.cs:82`, `RenameService.Helpers.cs:195`, `ManualImportPathPlanner.cs:263`, `FileNamingService.Helpers.cs:99-104`). A co-authored download lands in `Sanderson, Jordan/` and rename moves it to `Sanderson/`. Upstream #939.

Note that when no audiobook authors exist, `ChooseAuthorFromMetadata` (`DownloadImportService.Naming.cs:133-153`) reads `Artist`/`AlbumArtist` from the file tags and only rejects a candidate equal to the narrator string exactly, so `"Michael Kramer, Kate Reading"` passes as the author. That only affects filenames on the download path (directory is always `BasePath`), but the shared builder should handle it once.

### N6. Preview and add use different planners

`listenarr.api/Features/Library/LibraryPreviewPathWorkflow.cs:41-51` uses `LibraryPathPlanner` with its own `{Series}` injection rules (`LibraryPathPlanner.cs:62-78` rewrites `{Author}/{Title}` into `{Author}/{Series}/{Title}` when a series exists and strips series tokens when it does not). `LibraryAddService.Destination.cs:70-72` uses `_fileNamingService.ApplyNamingPattern(settings.FolderNamingPattern, metadata)`. Neither knows about the other's rules.

## Approach

### Step 1. One variable builder

Create `listenarr.application/Common/Naming/NamingVariableBuilder.cs` (or extend `FileNamingService.Helpers.cs` and delete the copies) with one method that takes what all five builders take today (an `Audiobook` or `AudibleBookMetadata`, optional `AudioMetadata` from the file, optional sequence/disc/chapter hints, quality) and returns a `Dictionary<string, object>` with `StringComparer.OrdinalIgnoreCase`. Include every token any builder emits today: enumerate them by reading all five (`Author`, `Authors`, `Title`, `Subtitle`, `Series`, `SeriesNumber`, `Year`, `Narrator`, `Quality`, `Asin`, `Format`, `Track`/`Part`/`Disc`, whatever else). Decide these rules once and document them in the class doc comment:

- `{Author}` is `Authors[0]`. Add `{Authors}` for the joined form.
- `{Title}` is the title. `{Subtitle}` is the subtitle. No implicit append. If the project wants the old rename behaviour, add an explicit `{TitleWithSubtitle}` token; do not append silently.
- `{SeriesNumber}` present everywhere, empty when unknown.
- Narrator names never become `{Author}`.

Replace the bodies of `RenameService.Helpers.cs` (`:185-210`), `ManualImportPathPlanner.cs` (`:252-307`), `LibraryPathPlanner.cs` (`:80-95`), `FileNamingService.Helpers.cs` (`:75-120`) and `DownloadImportService.Naming.cs` (`:12-13` and the metadata fallback) with calls to the shared builder. `LibraryPathPlanner` and `ManualImportPathPlanner` are in `listenarr.api`, which may reference `listenarr.application`, so this is layering-safe.

Existing tests that pin the current per-planner behaviour: `tests/Features/Api/Services/FileNamingService_PatternSelectionTests.cs`, `DownloadNaming_PatternCollapseTests.cs`, `DownloadNaming_AudiobookMetadataTests.cs`, `RenameServiceTests.cs`, `ManualImportControllerTests.cs`. Where a test asserts the subtitle append or the joined authors, rewrite it to the unified rule and say so in the commit.

### Step 2. One custom-BasePath predicate, backed by a persisted flag

The two predicates cannot be reconciled by picking one, because the information they need does not exist: nothing records whether a `BasePath` was chosen by the user or produced by the pattern. Add it.

- Add `bool BasePathIsUserPinned` (or an enum `BasePathOrigin { PatternManaged, UserPinned }`) to `listenarr.domain/Audiobooks/Audiobook.cs`, with an EF migration in `listenarr.infrastructure/Persistence/Migrations/`. Default `false` for existing rows. Follow `.claude/rules/backend.md` on migrations: one final migration on the branch, regenerate rather than stack.
- Set it to `true` in `LibraryAddService.Destination.cs` when a `DestinationPath` was supplied and is not equivalent to a configured root (plan 03 makes the root case generate a pattern path; that case is `false`). Set it to `false` in the pattern branch.
- Set it to `true` when a user moves a book to an explicit path through the move endpoint (`listenarr.api/Features/Library/LibraryMoveWorkflow*.cs`, find where `BasePath` is assigned) and `false` when the move was a pattern re-plan.
- Create one predicate in `listenarr.application` (`LibraryBasePathPolicy.IsPatternManaged(audiobook, rootFolders, settings, semantics)`) that returns: pattern-managed when the flag is false and the path is inside a root or `OutputPath`; user-pinned when the flag is true or the path is outside every root. Use it from `RenameService.ResolveNamingBasePath` and `ManualImportPathPlanner.IsCustomBasePath`, and anywhere else that makes the same decision (grep `IsCustomBasePath`, `isCustomBasePath`, `ResolveNamingBasePath`).
- Rename and organise must skip user-pinned books unless the request explicitly asks to re-plan them (add an `includePinned: bool` to the rename request, default false, and surface it in the frontend later; the contract is enough for this plan).

For existing libraries, a one-off reconciliation is needed: books whose `BasePath` does not equal what the current pattern would produce were probably placed deliberately or by an older pattern. Do not guess in the migration. Instead, add a diagnostic endpoint or a log line at startup that counts them, and leave the flag `false`. Document the manual step in the plan's commit message. This is the one place where the user has to decide.

### Step 3. Preview uses the real planner

Make `LibraryPreviewPathWorkflow` call the same code `LibraryAddService.Destination.cs` will call for the same inputs (root, destination, metadata), and delete the private `{Series}` injection rules in `LibraryPathPlanner.cs:62-78` or move them into the shared builder so everyone gets them. `tests/Features/Api/Features/Library/LibraryPreviewPathWorkflowTests.cs` has two tests; add one that asserts preview equals the path the add stores.

## Files you will touch

- New `listenarr.application/Common/Naming/NamingVariableBuilder.cs` and `LibraryBasePathPolicy.cs`
- `listenarr.application/Common/FileNamingService.Helpers.cs`, `FileNamingService.cs`
- `listenarr.application/Audiobooks/Renaming/RenameService.Helpers.cs`, `RenameService.cs` (request flag)
- `listenarr.api/Features/Downloads/ManualImportPathPlanner.cs`
- `listenarr.api/Features/Library/LibraryPathPlanner.cs`, `LibraryPreviewPathWorkflow.cs`, `LibraryMoveWorkflow*.cs`
- `listenarr.application/Downloads/Import/DownloadImportService.Naming.cs`
- `listenarr.application/Audiobooks/Catalog/LibraryAddService.Destination.cs`
- `listenarr.domain/Audiobooks/Audiobook.cs`, `listenarr.infrastructure/Persistence/ListenArrDbContext.cs`, new migration
- `fe/src/types/index.ts` (audiobook type gains the flag; rename request gains `includePinned`)
- Tests listed above plus `tests/Features/Application/Audiobooks/Catalog/` for the add service

## Gotchas

- `FileNamingService.cs:294-300` collapses adjacent equal path components case-insensitively, so `{Author}/{Series}/{Title}` with `Series == Title` yields `Author/Title`. That is intentional; keep it, and make sure the shared builder does not defeat it.
- `RenameService.ResolveNamingBasePath` falls back to `settings.OutputPath` when there are no root folders (`:268-276`). Preserve that.
- `ManualImportPathPlanner.IsCustomBasePath` fails closed on unparseable paths (`:245-249`, returns custom). Preserve fail-closed.
- The default folder pattern is `{Author}/{Series}/{Title}` (`listenarr.domain/Configuration/ApplicationSettings.cs:25`) and the doc comment at `:18-24` omits `{SeriesNumber}`. Fix the comment.
- The migration must be regenerated from the final model, not stacked. Migrations apply at startup; the dev DB at `.env/development/config/database/listenarr.db` will migrate on next `npm run dev`.
- `dotnet format` rejects alignment padding in dictionary initialisers.

## Acceptance criteria

1. A single test class for the shared builder proves: `{Author}` is `Authors[0]`, `{Authors}` is the joined list, `{Title}` never includes the subtitle unless the pattern asks, `{SeriesNumber}` resolves, lowercase tokens resolve, narrators never become `{Author}`.
2. Tests prove rename, manual import, library add, library preview and download import produce identical paths for the same audiobook and pattern.
3. `RenameServiceTests`: an audiobook with `BasePathIsUserPinned = true` inside a root is not re-planned unless `includePinned` is set.
4. `LibraryController_AddToLibraryTests`: an add with an explicit non-root destination sets the flag; a pattern-generated add does not.
5. `LibraryPreviewPathWorkflowTests`: preview equals the stored `BasePath` for the same inputs.
6. Migration applies cleanly on the dev database and the model snapshot is regenerated.
7. Backend suite: baseline plus your tests, same 2 known failures. Frontend type-check clean.

## Out of scope

Merge guards and the 409 rebase (plan 03), what the scan does with BasePath (plan 05 covers the blank-BasePath widening), a UI toggle for pinned books (contract only).
