# Plan 01: Library Import matching: find the obvious match, gate the doubtful one, make fixing fast

Branch: `fix/library-import-matching`, based on `feature/dev-setup`. Read `docs/plans/README.md` first.

## Why this is first

Two symptoms, one pipeline. Obvious books do not match: a row with author "Brandon Sanderson" and title "Mistborn, The Final Empire" comes back with nothing, or with something unrelated. And everything that does come back is auto-ticked without any confidence check, so wrong books get imported. The manual fix-up modal runs the same search, so it fails the same way and is slow for the same reason.

The evidence below was checked against the live Audible API on 15/09/2026, not inferred from code.

## Worked example: why "Brandon Sanderson / Mistborn, The Final Empire" matches nothing

Audible's canonical record is ASIN `B004SOK2SE`, title `Mistborn`, subtitle `Mistborn, Book 1`, series `The Mistborn Saga` position 1, runtime 1499 minutes. The words "Final Empire" appear nowhere in it. Audible's own search index knows the alias:

| Query issued to `/1.0/catalog/products` | Result |
|---|---|
| `keywords=Mistborn, The Final Empire` | 4 results, `B004SOK2SE` second, `B07F88TSBT` (Mistborn: Secret History, 329 min) first |
| `keywords=Brandon Sanderson Mistborn The Final Empire` | 2 results, both Sanderson, same two ASINs |
| `author=Brandon Sanderson&title=Mistborn, The Final Empire` (separate fields) | 0 results |
| `author=Brandon Sanderson` paged at 50, `BestSellers` | 202 results over 5 pages, `B004SOK2SE` on page 2 |

The code path for a row that has both author and title (`SearchQueryParser.DetermineSearchType` returns `AUTHOR_TITLE`, `listenarr.application/Search/Core/SearchQueryParser.cs:108-111`) is `AudibleAuthorSearchWorkflow.SearchByAuthorAndTitleAsync` (`listenarr.application/Search/Audible/AudibleAuthorSearchWorkflow.cs:111-180`). It never issues a keyword search. It:

1. Calls `AudibleAuthorPageCollector.CollectAsync` (`listenarr.application/Search/Audible/AudibleAuthorPageCollector.cs:26-80`) with `candidateLimit` 5 from the frontend's `cap`, so `pageSize` is 10 (`:34`), and loops `for (var page = 1; page <= int.MaxValue; page++)`.
2. Each page call goes to `AudibleService.SearchByAuthorAsync` → `AudibleAuthorCatalogWorkflow.SearchByAuthorAsync` (`listenarr.application/Metadata/Audible/AudibleAuthorCatalogWorkflow.cs:166-177`), which resolves the author name (one request) and then `GetBooksByResolvedAuthorAsync` (`:218-234`), which fetches the **entire** catalogue via `GetAllBooksByAuthorAsync` (`:185-216`, up to 10 pages of 50 through `GetDirectAuthorCatalogResultsAsync` at `:236-293`) and slices one page of 10 out of it. For 202 titles that is 21 page calls, each costing about 6 requests: roughly 126 HTTP requests for one row.
3. Filters by substring, `:152-157`:

```csharp
authorFiltered = authorFiltered.Where(b =>
    (!string.IsNullOrWhiteSpace(b.Title) && b.Title.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0) ||
    (!string.IsNullOrWhiteSpace(b.Subtitle) && b.Subtitle.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0));
```

`"Mistborn".IndexOf("Mistborn, The Final Empire")` is -1. So is the subtitle check. The correct book, already fetched, is discarded. The method returns null, `SearchService.Intelligent.cs:57-68` sees no Audible-first result, and execution falls into the fallback described under D2 below, which scores candidates against the literal string `AUTHOR:Brandon Sanderson TITLE:Mistborn, The Final Empire`. Whatever is first in that list is auto-ticked.

The same path handles the "Find Match" modal (`fe/src/components/domain/audiobook/LibraryImportSearchModal.vue:139-154`), with the same `cap: 5`. Retyping the same words in the modal reproduces the failure, and each keystroke after the 400 ms debounce (`:134-137`) triggers another 126-request walk. That is the slowness.

No test covers `SearchByAuthorAndTitleAsync`; the only `AUTHOR_TITLE` test is the parser case at `tests/Features/Application/Search/Core/SearchWorkflowHelperTests.cs:38`.

## Confirmed defects

### D1. No threshold, auto-tick on any result

