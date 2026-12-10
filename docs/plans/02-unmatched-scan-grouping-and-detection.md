# Plan 02: Unmatched scan grouping and metadata detection

Branch: `fix/unmatched-scan-grouping`, based on `feature/dev-setup`. Read `docs/plans/README.md` first.

## Why this matters

The unmatched scan decides what a "book" is before any matching happens. Today, for the most common layout (`Author/Book Title/01 - Chapter One.mp3`), a book with 30 chapter files becomes 30 rows, each searched and imported separately. Books split across `CD1/` and `CD2/` become two books. Books in a flat folder tagged "Wheel of Time 1" and "Wheel of Time 11" merge into one row. On SMB and NFS mounts the scan reads no tags at all and every folder falls back to filename stems. When ffprobe fails, nothing is logged and the scan reports Completed. When the folder is not named `YYYY - Title`, path parsing yields nothing, so the row reaches the frontend with no title and no author and plan 01's search runs on a filename.

All the code is in three files, which is why this is one plan.

## Confirmed defects

All in `listenarr.infrastructure/Library/Scanning/` unless stated.

### G1. Filename stems split one book into one row per file

`UnmatchedScanProcessor.Grouping.cs:413-435` `ExtractTitleStem`:

```csharp
name = Regex.Replace(name, @"^(track\s*)?\d+[\s\-_\.]+", "", RegexOptions.IgnoreCase);
name = Regex.Replace(name, @"[\s\-_]*(part|cd|disc|chapter|pt)\s*\d+$", "", RegexOptions.IgnoreCase);
```

A trailing bare number is deliberately kept and the trailing strip needs a keyword, so `The Hobbit - 01.mp3` through `- 30.mp3` are 30 stems. Chapter-titled files (`01 - An Unexpected Party.mp3`) keep the distinct chapter title after the leading strip. `BuildStemGroups` (`:116-141`) then returns one group per stem whenever more than one primary stem exists. The only case that works is a residue that collapses to empty or numeric (`Chapter 01.mp3` becomes empty and falls back to the folder name at `:431-432`).

`tests/Features/Api/Services/UnmatchedScanBackgroundServiceTests.cs:47` currently asserts splitting for a flat author folder, so the fix must distinguish "folder that is a book" from "folder that is an author".

### G2. Disc subfolders are separate books

`UnmatchedScanBackgroundService.cs:307-311` groups strictly by immediate parent directory and nothing merges across folders afterwards. `listenarr.domain/Audiobooks/Rules/MultiFileImportPlanner.cs:25-27` already understands disc numbering, and `AudiobookScanService.Metadata.cs:201-216` has an `IsDiscDirectory` helper. The grouping key is the gap.

### G3. Substring title overlap merges series entries

`listenarr.domain/Common/FileUtils.AudioMatching.cs:32-34` `ValuesOverlap` returns true on bidirectional `Contains`. `UnmatchedScanProcessor.Grouping.cs:158-166` `TitlesAndAuthorsMatch` uses it as the title test and the join at `:63` is transitive (`group.Any(existing => ...)`). "wheel of time 1" is a substring of "wheel of time 11". `ValuesOverlap` is shared with the audio-matching code, so change the call site in `Grouping.cs`, not the helper.

### G4. Blank author is "compatible" with everything

`Grouping.cs:168-176` `AuthorsCompatible` returns true when either side is blank. The leftover-attachment loop at `:83-97` uses it to attach an untagged file whose stem equals the folder name to whichever single group exists. The mirror case (untagged file with a distinctive stem) falls to leftovers and is re-grouped by stem, so a half-tagged folder splits along the tagged/untagged line.

### G5. ffprobe failures are silent

`listenarr.infrastructure/Metadata/Parsing/PathMetadataParser.cs:179-198` runs ffprobe with `-v quiet`, never reads `ExitCode`, and swallows every exception with the comment `/* silently skip - ffprobe unavailable or file unreadable */`. A failed probe and a file with no tags are indistinguishable. `listenarr.infrastructure/Ffmpeg/Installation/FfmpegService.cs:90-100` `GetFfprobePathAsync` only checks the bundled directory and never falls back to `PATH`. This is upstream #822 on this path.

