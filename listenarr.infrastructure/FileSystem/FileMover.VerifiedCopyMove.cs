using System.Security.Cryptography;
using Listenarr.Domain.Audiobooks.Enumerations;
using Microsoft.Extensions.Logging;

namespace Listenarr.Infrastructure.FileSystem;

public partial class FileMover
{
    internal Func<string, bool> FuseProbe { get; init; } = LinuxFuseFileSystem.Contains;
    internal Func<Task>? AfterVerifiedCopyPublishedForTestAsync { get; init; }
    internal Func<Task>? AfterVerifiedCopySourceDeletedForTestAsync { get; init; }

    public bool RequiresVerifiedCopyMove(string source, string destination) =>
        FuseProbe(source) || FuseProbe(destination);

    /// <remarks>
    /// The destination is created exclusively, so an existing file is never replaced, and the
    /// source is deleted only once the destination has been read back and matches the bytes that
    /// were copied. Until then a failure removes the copy and leaves the source as it was. The
    /// journal records content rather than physical identity, which FUSE cannot keep stable, so
    /// startup recovery can settle an interrupted move after a remount.
    /// </remarks>
    public async Task<bool> MoveFileByVerifiedCopyAsync(
        string source,
        string destination,
        Guid operationId,
        int audiobookId,
        int audiobookFileId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(audiobookId);
        ArgumentOutOfRangeException.ThrowIfNegative(audiobookFileId);
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException(
                "A verified copy move requires a non-empty operation ID.",
                nameof(operationId));
        }

        if (_fileMutationJournalStore == null)
        {
            LogVerifiedCopyBlocked(source, destination, "Durable file-move state is unavailable");
            return false;
        }
        if (await IsVerifiedCopyMoveBlockedAsync(source, source, destination)
            || await IsVerifiedCopyMoveBlockedAsync(destination, source, destination)
            || IsKnownReadOnlyMutationEndpoint(FileAction.Move, source, destination))
        {
            return false;
        }

        using var pathLock = await TryAcquireFileMoveGateAsync(
            source,
            destination,
            allowExistingAliasForRecovery: true);
        if (pathLock == null)
        {
            return false;
        }

        using var sourceEntry = pathLock.SourceParent.TryOpenExistingFile(
            pathLock.SourceName,
            requireDeleteAccess: true);
        using (var existing = pathLock.DestinationParent.TryOpenExistingFile(
            pathLock.DestinationName,
            requireDeleteAccess: false))
        {
            if (sourceEntry == null || !sourceEntry.IsRegularFile() || existing != null)
            {
                LogVerifiedCopyBlocked(
                    source,
                    destination,
                    existing != null
                        ? "The destination already exists"
                        : "The source is not an available regular file");
                return false;
            }
        }

        var cancellationToken = CancellationToken.None;
        var sourceLength = sourceEntry.GetLength();
        var sourceLastWrite = sourceEntry.GetLastWriteTimeUtc();
        var journal = await _fileMutationJournalStore.GetOrCreateAsync(
            new FileMutationJournalClaim(
                operationId,
                FileAction.Move,
                pathLock.SourcePath,
                pathLock.DestinationPath,
                FileMutationProtocol.ContentProofIdentity,
                FileMutationProtocol.ContentProofIdentity,
                FileMutationProtocol.ContentProofIdentity,
                sourceLength,
                SourceSha256: null,
                audiobookId,
                audiobookFileId,
                FileMutationProtocol.VerifiedCopy),
            cancellationToken);
        if (journal.State != FileMutationJournalState.Planned)
        {
            throw new InvalidOperationException(
                "The verified copy move operation ID is already in use.");
        }

        PinnedDirectoryCreation.PinnedFileEntry? targetEntry = null;
        try
        {
            // Recorded before the file exists, so an interrupted copy is always attributable.
            await AdvanceVerifiedCopyAsync(
                operationId,
                FileMutationJournalState.TargetIdentityPersisted);
            targetEntry = pathLock.DestinationParent.CreateNewFile(pathLock.DestinationName);
            var sourceSha256 = await CopyAndHashAsync(sourceEntry, targetEntry, cancellationToken);
            PreserveVerifiedCopyMetadata(sourceEntry, targetEntry);
            await _fileMutationJournalStore.SetSourceSha256Async(
                operationId,
                FileMutationProtocol.ContentProofIdentity,
                sourceLength,
                sourceSha256,
                cancellationToken);
            if (!await targetEntry.MatchesAsync(sourceLength, sourceSha256, cancellationToken))
            {
                throw new IOException("The copied file failed content verification.");
            }
            pathLock.DestinationParent.FlushDirectoryEntry();
            if (AfterVerifiedCopyPublishedForTestAsync != null)
            {
                await AfterVerifiedCopyPublishedForTestAsync();
            }

            if (!sourceEntry.VisiblePathMatches()
                || !sourceEntry.MatchesMetadata(sourceLength, sourceLastWrite)
                || !targetEntry.VisiblePathMatches())
            {
                throw new IOException("The file changed while it was being moved.");
            }

            await AdvanceVerifiedCopyAsync(operationId, FileMutationJournalState.TargetVerified);
            await AdvanceVerifiedCopyAsync(
                operationId,
                FileMutationJournalState.SourceDeletionAuthorized);
            sourceEntry.Delete(immediateWindows: true);
        }
        catch (Exception exception) when (exception is not (
            OutOfMemoryException or StackOverflowException))
        {
            await TryUndoVerifiedCopyAsync(operationId, sourceEntry, targetEntry, exception);
            throw;
        }
        finally
        {
            targetEntry?.Dispose();
        }