`fe/src/stores/libraryImport.ts:56-66`:

```ts
function pickBestMatch(results: SearchResult[], detectedAuthor?: string): SearchResult | null {
  if (!results.length) return null
  if (!detectedAuthor) return results[0] ?? null
  const needle = detectedAuthor.toLowerCase()
  const scored = results.map((r) => {
    const resultAuthor = (r.authors?.[0]?.name ?? '').toLowerCase()
    const match = resultAuthor && (resultAuthor.includes(needle) || needle.includes(resultAuthor))
    return { r, match }
  })
  return scored.find((s) => s.match)?.r ?? results[0] ?? null
}
```

and `:376-386`: `selectedMatch: first, selected: first !== null`. The author check reorders, never rejects. The row component already computes an author-mismatch signal and uses it only as a tooltip (`LibraryImportRow.vue:146-150`, `:89-90`).

### D2. The raw prefixed query leaks into the fallback path

`listenarr.application/Search/Core/SearchService.Intelligent.cs`: `actualQuery` is extracted at `:21` and used only for the Audible-first branches and logging. The fallback uses raw `query`: candidate collection at `:111-112`, both scorers at `:234-235`, `ScoreResult` at `:243`. The Relaxed containment gate at `:288-294` then keeps any result whose source contains `audible`, `audnex` or `openlibrary` regardless of score (note the duplicated `Contains("audible")` at `:289`).

### D3. Transport failures look like zero matches

`listenarr.application/Metadata/Audible/AudibleApiClient.cs:83-101` returns null for any non-success status, timeout or exception, which becomes `200 []`. The store then sets `hasSearched: true` (`libraryImport.ts:383-386`) and `startProcessing` never retries it (`:151`, `:340`). In `AudibleAuthorPageCollector.cs:52-56` an empty page is read as end-of-catalogue, so a 429 on page 3 of the walk above truncates the catalogue silently. Upstream PR #910 targets the client half; check whether it merged.

### D4. Metadata shape defects in the import payload

All in `fe/src/stores/libraryImport.ts`:

- `:123` multiplies `lengthMinutes` by 60. Backend `Runtime` is minutes everywhere (`MetadataConverters.cs:82`, `Audiobook.cs:50`); the non-ASIN response shape only emits `lengthMinutes` (`SearchResponseMapper.cs:404`). Every title-path import stores a runtime 60 times too large.
- `:104-110` flattens `series[]` to the first entry and never populates `seriesMemberships`, which `AudibleBookMetadata.cs:34` accepts and `:86-90` applies.
- `:500-506` normalises `genres` and `series` in the `searchResult` payload but not `isbn`. Audible emits it as a string (`SearchResponseMapper.cs:407`), the backend binds `List<string>` (`SearchResult.cs:108`), no lenient converter is registered (`ListenarrServiceRegistration.cs:41-44`). Any result carrying an ISBN makes the add return 400.

### D5. The fix-up UI

`LibraryImportSearchModal.vue`: one modal per row, opened from a 14 px magnifier button (`LibraryImportRow.vue:109-115`); two text inputs; results capped at 5 (`:147-148`); each result shows title, first author name, first series name and ASIN (`:63-75`), no cover size, no year, no runtime, no narrator, no language, nothing that distinguishes "Mistborn" (1499 min) from "Mistborn: Secret History" (329 min); click to select, no keyboard navigation of results; the initial query deliberately skips `detectedTitle` (`:114-118` comment: "detectedTitle comes from the audio file's album tag which is often the series name") so the modal and the auto-search start from different strings. There is no way to retry all unmatched rows with a different strategy (folder name, filename, without author), no way to see why a row was not matched, and no candidate list on the row itself, so every doubtful row costs a modal round trip.

## Approach

### Step 1. Replace the author-plus-title strategy (backend)

In `AudibleAuthorSearchWorkflow.SearchByAuthorAndTitleAsync`:

1. First try one keyword search with author and title combined, through `AudibleProductSearchWorkflow.SearchProductsDirectAsync` with `query: $"{author} {title}"`, `limit: 50`, `sortBy: "Relevance"`. Keep candidates whose authors include the requested author (reuse `AudibleAuthorCatalogMatcher.MatchesTarget`, `listenarr.application/Metadata/Audible/AudibleAuthorCatalogMatcher.cs:23-51`, with a null author ASIN). If that returns nothing, retry with `query: title` alone and the same author filter. This is one or two requests instead of 126 and, for the worked example, returns exactly the two Sanderson candidates.
2. Only if both return nothing, fall back to the catalogue walk. When you do walk, walk once: call `GetAllBooksByAuthorAsync` directly with limit 500 rather than paging through `AudibleAuthorPageCollector` with `pageSize` 10, and cache the result per author name for the lifetime of the scoped search (a simple dictionary on the workflow instance is enough since it is scoped; confirm the DI lifetime in `listenarr.infrastructure/DependencyInjection/`).
3. Delete the substring filter at `:152-157`. Replace it with a tolerant title match: normalise both sides with `TitleUtils.NormalizeTitle` (`listenarr.domain/Common/TitleUtils.cs:24-51`), tokenise, and accept when the detected title's tokens minus stopwords are a subset of the candidate's title plus subtitle plus series-name tokens, or when `TitleUtils.AreTitlesSimilar` (`:53-91`) holds in either direction against title, subtitle or `"{title}: {subtitle}"`. For the worked example: detected tokens `{mistborn, final, empire}` against candidate `{mistborn, book, 1, mistborn, saga}` leaves `{final, empire}` unmatched, so this alone is not enough; the keyword search in step 1 is what finds it, and the scoring in Step 2 is what ranks it above Secret History. Do not make the filter stricter than the keyword search; the filter's job after Step 1 is to drop obvious non-matches (different author, summaries, podcasts), not to demand the title text.
4. Return all surviving candidates, not just the first, so the frontend can show alternatives.

Also bound the loop in `AudibleAuthorPageCollector.cs:36` (20 pages) for any remaining caller, and stop the frontend sending `cap` (`fe/src/utils/libraryImportSearch.ts:64-86`, `libraryImport.ts:371`, `LibraryImportSearchModal.vue:147-148`) or make `StructuredSearchWorkflow.cs:134` not feed it into page size.

Tests: new `tests/Features/Application/Search/Audible/AudibleAuthorSearchWorkflowTests.cs` with a fake `AudibleService` (see `tests/Features/Application/Metadata/Audible/AudibleServiceAuthorFallbackTests.cs` for the existing fake pattern). Cases: keyword search returns two Sanderson candidates and one by "Briefly Summaries", author filter drops the summary; keyword search returns nothing and the catalogue walk runs exactly once; detected title "Mistborn, The Final Empire" does not drop candidate title "Mistborn" subtitle "Mistborn, Book 1".

### Step 2. Score every candidate and return the score (backend)

Add a pure scoring function in `listenarr.application/Search/Scoring/` that takes the request (title, author, optional `durationSeconds`, optional series and position hints) and a candidate, and returns 0 to 1 with a breakdown. Inputs that matter, in order: author agreement (any candidate author name normalised equals the request author, or `MatchesTarget`), title agreement (token subset or `AreTitlesSimilar` against title, subtitle, series name), runtime agreement when the request has a duration (candidate `lengthMinutes` within 10 percent scores full, within 25 percent half, otherwise zero; this is what separates `Mistborn` at 1499 min from `Secret History` at 329 min when the files total about 25 hours), series position agreement when the request carries "Book 1" or a folder like "Mistborn 1", language agreement with the configured search language, and a small penalty for `format_type` abridged or a runtime under 60 minutes when the request duration is unknown (summaries and samples). Reusable pieces: `AudiobookMatchingService.CalculateTitleSimilarity` (`listenarr.application/Audiobooks/Matching/AudiobookMatchingService.cs:282-303`, token overlap) and its runtime formula (`:243`); lift them out before plan 05 deletes the class. `SearchResultScorerService.cs:30-36` has tuned weights for the generic search page; do not reuse it directly, its title-containment weight assumes a free-text query.

Populate a `matchScore` and a short `matchReasons` array on every result of an Advanced search that carried a title, on both response shapes (`SearchResponseMapper.cs:41-69` and `:331-425`; `MapMetadataResultToAudibleAsync` never emits `score` today). The Audible-first branches return before any scoring at `SearchService.Intelligent.cs:52-68`; score them before returning. Sort by `matchScore` descending. Update `fe/src/types/index.ts` `SearchResult` (`:94`) in the same commit.

The request needs a `durationSeconds` hint. Plan 02 adds it to the unmatched rows; until then the field is optional and the score simply omits the runtime term.

### Step 3. Fix the fallback query (backend, small)