### G6. Tag reading is skipped for the whole scan without durable generation proof

`UnmatchedScanBackgroundService.cs:313-319`:

```csharp
var ffprobePath = hasDurableGenerationProof
    && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        ? await _ffmpegService.GetFfprobePathAsync()
        : null;
```

`hasDurableGenerationProof` is false when the root authorises as `PinnedPathOnly` (`ScanPathAuthorizationService.cs:315-320`), which happens when `statx` returns ENOSYS or EOPNOTSUPP (`listenarr.infrastructure/FileSystem/DirectoryObjectIdentityResolver.cs:173-176`), typical of SMB/CIFS and NFS. The scan still runs and completes, just blind. `ApplyPinnedFolderMetadataAsync` is skipped for the same reason (`:359-367`), so no cover, description or narrator either. Reading tags is read-only and goes through a pinned lease already; it does not need mutation authority.

### G7. Path parsing requires `YYYY - Title` folders

`PathMetadataParser.cs:51-53` `BookFolderPattern` is `^(\d{4})\s+-\s+(.+?)(?:\s+\[(.+?)\s+([\d.]+)\])?$`, and `:94-108` returns an empty result if no folder level matches. `Author/Book Title/file.m4b` yields nothing: no title, no author, and `BookFolderPath` is null so the sidecar and cover pass is skipped too (`UnmatchedScanBackgroundService.cs:361-366`, early return at `Grouping.cs:224-227`). The frontend then falls back to the folder name only as a search term (`fe/src/utils/libraryImportSearch.ts:26-47`) and has no author.

### G8. `album` tag lookup is case-sensitive; `artist` is never consulted

`PathMetadataParser.cs:209-215` reads `GetTag(tags, "album")` with no uppercase variant while every neighbouring field lists both cases, and `GetTag` (`:224-233`) is ordinal. Author is `album_artist` only; `artist` is never read, unlike `listenarr.infrastructure/Ffmpeg/Metadata/FfprobeTagMetadataMapper.cs:20` and `FileUtils.AudioMatching.cs:62` which both fall back to it. ffprobe is not installed on the dev Mac, so the per-container case behaviour was not verified; the asymmetry is certain.

### G9. Representative file chosen by sort order

`UnmatchedScanBackgroundService.cs:350-354` takes `orderedFiles.First()` from a natural sort as the representative, and that one file supplies the row's path metadata (`:355-358`), embedded tags (`:369-399`), `Format` (`:432`) and `FullPath`, which the frontend uses as the row id (`fe/src/stores/libraryImport.ts:77`). A `(Foreword by X).mp3` sorts first and its tags become the book's.

### G10. `unmatched-results/{jobId}` is unfiltered and `{id}/unmatched` filters on the representative only

`listenarr.api/Features/Library/RootFoldersController.cs:420-426` returns `job.Results` with no tracked-path filter. `:456-466` filters by `result.FullPath` only, never `SourceFiles`. A row where some non-representative files were already imported shows as fully unmatched and re-imports them; a row whose representative alone was imported disappears with its remaining files.

## Approach

Work in this order, running `scripts/test-backend-docker.sh --filter FullyQualifiedName~UnmatchedScan` after each step. There are two test classes with this name: `tests/Features/Api/Services/UnmatchedScanBackgroundServiceTests.cs` and `tests/Features/Infrastructure/Library/Scanning/UnmatchedScanBackgroundServiceTests.cs`. Read both before changing behaviour they pin.

### Step 1. Make tag reading unconditional and observable (G5, G6, G8)

