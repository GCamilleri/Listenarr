using System.ComponentModel;
using Listenarr.Domain.Audiobooks.Enumerations;
using Listenarr.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.Persistence;

/// <summary>
/// Settles organize moves that the fork's 1.4.x releases left interrupted on FUSE storage, by
/// path and content. Physical identities there do not survive a remount, so those releases
/// parked the rows for repair, which keeps the audiobook from being organized again.
/// </summary>
public sealed partial class FileRenameRecoveryReconciler
{
    internal Func<string, bool> FuseProbe { get; init; } = LinuxFuseFileSystem.Contains;

    private enum ContentMatch
    {
        Missing,
        Match,
        Different,
        Unavailable
    }

    private async Task ReconcileByContentAsync(CancellationToken cancellationToken)
    {
        await using var readContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var pending = await readContext.FileMutationJournals
            .AsNoTracking()
            .Where(journal =>
                journal.Action == FileAction.Move
                && journal.AudiobookId != null
                && journal.AudiobookFileId >= 0
                && journal.State != FileMutationJournalState.OwnerMetadataReconciled
                && journal.State != FileMutationJournalState.RolledBack
                && journal.State != FileMutationJournalState.CompletedSourceRetained
                && (journal.SourcePhysicalObjectIdentity
                        == FileMutationProtocol.ForkContentProofIdentity
                    || journal.ProtocolVersion
                        == FileMutationProtocol.ParentGenerationMarkerlessDatabaseState))
            .OrderBy(journal => journal.CreatedAt)
            .ThenBy(journal => journal.OperationId)
            .ToListAsync(cancellationToken);
        foreach (var journal in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (journal.SourcePhysicalObjectIdentity
                == FileMutationProtocol.ForkContentProofIdentity)
            {
                await ReconcileVerifiedCopyAsync(journal.OperationId, cancellationToken);
            }
            else if (FuseProbe(journal.SourcePath))
            {
                await ReconcileStrandedFuseRenameAsync(journal.OperationId, cancellationToken);
            }
        }
    }

    private async Task ReconcileVerifiedCopyAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var journal = await db.FileMutationJournals.SingleAsync(
            candidate => candidate.OperationId == operationId,
            cancellationToken);
        var source = await ProbeContentAsync(journal.SourcePath, journal, cancellationToken);
        if (source == ContentMatch.Match)
        {
            // The source is only deleted after the copy is verified, so nothing was moved.
            if (journal.State != FileMutationJournalState.Planned)
            {
                await RemoveRedundantCopyAsync(journal, cancellationToken);
            }
            await CloseAsync(db, journal, "The interrupted move was undone.", cancellationToken);
            return;
        }

        var destination = journal.SourceSha256 == null
            ? ContentMatch.Different
            : await ProbeContentAsync(journal.DestinationPath, journal, cancellationToken);
        if (source == ContentMatch.Missing && destination == ContentMatch.Match)
        {
            await CommitDestinationAsync(db, journal, cancellationToken);
            return;
        }