In `SearchService.Intelligent.cs`, pass `actualQuery` (or the parsed title and author) to `CollectCandidatesAsync` at `:111`, both evaluator calls at `:234-235`, and `ScoreResult` at `:243`. Remove the duplicate `Contains("audible")` at `:289`. Leave the Relaxed-mode authoritative bypass alone; it belongs to the general search page.

### Step 4. Gate the auto-select (frontend)

In `libraryImport.ts`, replace `pickBestMatch` and the `selected: first !== null` line with three outcomes driven by `matchScore`:

- `matched`: best score at or above a named threshold constant (start at 0.75), or an ASIN search whose single result's `asin` equals `detectedAsin` case-insensitively. Auto-selected and ticked.
- `needs-review`: candidates exist but the best is below threshold, or the top two are within 0.1 of each other. `selectedMatch` set to the best so the row shows it, `selected: false`, `candidates` kept on the item (top 5) so the row can offer them inline.
- `unmatched`: no candidates.

Add `matchState: 'unsearched' | 'matched' | 'needs-review' | 'unmatched'` and `candidates: SearchResult[]` to `LibraryImportItem`. Persist both in the localStorage entry. `toggleSelectAll` (`:446-454`) ticks only `matched`. `importSelected` (`:489`) refuses rows that are not `matched`; `selectMatch` (a human choice) sets `matched`. For ASIN searches (`:372-376`) stop taking `results[0]` blindly.

A transport failure or a rate-limit signal in `processNext` (`:360-399`) must leave the row `unsearched` and pause the queue with a visible reason, instead of setting `hasSearched: true` in the `catch` at `:389-396`. Backend half of D3 unless upstream #910 merged: make `AudibleApiClient` distinguish a transport or 429 failure from an empty result, propagate through `AudibleProductSearchWorkflow` and the collector (a failed page is not end-of-catalogue), and surface it on the `/search` response as a non-200 or a top-level `rateLimited` flag. Honour `Retry-After`.

### Step 5. Make fixing a match fast (frontend)

The goal is that a doubtful row can be resolved without opening a modal, and a batch of unmatched rows can be retried with a different strategy in one click.

- **Inline candidates.** In `LibraryImportRow.vue`, when `matchState` is `needs-review`, render the top candidates (from `item.candidates`) as a compact dropdown or radio list in the match cell: cover thumbnail, title, subtitle, first author, series and position, runtime in hours and minutes, year, language, and the `matchScore` with its reasons as a tooltip. One click selects. Show the same list on a `matched` row behind a "change" affordance so a wrong auto-match is one click to correct.
- **Explain the state.** Replace the bare "No match found" (`:100-103`) with the reason: no results, results but author disagreed, results but runtime disagreed, rate limited, search failed. The score breakdown from Step 2 supplies this.
- **Retry strategies in bulk.** In `LibraryImportFooter.vue`, add a "Retry unmatched" menu with strategies: title and author (default), folder name and author, folder name only, filename stem only, title without author. Each strategy is a different `buildLibraryImportSearchParams` variant; add them to `fe/src/utils/libraryImportSearch.ts` with tests. Run the chosen strategy over every `unmatched` and `needs-review` row through the existing queue in `processNext`, and record which strategy produced the match on the item.
- **The modal itself.** Keep it for free-text search, but: start it from the same query the auto-search used plus the alternative strategies as one-click chips; drop the `cap: 5` and show up to 20 results; render the same rich result rows as the inline list; add arrow-key and Enter selection; keep the ASIN shortcut. Remove the comment and behaviour at `:114-118` that skips `detectedTitle`, since after plan 02 the detected title is the `album` tag or the folder name, both worth trying.
- **Do not block the table on searches.** `processNext` is already sequential; keep it that way for rate limiting, but make sure a row re-search from the inline list or the modal does not wait behind the queue (it is a separate call today via `searchItem`; keep that).

### Step 6. Fix the payload shape (frontend)

In `matchToMetadata` (`libraryImport.ts:97-132`): delete the `* 60`; build `seriesMemberships` from the full `series[]` array (check `AudiobookSeriesMembership` in `listenarr.domain/Audiobooks/` for field names) while keeping the primary `series`/`seriesNumber`/`seriesAsin`. In `importSelected` (`:500-506`) normalise `isbn` to an array.

## Files you will touch

