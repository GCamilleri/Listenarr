# Plan 06: Move books to the correct series in bulk

Branch: `feat/bulk-series-assignment`, based on `feature/dev-setup`. Read `docs/plans/README.md` first. Independent of plans 01 to 05; touches none of the same files except `fe/src/types/index.ts`.

## What the user wants

After a bad import, many books sit in the wrong series, in a misspelt duplicate of the right series, or in no series. Fixing that today means opening each book's edit modal and retyping the series name. The user wants to select many books and put them all in one series in one action, with control over numbering and over whether files get reorganised into the new series folder.

## Where it goes

There is already a bulk edit surface and it is the right home.

- The library view (`fe/src/views/library/AudiobooksView.vue`) and every collection page (`fe/src/views/library/CollectionView.vue`, route `/collection/:type/:name`) share a selection model in the library store (`libraryStore.isSelected`, `toggleSelection`, `clearSelection`) and a toolbar that appears when `selectedCount > 0` with Edit Selected, Organize and Delete Selected (`AudiobooksView.vue:103-125`, `CollectionView.vue:236-252`). Shift-click range selection already exists (`CollectionView.vue:2130-2180`).
- Edit Selected opens `fe/src/components/domain/collection/BulkEditModal.vue`, which offers Monitored, Quality Profile and Root Folder (`:37-101`) and posts to `POST api/v1/library/bulk-update` through `fe/src/utils/bulkEditOrchestration.ts:60-148`. The backend handler is `listenarr.api/Features/Library/LibraryBulkEditWorkflow.Update.cs` `UpdateOneAsync` (`:195-305`), which today understands the `monitored` and `qualityProfileId` keys of `BulkUpdateRequest.Updates` (`LibraryController.Models.cs:39-44`, a `Dictionary<string, object>`).
- Organize opens `fe/src/components/domain/organize/RenamePreviewModal.vue`, which previews and applies the folder pattern for the selected ids through `POST library/rename/preview` and `POST library/rename` (`LibraryRenameWorkflow.cs:28-39`, up to 500 ids).
- The single-book edit modal (`fe/src/components/domain/audiobook/EditAudiobookModal.vue:257-335`, editable rows at `:872-980`) already has a series-memberships editor with name, number, primary toggle and add/remove. Its backend is `LibraryUpdateWorkflow.ApplySeriesMembershipUpdates` (`LibraryUpdateWorkflow.cs:207-240`), which uses `AudiobookSeriesMembershipHelper.Normalize` (`listenarr.domain/Audiobooks/Rules/AudiobookSeriesMembershipHelper.cs:23-92`).

So: a Series section in `BulkEditModal`, a `series` key handled in `LibraryBulkEditWorkflow`, and a one-click entry point on series collection pages for the "merge this whole series into that one" case. No new page.

## Data model facts the implementer needs

- `Audiobook.SeriesMemberships` is a list of `AudiobookSeriesMembership { SeriesName, SeriesNumber, SeriesAsin, IsPrimary, SortOrder }` (`listenarr.domain/Audiobooks/AudiobookSeriesMembership.cs`). `Audiobook.Series` and `Audiobook.SeriesNumber` are legacy mirrors of the primary membership, kept in sync by `AudiobookSeriesMembershipHelper.ApplyPrimarySeriesFields` (`:151-156`). Always write through the helper so both stay consistent.
- `Normalize` trims, drops blank names, dedupes on `name|number|asin`, forces exactly one primary and renumbers `SortOrder` (`:33-89`).
- The frontend groups and filters series by display name, case-insensitively, using every membership, not just the primary (`AudiobooksView.vue:1381-1398` `getBookSeriesNames`, `CollectionView.vue:991-1000` and `:1036-1050`). Two spellings are two series tiles. Merging means making the spellings identical, not linking ASINs.
- `GET api/v1/metadata/series?name=&region=&asin=` looks a series up on Audible (`listenarr.api/Features/Metadata/MetadataController.cs:303-314`, response type `SeriesLookupResponse` in `fe/src/types/index.ts:634`). `GET metadata/series/books?name=` returns the series catalogue with positions (`:352-363`, `SeriesCatalogResponse` at `:623`). Both are cached.
- The folder pattern default is `{Author}/{Series}/{Title}` (`listenarr.domain/Configuration/ApplicationSettings.cs:25`), so changing a book's primary series changes where Organize wants its folder. Changing series must not move files by itself; it should offer Organize afterwards, the way Root Folder already offers a move (`BulkEditModal.vue:153-165`, `MoveAudiobookModal`).
- Frontend type `AudiobookSeriesMembership` is at `fe/src/types/index.ts:700-707`.