        // Both missing usually means the share is not mounted yet. Only this audiobook stays
        // blocked, and the next startup checks again.
        logger.LogWarning(
            "Interrupted organize {OperationId} for audiobook {AudiobookId} is still pending: source {SourceState}, destination {DestinationState}",
            operationId,
            journal.AudiobookId,
            source,
            destination);
    }

    /// <summary>
    /// Settles moves journaled by 1.4.2 and earlier. Those failed before moving anything, or
    /// moved the file and then rejected the result, leaving owner metadata on the old path.
    /// Only database rows are changed here, and only when exactly one of the two paths holds a
    /// file of the journaled length. Anything else is left for the identity-based recovery.
    /// </summary>
    private async Task ReconcileStrandedFuseRenameAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var journal = await db.FileMutationJournals.SingleAsync(
            candidate => candidate.OperationId == operationId,
            cancellationToken);
        var source = await ProbeContentAsync(journal.SourcePath, journal, cancellationToken);
        var destination = await ProbeContentAsync(
            journal.DestinationPath,
            journal,
            cancellationToken);
        if (source == ContentMatch.Match && destination == ContentMatch.Missing)
        {
            await CloseAsync(db, journal, "The file was never moved.", cancellationToken);
        }
        else if (source == ContentMatch.Missing && destination == ContentMatch.Match)
        {
            await CommitDestinationAsync(db, journal, cancellationToken);
        }
    }

    private async Task CommitDestinationAsync(
        ListenArrDbContext db,
        FileMutationJournal journal,
        CancellationToken cancellationToken)
    {
        var audiobook = await db.Audiobooks
            .Include(candidate => candidate.Files)
            .SingleOrDefaultAsync(
                candidate => candidate.Id == journal.AudiobookId,
                cancellationToken);
        var file = audiobook?.Files?.SingleOrDefault(
            candidate => candidate.Id == journal.AudiobookFileId);
        if (audiobook == null || (file == null && journal.AudiobookFileId > 0))
        {
            await CloseAsync(
                db,
                journal,
                "The moved file is no longer tracked.",
                cancellationToken);
            return;
        }

        var ownerPointsToSource = await OwnerMetadataPointsToPathAsync(
            audiobook,
            file,
            journal.SourcePath,
            cancellationToken);
        if (ownerPointsToSource == null)
        {
            logger.LogWarning(
                "Interrupted organize {OperationId} is still pending because its path identity is unavailable",
                journal.OperationId);
            return;
        }
        if (ownerPointsToSource == false)
        {
            await CloseAsync(
                db,
                journal,
                "The audiobook was already updated to another path.",
                cancellationToken);
            return;
        }

        if (file == null)
        {
            audiobook.FilePath = journal.DestinationPath;
        }
        else
        {
            var identity = await identityResolver.ResolveAsync(
                audiobook,
                journal.DestinationPath,
                cancellationToken);
            if (identity.State != PathIdentityState.Valid)
            {
                logger.LogWarning(
                    "Interrupted organize {OperationId} is still pending because its destination path is not usable: {Reason}",
                    journal.OperationId,
                    identity.Reason);
                return;
            }

            // The file identity phase that follows records the current one.
            file.ApplyPathIdentity(journal.DestinationPath, identity);
            file.ClearPhysicalObjectIdentity();
        }

        if (await NormalizeAudiobookPathsAsync(audiobook, cancellationToken)
            != PathNormalizationOutcome.Success)
        {
            logger.LogWarning(
                "Interrupted organize {OperationId} is still pending because the audiobook paths could not be normalized",
                journal.OperationId);
            return;
        }

        await CloseAsync(
            db,
            journal,
            "The completed move was recovered.",
            cancellationToken);
    }

    /// <summary>Saves the terminal state together with any owner changes on the context.</summary>
    private async Task CloseAsync(
        ListenArrDbContext db,
        FileMutationJournal journal,
        string outcome,
        CancellationToken cancellationToken)
    {
        journal.State = FileMutationJournalState.OwnerMetadataReconciled;
        journal.Error = null;
        journal.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Settled interrupted organize {OperationId} for audiobook {AudiobookId}: {Outcome}",
            journal.OperationId,
            journal.AudiobookId,
            outcome);
    }

    private static async Task<ContentMatch> ProbeContentAsync(
        string path,
        FileMutationJournal journal,
        CancellationToken cancellationToken)
    {
        try
        {
            using var parent = PinnedDirectoryCreation.OpenPinnedHierarchyNoFollow(
                Path.GetDirectoryName(path)!,
                createMissing: false);
            using var file = parent.TryOpenExistingFile(
                Path.GetFileName(path),
                requireDeleteAccess: false);
            if (file == null)
            {
                return ContentMatch.Missing;
            }
            if (!file.IsRegularFile() || file.GetLength() != journal.SourceLength)
            {
                return ContentMatch.Different;
            }

            return journal.SourceSha256 == null
                || await file.MatchesAsync(
                    journal.SourceLength,
                    journal.SourceSha256,
                    cancellationToken)
                ? ContentMatch.Match
                : ContentMatch.Different;
        }
        catch (Exception exception) when (IsMissingPath(exception))
        {
            return ContentMatch.Missing;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or Win32Exception
                or InvalidOperationException or NotSupportedException)
        {
            return ContentMatch.Unavailable;
        }
    }

    /// <summary>
    /// Deletes an interrupted copy only when every byte in it is also at the start of the
    /// source, so removing it cannot lose anything even if it is not ours.
    /// </summary>
    private async Task RemoveRedundantCopyAsync(
        FileMutationJournal journal,
        CancellationToken cancellationToken)
    {
        try
        {
            using var sourceParent = PinnedDirectoryCreation.OpenPinnedHierarchyNoFollow(
                Path.GetDirectoryName(journal.SourcePath)!,
                createMissing: false);
            using var source = sourceParent.OpenExistingFile(
                Path.GetFileName(journal.SourcePath),
                requireDeleteAccess: false);
            using var copyParent = PinnedDirectoryCreation.OpenPinnedHierarchyNoFollow(
                Path.GetDirectoryName(journal.DestinationPath)!,
                createMissing: false);
            using var copy = copyParent.TryOpenExistingFile(
                Path.GetFileName(journal.DestinationPath),
                requireDeleteAccess: true);
            if (copy == null || !copy.IsRegularFile() || source.IdentifiesSameEntry(copy))
            {
                return;
            }

            if (await IsPrefixAsync(copy, source, cancellationToken))
            {
                copy.Delete(immediateWindows: true);
                return;
            }
        }
        catch (Exception exception) when (IsMissingPath(exception))
        {
            return;
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or Win32Exception
                or InvalidOperationException or NotSupportedException)
        {
            logger.LogDebug(exception, "Could not inspect an interrupted organize copy");
        }

        logger.LogWarning(
            "Interrupted organize {OperationId} left a file that could not be removed safely: {Path}",
            journal.OperationId,
            LogRedaction.SanitizeFilePath(journal.DestinationPath));
    }

    private static async Task<bool> IsPrefixAsync(
        PinnedDirectoryCreation.PinnedFileEntry candidate,
        PinnedDirectoryCreation.PinnedFileEntry whole,
        CancellationToken cancellationToken)
    {
        await using var left = candidate.OpenReadStream(128 * 1024, asynchronous: false);
        await using var right = whole.OpenReadStream(128 * 1024, asynchronous: false);
        if (left.Length > right.Length)
        {
            return false;
        }

        var leftBuffer = new byte[128 * 1024];
        var rightBuffer = new byte[128 * 1024];
        while (true)
        {
            var read = await left.ReadAsync(leftBuffer, cancellationToken);
            if (read == 0)
            {
                return true;
            }
            var matched = await right.ReadAtLeastAsync(
                rightBuffer.AsMemory(0, read),
                read,
                throwOnEndOfStream: false,
                cancellationToken);
            if (matched != read
                || !leftBuffer.AsSpan(0, read).SequenceEqual(rightBuffer.AsSpan(0, read)))
            {
                return false;
            }
        }
    }

    private static bool IsMissingPath(Exception exception) =>
        exception is FileNotFoundException or DirectoryNotFoundException
        || exception is Win32Exception native
            && (OperatingSystem.IsWindows()
                ? native.NativeErrorCode is 2 or 3
                : native.NativeErrorCode == 2);
}