- `UnmatchedScanBackgroundService.cs:313-319`: drop the `hasDurableGenerationProof` condition for resolving ffprobe. Keep it for `ApplyPinnedFolderMetadataAsync` only if that method genuinely needs directory identity proof; read it and decide. It opens the folder with `createMissing: false` and only reads, so it should also be safe without durable proof as long as the pinned-open succeeds. If you relax it, keep the `MatchesDirectoryObjectIdentity` check conditional on proof being available.
- `PathMetadataParser.ReadEmbeddedTagsAsync`: capture stderr, read `ExitCode`, log at DEBUG per file with the exit code and first line of stderr, and return a result that distinguishes "probed, no tags" from "probe failed". Add an `internal` counter or a returned flag that `ScanAsync` aggregates into a per-job diagnostic (e.g. `probeFailures`, `filesProbed`) carried on `UnmatchedScanJob` and returned by both endpoints. Add `error`-adjacent text like "Tag reading failed for N of M files" so the UI can show it.
- `FfmpegService.GetFfprobePathAsync`: fall back to `ffprobe` on `PATH` when the bundled binary is missing (check how `FfmpegService` locates `ffmpeg` for the equivalent pattern; be consistent).
- `PathMetadataParser.ParseEmbeddedTagsFromFfprobeJson`: make `GetTag` case-insensitive (mirror `FfprobeTagMetadataMapper.cs:68-74`) and add `artist`/`ARTIST` as the author fallback after `album_artist`. Also read `format.duration` into a new `DurationSeconds` on `PathParsedMetadata` so plan 01 can use it for runtime agreement. Sum it across the group's files when populating the row.

### Step 2. Fix path parsing fallback (G7)

In `PathMetadataParser.ParseCore`, when no folder level matches `BookFolderPattern`, fall back to: title = the file's immediate parent folder name, author = the folder above that (if it exists and is not the root), and set `BookFolderPath` to the immediate parent so the sidecar and cover pass runs. Keep the strict pattern as the preferred branch. Mark the result so callers can tell strict from fallback if you find a need (a `bool ParsedFromPattern` is enough). Update `tests/Features/Infrastructure/Metadata/Parsing/PathMetadataParserTests.cs`.

### Step 3. Fix grouping (G1, G2, G3, G4, G9)

In `UnmatchedScanProcessor.Grouping.cs`:

- Title key equality: replace `FileUtils.ValuesOverlap(left.TitleKey, right.TitleKey)` in `TitlesAndAuthorsMatch` with exact normalised equality. If you want to keep tolerance for "Title" vs "Title (Unabridged)", implement a bounded rule (one side equals the other with a parenthesised suffix removed) rather than raw containment.
- Blank author: in `AuthorsCompatible`, when exactly one side is blank return a distinct "unknown" outcome rather than true, and in the leftover loop require a positive signal (stem equals folder key AND the file is untagged, or the file is ancillary) before attaching.
- Stem grouping: when a directory contains no audio-bearing subdirectory and all files share a common prefix after stripping leading track numbers, or form a contiguous numeric run, treat the whole directory as one book. Author folders (files directly under `Author/` with distinct titles) must still split. Write the test cases first: `Book/The Hobbit - 01.mp3 .. 30.mp3` is one group; `Book/01 - An Unexpected Party.mp3, 02 - Roast Mutton.mp3` is one group; `Author/Elantris.m4b, Author/Warbreaker.m4b` is two groups; the existing case at `UnmatchedScanBackgroundServiceTests.cs:47` keeps its intent.
- Disc folders: in `UnmatchedScanBackgroundService.ScanAsync`, before grouping by parent, collapse a directory whose name matches the disc pattern (reuse or move `IsDiscDirectory` from `AudiobookScanService.Metadata.cs:201-216` to a shared domain helper) into its parent, so `Book/CD1/*` and `Book/CD2/*` group under `Book`. `bookFolder` for the row becomes the parent. Confirm `MultiFileImportPlanner.BuildPlans` orders `CD1/01.mp3` before `CD2/01.mp3` (its relative-path natural sort with disc hints at `MultiFileImportPlanner.cs:25-27` should).
- Representative: pick the largest file by `enumeration.FileLengths`, or the first file whose tag read returned a title, rather than `orderedFiles.First()`. Derive `Format` from the most common extension in the group. Keep `FullPath` stable across scans of an unchanged folder (largest file is stable; "first tagged" is stable if tags do not change).

### Step 4. Filter both endpoints on `SourceFiles` (G10)

Extract the tracked-path filter from `RootFoldersController.cs:456-466` into one method used by both `unmatched-results/{jobId}` and `{id}/unmatched`. Evaluate it over `SourceFiles`: drop tracked files from the row, recompute `FileCount` and `Size`, and drop the row only when no files remain. Keep the `FileExists` check. Add controller tests in `tests/Features/Api/Features/Library/RootFoldersControllerTests.cs` (grep it for `Unmatched` first to see what already exists).