Backend:
- `listenarr.application/Search/Audible/AudibleAuthorSearchWorkflow.cs`, `AudibleAuthorPageCollector.cs`
- `listenarr.application/Search/Core/SearchService.Intelligent.cs`
- `listenarr.application/Search/Scoring/` (new match scorer)
- `listenarr.api/Features/Search/SearchResponseMapper.cs`, `StructuredSearchWorkflow.cs` (accept `durationSeconds`, stop mapping `cap` to page size)
- `listenarr.application/Metadata/Audible/AudibleApiClient.cs`, `AudibleProductSearchWorkflow.cs` (Step 4 backend half)

Frontend:
- `fe/src/stores/libraryImport.ts`, `fe/src/utils/libraryImportSearch.ts`
- `fe/src/components/domain/audiobook/LibraryImportRow.vue`, `LibraryImportSearchModal.vue`, `LibraryImportFooter.vue`
- `fe/src/services/api.ts`, `fe/src/types/index.ts`

Tests:
- new `tests/Features/Application/Search/Audible/AudibleAuthorSearchWorkflowTests.cs` and a scorer test class
- `tests/Features/Application/Search/Scoring/SearchServiceScoringTests.cs`, `tests/Features/Api/Features/Search/IntelligentSearchIntegrationTests.cs`
- `tests/Features/Application/Metadata/Audible/AudibleServiceTests.cs` (429)
- `fe/src/__tests__/libraryImport.store.spec.ts`, `libraryImportSearch.spec.ts`, `LibraryImportSearchModal.spec.ts`, `LibraryImportFooter.spec.ts`

## Gotchas

- You cannot call Audible from the backend test container; every test needs a fake. The existing fakes live under `tests/Features/Application/Metadata/Audible/`. Capture the four real responses from the worked example table into fixture JSON so the tests pin real shapes.
- Two response shapes share one frontend `SearchResult` type. ASIN-path results have `runtime`, `series` as a string, `seriesNumber`, `score`; non-ASIN results have `lengthMinutes`, `releaseDate`, `authors[]`, `series[]`. Scoring on the server and returning one `matchScore` sidesteps most of this, but the inline candidate renderer still has to read both.
- Search results often carry `authors: [{asin, name: undefined}]`, which is why `_enrichMetadata` (`libraryImport.ts:461-484`) exists. Author agreement must tolerate a missing name and not count it as disagreement.
- `AudibleAuthorCatalogWorkflow.SearchByAuthorAsync` is used by the author-monitoring feature too. Changing `AudibleAuthorSearchWorkflow` is safe; changing the catalogue workflow's paging semantics is not in scope.
- The "Find Match" modal's `runSearch` has no `catch`, so a failed request leaves `hasSearched` false and the spinner stops silently. Fix while you are there.
- Existing frontend tests at `libraryImport.store.spec.ts:378` and `libraryImportSearch.spec.ts:26-58` assert which params are sent. Update them when `cap` goes.

## Acceptance criteria

1. Backend test: request author "Brandon Sanderson", title "Mistborn, The Final Empire", fake keyword response with the four real products; the workflow returns the two Sanderson candidates, `B004SOK2SE` scores highest when a duration hint of about 1499 minutes is supplied, and the catalogue walk is never invoked.
2. Backend test: the fallback path receives the parsed title, not `AUTHOR:... TITLE:...`.
3. Backend test: a 429 is not reported as an empty successful result.
4. Frontend test: detected title "Chapter 1" and author "Michael Kramer" with unrelated results ends `needs-review`, unticked, with candidates retained.
5. Frontend test: an exact author and title with runtime within 10 percent ends `matched` and ticked; an ASIN result with a different ASIN does not auto-select.
6. Frontend test: "Retry unmatched" with the folder-name strategy re-searches only `unmatched` and `needs-review` rows.
7. Frontend test: a rate-limited row stays `unsearched` and the queue pauses.
8. `matchToMetadata` on `lengthMinutes: 600` yields `runtime: 600`; an `isbn` string is accepted by `POST library/add`.
9. "Select all" ticks only `matched` rows.
10. Manual check in the running app against the real library: the Mistborn row auto-matches to `B004SOK2SE`, and a doubtful row can be corrected from the row itself without a modal.
11. Backend suite: baseline plus your tests, same 2 known failures. Frontend type-check, unit tests and lint clean.

## Out of scope

Grouping and detection quality and the `durationSeconds` field on rows (plan 02), what import does after a match (plans 03 and 04), Relaxed-mode bypass semantics for the general search page, the author-monitoring feature's use of the catalogue workflow.
