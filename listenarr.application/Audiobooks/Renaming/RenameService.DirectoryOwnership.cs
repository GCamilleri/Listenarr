using Listenarr.Domain.Common;

namespace Listenarr.Application.Audiobooks.Renaming;

public partial class RenameService
{
    private async Task EnsureRenameHierarchyAsync(
        string source,
        string destinationDirectory,
        IReadOnlyCollection<string> allowedRoots,
        FileSystemPathSemantics semantics,
        int audiobookId,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        var boundary = LibraryDirectoryOwnershipPlanning.SelectMostSpecificBoundary(
            destinationDirectory,
            allowedRoots,
            semantics)
            ?? throw new InvalidOperationException(
                "The rename destination is outside the allowed library roots.");
        if (_fileMover.RequiresVerifiedCopyMove(source, destinationDirectory))
        {
            // Ownership records are keyed on physical identity, which this storage cannot keep.
            await _directoryOwnershipStore.EnsureAdditiveHierarchyAsync(
                destinationDirectory,
                boundary,
                semantics,
                cancellationToken);
            return;
        }

        await _directoryOwnershipStore.EnsureCreatedHierarchyAsync(
            destinationDirectory,
            boundary,
            semantics,
            "rename",
            operationId,
            audiobookId,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
    }
}
