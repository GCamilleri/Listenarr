namespace Listenarr.Infrastructure.FileSystem;

public sealed partial class VerifiedFileRenameTransactionCoordinator
{
    private sealed partial class ActiveVerifiedFileRenameLease
    {
        /// <summary>
        /// FUSE mounts such as unRAID user shares refuse a rename that must not replace, so
        /// the source can never be quarantined there. Keeping it would leave a second copy of
        /// every organized book on disk.
        /// </summary>
        private bool CanDeleteWithoutQuarantine(int nativeError) =>
            PinnedDirectoryCreation.IsRenameFlagUnsupported(nativeError)
            && owner.FuseProbe(journal.SourcePath);

        /// <summary>
        /// Deletes the source under its own name, after hashing both files once more. An
        /// interruption leaves either the source, which restart recovery keeps, or the
        /// verified target alone, which it records as completed.
        /// </summary>
        private async Task<VerifiedFileRenameRetirementOutcome> DeleteSourceInPlaceAsync(
            CancellationToken cancellationToken)
        {
            owner.BeforeRetirementDeleteForTest?.Invoke();
            if (!await TargetStillMatchesAsync(cancellationToken))
            {
                await owner.MarkNeedsAttentionAsync(
                    journal.OperationId,
                    "The verified organize target changed immediately before source deletion. The old source was retained and the tracked destination requires repair.",
                    CancellationToken.None);
                return VerifiedFileRenameRetirementOutcome.NeedsAttention;
            }
            if (!await SourceStillMatchesAsync(cancellationToken))
            {
                await owner.MarkSourceRetainedAsync(
                    journal.OperationId,
                    "The original source changed immediately before its deletion. The source path was retained.",
                    CancellationToken.None);
                return VerifiedFileRenameRetirementOutcome.SourceRetained;
            }

            sourceEntry.Delete(immediateWindows: true);
            sourceParent.FlushDirectoryEntry();
            await owner.AdvanceAsync(
                journal.OperationId,
                VerifiedFileRenameState.SourceDeleted,
                error: null,
                CancellationToken.None);
            await owner.AdvanceAsync(
                journal.OperationId,
                VerifiedFileRenameState.Completed,
                error: null,
                CancellationToken.None);
            return VerifiedFileRenameRetirementOutcome.Completed;
        }

        private async Task<bool> TargetStillMatchesAsync(
            CancellationToken cancellationToken) =>
            targetEntry.ProbeVisiblePathMatch()
                == RegistrationPublicationMatchOutcome.Match
            && await targetEntry.MatchesAsync(
                sourceProof.Length,
                sourceProof.Sha256,
                cancellationToken);

        private async Task<bool> SourceStillMatchesAsync(
            CancellationToken cancellationToken) =>
            sourceEntry.ProbeVisiblePathMatch()
                == RegistrationPublicationMatchOutcome.Match
            && await sourceEntry.MatchesAsync(
                sourceProof.Length,
                sourceProof.Sha256,
                cancellationToken);
    }
}