## Files you will touch

- `listenarr.infrastructure/Library/Scanning/UnmatchedScanBackgroundService.cs`
- `listenarr.infrastructure/Library/Scanning/UnmatchedScanProcessor.Grouping.cs`
- `listenarr.infrastructure/Metadata/Parsing/PathMetadataParser.cs`
- `listenarr.infrastructure/Ffmpeg/Installation/FfmpegService.cs`
- `listenarr.application/Audiobooks/Jobs/UnmatchedScanQueueService.cs` (`UnmatchedFileResult`, `UnmatchedScanJob` diagnostics)
- `listenarr.api/Features/Library/RootFoldersController.cs`
- `fe/src/types/index.ts` (`UnmatchedFileItem` at `:1193`, `UnmatchedFilesResponse` at `:1217`; add `durationSeconds` and the diagnostics fields; note `duration?: string` already exists on the type but the backend never populates it)
- `fe/src/stores/libraryImport.ts` (carry `durationSeconds` onto `LibraryImportItem`; surface probe diagnostics)
- Tests: both `UnmatchedScanBackgroundServiceTests.cs` files, `PathMetadataParserTests.cs`, `RootFoldersControllerTests.cs`

## Gotchas

- `ReadEmbeddedTagsForFilesAsync` (`Grouping.cs:178-214`) throws `InvalidOperationException` if a file's physical identity is missing or changes mid-read, and that exception propagates out of `Parallel.ForEachAsync` and fails the whole job. Leave that safety, but do not add new whole-job throws for per-file problems; record them on the row or the job diagnostics instead.
- Whole-scan abort on one unreadable directory (`UnmatchedScanBackgroundService.cs:286-292`) is a known defect listed in the README backlog. If your grouping changes make it easy to convert `EnumerationFailure` into a per-row diagnostic, do it; otherwise leave it and say so.
- `hasDurableGenerationProof` gates real safety for mutation paths elsewhere. You are only relaxing it for reads inside the unmatched scan.
- The ASIN regex at `PathMetadataParser.cs:285-288` accepts any 10-character token starting with a digit, so an ISBN-10 in an `asin`-named tag becomes a false ASIN. Out of scope here, but plan 01's ASIN verification handles the consequence.
- ffprobe is not installed on the dev Mac and the backend tests run in a Linux container without it. Tests for the parser must feed JSON directly (`ParseEmbeddedTagsFromFfprobeJson` is `internal` for that reason). Process-failure behaviour needs a fake process runner or a test that points `ffprobePath` at a script that exits non-zero.
- Results are in-memory with a one-hour TTL (`UnmatchedScanQueueService.cs:75`). Not in scope.

## Acceptance criteria

1. Unit tests for `BuildGroupedFilesForFolder` covering: 30 numbered chapter files in one folder yield one group; chapter-titled files with leading numbers yield one group; two distinct `.m4b` titles under an author folder yield two groups; `Book/CD1` and `Book/CD2` yield one group with `bookFolder` = `Book`; tags `album = "Wheel of Time 1"` and `album = "Wheel of Time 11"` yield two groups; an untagged file does not attach to a tagged group without a positive stem signal.
2. `PathMetadataParserTests`: `Author/Title/file.m4b` yields title `Title`, author `Author`, `BookFolderPath` = the title folder. Uppercase `ALBUM` and `ARTIST` tags are read. `format.duration` is read into `DurationSeconds`.
3. A test proves `ScanAsync` resolves ffprobe when the root authorises as `PinnedPathOnly`.
4. A test proves a non-zero ffprobe exit is counted in the job diagnostics and the job still completes.
5. Controller tests prove both unmatched endpoints drop tracked files from `SourceFiles` and recompute `FileCount`.
6. Representative selection is deterministic and not the sort-first file when a larger or tagged file exists.
7. `fe/src/types/index.ts` matches the changed DTOs; `vue-tsc` and `vitest` clean.
8. Backend suite: baseline plus your tests, same 2 known failures.

## Out of scope

Match selection (plan 01), what import does with the rows (plans 03 and 04), whole-scan abort on enumeration issues (backlog, do it if cheap).