## Approach

### Step 1. Backend: a `series` update in bulk-update

In `LibraryBulkEditWorkflow.Update.cs` `UpdateOneAsync`, handle a new `updates["series"]` key whose value is an object:

```json
{
  "mode": "setPrimary" | "addMembership" | "removeMembership" | "renameMembership",
  "seriesName": "The Mistborn Saga",
  "seriesAsin": "B0..." ,
  "matchName": "Mistborn",
  "numbering": "keep" | "clear" | "explicit",
  "seriesNumber": "3"
}
```

Semantics, all implemented against `audiobook.SeriesMemberships` and then passed through `AudiobookSeriesMembershipHelper.ApplyToAudiobook`:

- `setPrimary`: ensure a membership with `seriesName` (and `seriesAsin` if given) exists, mark it primary, demote others. Existing memberships are kept unless `replaceOthers: true` is also sent.
- `addMembership`: add as non-primary if not present.
- `removeMembership`: remove the membership whose name matches `matchName` case-insensitively (or `seriesName` when `matchName` is absent). If it was primary, the helper promotes the next one.
- `renameMembership`: find the membership matching `matchName` and change its name (and ASIN) to `seriesName`, keeping its number and primary flag. This is the merge case: every book on the "Mistborn" tile moves to "The Mistborn Saga" with positions intact.
- `numbering`: `keep` leaves the number on the touched membership as it is; `clear` blanks it; `explicit` sets `seriesNumber`. Per-book explicit numbers come from the frontend sending one bulk-update call per distinct number, or, simpler and preferred, extend `BulkUpdateRequest` with an optional `PerIdOverrides: Dictionary<int, Dictionary<string, object>>` merged over `Updates` for that id. Read `LibraryBulkEditWorkflow.cs` (the main partial) to see how `Updates` is passed into `UpdateOneAsync` and add the merge there.

Record a history line per book through the existing `TryAddBulkUpdateHistoryAsync` (`:420-444`), for example "Primary series set to The Mistborn Saga #1 (was Mistborn)". Return the new memberships in the per-id result so the UI can refresh without refetching the library.

Validation: reject an empty `seriesName` for `setPrimary`, `addMembership` and `renameMembership`; reject unknown `mode`; treat a `matchName` that matches nothing as a per-book error, not a silent success.

Tests: `tests/Features/Api/Features/Library/` has bulk-edit tests (grep `BulkUpdate`). Add cases for each mode, for `renameMembership` preserving number and primary, for `keep` and `explicit` numbering, and for the legacy `Series`/`SeriesNumber` columns matching the primary membership afterwards.

### Step 2. Frontend: a Series section in `BulkEditModal`

Add a fourth form group after Root Folder:

- Mode radios: No change (default), Set as primary series, Add to series, Remove from series, Rename series.
- Series picker: a text input with two suggestion sources shown together. Local: distinct series names across the library (derive from `libraryStore` books through `getBookSeriesNames`, move that function from `AudiobooksView.vue:1381-1398` into `fe/src/utils/seriesUtils.ts` so both can use it), with the count of books already in each. Remote: debounced `GET metadata/series?name=` returning the Audible series name and ASIN. Picking a local suggestion fills the exact existing spelling so the books land on the same tile; picking a remote one fills name and ASIN. Free text is allowed.
- For Remove and Rename, a second picker "which series on these books" listing the series names present on the selected books (union of their memberships, with counts).
- Numbering: Keep existing, Clear, or Set per book. "Set per book" reveals a compact ordered list of the selected books (cover, title, current series and number) with a number input each, pre-filled from the book's existing number for the target series if any, plus a "Renumber 1..N in this order" button and drag or up/down reordering. Ordering defaults to the current sort of the view the selection came from; the modal receives the ordered id list, not just the `Set<number>`, so extend the `selectedIds` prop or add `selectedIdsOrdered`.
- Optional: when the picked series has an Audible ASIN, a "Fill numbers from Audible" button calls `GET metadata/series/books?name=` and matches selected books to catalogue entries by ASIN (`Audiobook.asin` against `SeriesCatalogBook.asin`, type at `fe/src/types/index.ts:604`) to propose positions. Title-based matching is out of scope here; plan 01 owns matching.
- Result list reuses the existing per-id results block (`:106-135`) and should show the new series text per book.
- After a successful save that changed a primary series, offer "Organize these books now" which opens the existing `RenamePreviewModal` with the same ids, so the user sees the folder diff before anything moves. Do not move files from the series save itself.