        // From here the destination is the only copy. A failure leaves the journal open and
        // startup recovery completes the owner metadata from the verified destination.
        pathLock.SourceParent.FlushDirectoryEntry();
        if (AfterVerifiedCopySourceDeletedForTestAsync != null)
        {
            await AfterVerifiedCopySourceDeletedForTestAsync();
        }
        await AdvanceVerifiedCopyAsync(operationId, FileMutationJournalState.SourceDeleted);
        await AdvanceVerifiedCopyAsync(operationId, FileMutationJournalState.Completed);
        LogMutation(
            FileMutationOutcome.Success,
            FileAction.Move,
            source,
            destination,
            "Verified copy move");
        return true;
    }

    private Task AdvanceVerifiedCopyAsync(Guid operationId, FileMutationJournalState state) =>
        _fileMutationJournalStore!.AdvanceAsync(
            operationId,
            state,
            FileMutationProtocol.ContentProofIdentity,
            audiobookId: null,
            error: null,
            CancellationToken.None);

    private async Task<bool> IsVerifiedCopyMoveBlockedAsync(
        string path,
        string source,
        string destination)
    {
        if (_rootFolderRepository == null || _rootFolderStorageHealthResolver == null)
        {
            return false;
        }

        var managedRoot = await ResolveManagedRootPathAsync(path);
        if (managedRoot.HasUnavailableOverlap)
        {
            LogVerifiedCopyBlocked(
                source,
                destination,
                "The path overlaps a configured root whose filesystem identity is unavailable");
            return true;
        }
        if (managedRoot.Root == null)
        {
            return false;
        }

        var storage = await _rootFolderStorageHealthResolver.ResolveAsync(managedRoot.Root);
        if (storage.CanMutateFilesystem
            || (storage.CanPublishNewFiles && storage.CanRetireAfterVerifiedCopy))
        {
            return false;
        }

        // A FUSE root reports a new identity after every cache eviction or remount, so only a
        // bare identity mismatch is ignored. Missing, read-only or semantics failures are
        // reported with other reasons and still block.
        if (storage.State == RootFolderStorageState.Changed
            && storage.Reason == RootFolderStorageReason.IdentityMismatch
            && FuseProbe(managedRoot.Root.Path))
        {
            return false;
        }

        LogVerifiedCopyBlocked(
            source,
            destination,
            storage.Message ?? "The managed root does not authorize filesystem mutations");
        return true;
    }

    private static async Task<string> CopyAndHashAsync(
        PinnedDirectoryCreation.PinnedFileEntry source,
        PinnedDirectoryCreation.PinnedFileEntry target,
        CancellationToken cancellationToken)
    {
        await using var input = source.OpenReadStream(128 * 1024, asynchronous: false);
        await using var output = target.OpenWriteStream(128 * 1024, asynchronous: false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        await output.FlushAsync(cancellationToken);
        output.Flush(flushToDisk: true);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private void PreserveVerifiedCopyMetadata(
        PinnedDirectoryCreation.PinnedFileEntry source,
        PinnedDirectoryCreation.PinnedFileEntry target)
    {
        try
        {
            source.PreserveMarkerlessMetadataTo(target);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Some FUSE mounts refuse chmod or utimens. The audio is what matters.
            _logger.LogDebug(exception, "Could not preserve file mode or timestamp on a verified copy");
        }
    }

    private async Task TryUndoVerifiedCopyAsync(
        Guid operationId,
        PinnedDirectoryCreation.PinnedFileEntry source,
        PinnedDirectoryCreation.PinnedFileEntry? target,
        Exception cause)
    {
        try
        {
            if (!source.VisiblePathMatches())
            {
                // The source is gone or replaced, so the copy may be the only good one.
                return;
            }

            if (target != null && target.VisiblePathMatches())
            {
                target.Delete(immediateWindows: true);
            }
            await _fileMutationJournalStore!.CloseUnmovedAsync(
                operationId,
                $"The move was undone: {cause.Message}",
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is not (
            OutOfMemoryException or StackOverflowException))
        {
            _logger.LogWarning(
                exception,
                "Verified copy move {OperationId} could not be undone; startup recovery will settle it",
                operationId);
        }
    }

    private void LogVerifiedCopyBlocked(string source, string destination, string reason) =>
        LogMutation(FileMutationOutcome.Blocked, FileAction.Move, source, destination, reason);
}
