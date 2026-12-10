# Session handoff, 16/09/2026

Written so this conversation can be compacted. Everything below is verified state, not plans.

## Where the work lives

| Branch | Commit | State |
|---|---|---|
| `integration/first-pass` | `41ee4c05` | All work. Pushed to origin. |
| `beta` (on the fork) | `41ee4c05` | Created by me; the release workflow refuses any tag not reachable from it. |
| `fix/library-import-matching` | `276fcd74` | Plan 01, merged. Pushed. |
| `fix/unmatched-scan-grouping` | rebased | Plan 02, merged. Pushed. |
| `feat/bulk-series-assignment` | `f888878c` | Plan 06, merged. Pushed. |

Worktrees under `.claude/worktrees/{plan-01,plan-02,plan-06,integration}`. No pull requests opened anywhere.

Gates on `integration/first-pass`: backend **3182 passed, 2 failed, 130 skipped** (the two are the documented container-as-root artifacts), frontend type-check clean, 91 files / 643 tests, lint clean, `dotnet format --verify-no-changes` exit 0.

Per-plan reports: `report-plan-01.md` was never written (the agent's file writes were blocked and I did not transcribe it); `report-plan-02.md` and `report-plan-06.md` are in the job tmp dir, which is not durable. Plan 01's detail exists only in the conversation transcript.

## Running backend tests across worktrees

`scripts/test-backend-docker.sh` hardcodes the named volume `listenarr-src`, so two worktrees running it concurrently silently clobber each other. Use a copy that derives `SRC_VOLUME` from the worktree path. Docker is also blocked by the Bash sandbox, so every docker call needs `dangerouslyDisableSandbox: true`.

## The live bug being worked on

**Symptom.** Organize never renames or moves anything on the user's unRAID server. Separately, startup logs `Library filesystem startup reconciliation failed during phase FileRenameRecovery; filesystem mutations remain disabled`.

**Root cause, confirmed.** Every pinned file publication used `renameat2` with `RENAME_NOREPLACE` and treated any failure as fatal. rename(2) only guarantees that flag on ext2/ext4, btrfs, tmpfs, cifs, xfs, minix, reiserfs, jfs, vfat and bpf. The user's library is on `fuse.shfs` (unRAID user share), which returns `EINVAL` (Win32Exception 22).

It compounds: a failed Organize journals a pending move, startup `FileRenameRecovery` retries it through the same syscall, the phase fails, and filesystem mutations are disabled process-wide. Nothing in the recovery code clears it, because a `NeedsAttention` journal is also a hard block demanding operator repair.

**Fix shipped in 1.4.1** (`8e0d8dcb`): fall back to `linkat` + `unlinkat` when, and only when, `renameat2` reports the flag unsupported (`EINVAL`/`ENOSYS`/`EOPNOTSUPP`). Chosen over check-then-rename because `linkat` fails atomically with `EEXIST`, preserving the no-clobber guarantee, and a hard link is the same inode, preserving physical object identity. Tests: `PinnedDirectoryCreationHardLinkPublicationTests`, two cases, both passing.

Also in that commit: organize failures no longer collapse into the single string `File organize operation failed.`. `RenameService.DescribeOrganizeFailure` maps exception types to curated safe messages with a code, never leaking exception text. `ExecuteRename_MoverException_DoesNotExposeInternalError` was rewritten to pin the new message; its real intent (no leak) is asserted unchanged.

**Status: the fix did NOT resolve it.** The user reports Organize still fails on `/mnt/user`. Awaiting logs.

### What to do when the log arrives

Ask for `docker logs listenarr 2>&1 | grep -A 6 "Failed to organize" | tail -40`. The message text discriminates:

- Still `File organize operation failed.` → they are on the **old image**. That string does not exist in 1.4.1.
- `Win32Exception (22)` again → the fallback ran and `linkat` also failed. **This is masked by my own code**: `RenameRelativeEntryNoReplaceLinuxCore` maps `linkat` errors of `EPERM`/`EOPNOTSUPP`/`ENOSYS` back to the original rename errno, so it looks identical to before. Fix that masking first so the true errno surfaces.
- A new curated message → new build, different failure; the text names which.

Also check `grep -i "reconciliation failed during phase"`. Pre-upgrade attempts may have re-journalled pending moves, disabling mutations again regardless of the fix.

If `linkat` genuinely fails on shfs, the remaining option is an existence check plus plain `renameat` (coreutils `mv -n` behaviour), gated behind the same detection. It trades the atomic no-clobber guarantee for a TOCTOU window. Note hardlinks on unRAID user shares are widely relied on by the *arr ecosystem, so linkat failing is **not** the leading theory.

## Operator repair already performed on the server

The user had 20 journal rows, all state `Planned`, meaning nothing had moved. They were deleted and the container restarted, which re-enabled filesystem mutations.

Two gotchas worth keeping:

- `Action` and `State` in `FileMutationJournals` are stored as **TEXT**, not integers. `State NOT IN (7, 8)` matches nothing. Use `Action = 'Move' AND State NOT IN ('OwnerMetadataReconciled', 'NeedsAttention')`, and verify with `SELECT changes();`.
- DB path in the container is `/app/config/database/listenarr.db`. The runtime image has no `sqlite3`; `docker exec` runs as root so `apt-get install -y sqlite3` works.

## Server workaround, still valid

Change only the **host** side of the Docker bind mount from `/mnt/user/Nextcloud/Gianni/files/Audiobooks` to `/mnt/diskN/Nextcloud/Gianni/files/Audiobooks`, leaving the container path `/audiobooks` unchanged so every stored path stays valid. unRAID array disks are XFS, which supports the flag.

Only valid if the tree is on exactly one disk (`ls -d /mnt/disk*/Nextcloud/Gianni/files/Audiobooks`). Caveats: unRAID's documented hazard about mixing `/mnt/user` and `/mnt/disk*` access, made worse because Nextcloud serves the same tree; and Listenarr reorganising files inside a Nextcloud data directory desyncs Nextcloud's index either way, needing `occ files:scan`.

unRAID "Exclusive shares" would bypass shfs cleanly but does **not** apply: it requires primary storage to be a named pool with secondary storage none, and this share is on the array.

## Releasing from the fork

`release.yml` fires on a `v*` tag and has two hard gates: the tag must be reachable from `origin/beta`, and the `Version` in `listenarr.api/Listenarr.Api.csproj` plus both `package.json` versions must equal the tag. Run `node scripts/sync-fe-version-from-csproj.mjs` after bumping the csproj.

Three fork fixes are committed on this branch and were required to release at all:
- GHCR tags now derive from `github.repository_owner` instead of hardcoded `ghcr.io/listenarrs`; Docker Hub and ATCR (the upstream maintainer's personal namespaces) dropped.
- Docker tags are lowercased in build-and-publish, because `github.repository_owner` is `GCamilleri` and Docker rejects uppercase repository names.
- The post-release `main` → `canary` sync PR is gated to `github.repository_owner == 'listenarrs'` so a fork release opens no PRs.

Published and verified anonymously pullable, multi-arch amd64/arm64: **`ghcr.io/gcamilleri/listenarr:1.4.1`**.

## Manual verification of the plan work, incomplete

- Plan 01 criterion 10: **partially done.** Verified via API that `POST /search` for "Brandon Sanderson" / "Mistborn, The Final Empire" returns exactly two Sanderson candidates, `B004SOK2SE` at matchScore 0.9467 and Mistborn: Secret History at 0.5556, so the 0.75 gate and ordering both work. The Library Import row UI is **unverified**: the unmatched scan cannot run on this Mac, failing with "The configured scan root no longer identifies its enrolled physical generation". I reproduced the identical failure on `feature/dev-setup`, so it is the pre-existing Apple Silicon limitation, not a regression.
- Plan 06 criterion 4: **partially done.** Verified via API that merging two series spellings with `renameMembership` yields one tile with positions 1, 2, 3 intact, legacy columns mirroring, and `pathChangeOutcome: none`. The Organize preview afterwards correctly proposed the folder moves once files were registered. Not checked through the UI.
- ffprobe is not installed on this Mac, so scanned rows would derive title and author from paths only. Worth knowing before reading a future manual run as pass or fail.

## Loose ends

- Two dev API instances may still be running, on ports 4545 (integration worktree) and 4547 (main checkout). `pkill` is sandbox-blocked.
- Test data I created in the integration worktree's dev DB: three fake Sanderson books with `FAKE0000NN` ASINs, plus files under `listenarr.api/bin/Debug/net10.0/Brandon Sanderson/`, and a sample library at `/tmp/claude-502/listenarr-testlibrary`.
- Beta pre-releases `v1.4.0-beta-58bd367` and `v1.4.1-beta-41ee4c0` exist on the fork as a side effect of pushing `beta`. Harmless, deletable.
- When re-running Organize: the Elantris and Warbreaker "Part 1 of 2 / Part 2 of 2" dramatized adaptations both target one folder with the same sequence-numbered filenames, so they may now fail with a file-exists error instead of silently overwriting. Separate issue from the syscall bug.
- Plans 03, 04 and 05 are untouched and still pending. Plan 04 is the closest to this area (naming variables and the custom-BasePath predicate).