`hasChanges` (`:237-243`) must include the series mode. `handleSave` (`:343-453`) sends `updates.series = {...}` and, for per-book numbers, the per-id overrides. Update `bulkEditOrchestration.ts` types (`updates` is typed `Record<string, boolean | number | string>` at `:45`; widen it) and `apiService.bulkUpdateAudiobooks` in `fe/src/services/api.ts`.

### Step 3. Entry point on a series collection page

On `CollectionView.vue` when `type === 'series'`, add a header action "Move all to series..." (next to the existing controls, only for `inLibrary` books). It selects every library book on the page and opens `BulkEditModal` with the Series section pre-set to Rename series, `matchName` = the current page's series name, and focus in the target picker. This is the one-click merge for duplicate tiles caused by spelling variants (upstream #953). On success, navigate to the target series page.

On the library view grouped by series (`AudiobooksView.vue`, `groupBy === 'series'`), each tile already links to the collection page, so no extra work there.

### Step 4. Types and tests

- `fe/src/types/index.ts`: add the `BulkSeriesUpdate` shape and widen the bulk-update request type; add the memberships to the per-id result type.
- Frontend tests: extend `fe/src/__tests__/BulkEditModal.results.spec.ts` and `bulkEditOrchestration.spec.ts`; add a spec for the series section (mode switching, local and remote suggestions, per-book numbering payload) and for the collection-page entry point. `seriesUtils.spec.ts` gets the moved `getBookSeriesNames`.

## Files you will touch

Backend:
- `listenarr.api/Features/Library/LibraryBulkEditWorkflow.cs`, `LibraryBulkEditWorkflow.Update.cs`
- `listenarr.api/Features/Library/LibraryController.Models.cs` (`BulkUpdateRequest`)
- tests under `tests/Features/Api/Features/Library/`

Frontend:
- `fe/src/components/domain/collection/BulkEditModal.vue`
- `fe/src/views/library/CollectionView.vue`, `fe/src/views/library/AudiobooksView.vue` (pass ordered ids; move `getBookSeriesNames`)
- `fe/src/utils/seriesUtils.ts`, `fe/src/utils/bulkEditOrchestration.ts`
- `fe/src/services/api.ts`, `fe/src/types/index.ts`
- tests listed above

## Gotchas

- `BulkUpdateRequest.Updates` values arrive as `JsonElement`; see how `monitored` and `qualityProfileId` are unwrapped at `Update.cs:218-266` and do the same for the series object. Deserialise it into a small record rather than poking at properties.
- `UpdateOneAsync` runs inside per-audiobook coordination when a path change is requested (`Update.cs:326-377`) and plainly otherwise. A series change is metadata only; keep it on the plain path and never combine it with `PathChange` in one request from the UI, so the user gets the Organize preview instead of a silent move.
- The bulk update endpoint processes ids sequentially and returns per-id results; 500 books is fine, but the per-book numbering list in the modal should virtualise or paginate above about 100 rows.
- Series matching in the UI is by normalised display name (`normalizeCollectionText` in `CollectionView.vue`). When the user picks a local suggestion, send the exact stored spelling, not a normalised one, or you create a third variant.
- `AudiobookSeriesMembershipHelper.Normalize` dedupes on `name|number|asin`. Renaming a membership onto a name that already exists on the same book with a different number produces two memberships for the same series. Decide: merge to one (keep the explicit or existing number, prefer the one with an ASIN) and test it.
- `EditAudiobookModal` has its own local row shape (`EditableSeriesMembership`, `:872-877`). Do not import it; the bulk modal edits a target series, not each book's full list.
- Formatting and layering gates as in the README. This plan does not touch infrastructure.

## Acceptance criteria

1. Backend tests: each of the four modes behaves as specified; `renameMembership` preserves number and primary; legacy `Series`/`SeriesNumber` mirror the primary afterwards; an unmatched `matchName` yields a per-book error.
2. Frontend test: selecting three books, choosing Set as primary series with a local suggestion, and Renumber 1..N sends one bulk-update with the exact stored series spelling and per-id numbers 1, 2, 3.
3. Frontend test: on a series collection page, "Move all to series..." opens the modal pre-set to Rename with `matchName` equal to the page's series.
4. Manual check: two duplicate series tiles ("Mistborn" and "The Mistborn Saga") merge into one tile with positions intact, and the Organize preview afterwards shows the folder moves without having performed them.
5. Backend suite: baseline plus your tests, same 2 known failures. Frontend type-check, unit tests and lint clean.

## Out of scope

Automatic series detection or matching of books to series positions by title (plan 01 territory), series-level ASIN identity across spellings (upstream #953, a data-model change), moving files as part of the series save.
