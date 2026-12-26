using Listenarr.Domain.Common;
using Microsoft.Extensions.Logging;

namespace Listenarr.Application.Audiobooks.Catalog;

public partial class LibraryAddService
{
    private async Task<LibraryAddOperationResult?> ResolveAndValidateDestinationAsync(
        Audiobook audiobook,
        AudibleBookMetadata metadata,
        LibraryAddOperationRequest request,
        CancellationToken cancellationToken)
    {
        var configuredRootFolders = await _rootFolderService.GetAllAsync();
        cancellationToken.ThrowIfCancellationRequested();
        var plan = await Listenarr.Application.Common.AudiobookDestinationPlanner.ResolveAsync(
            audiobook, request.DestinationPath, request.DestinationRoot,
            configuredRootFolders, _rootFolderService, _configurationService, _fileSystem, _fileNamingService, cancellationToken);
        if (plan.ErrorCode != null)
            return ValidationFailure(plan.ErrorCode, plan.ErrorMessage!, plan.RejectedPath);

        audiobook.BasePath = plan.BasePath;
        audiobook.BasePathIsUserPinned = plan.IsUserChosen;

        cancellationToken.ThrowIfCancellationRequested();
        var existingDestinationOwner = await FindExistingDestinationOwnerAsync(
            audiobook.BasePath!,
            configuredRootFolders,
            cancellationToken);
        if (existingDestinationOwner != null)
        {
            if (RepresentsSameDestinationAudiobook(
                    existingDestinationOwner,
                    audiobook))
            {
                // Repeating the same add against its already-committed destination is
                // idempotent. No filesystem mutation will occur, so relocation/mutation
                // blockers do not need to authorize that existing library location.
                return AlreadyExists(existingDestinationOwner);
            }

            // An in-place add points at a folder that already holds this book's files, and
            // registration there is by file rather than by folder. A folder holding several
            // loose books is legitimate, so exclusive folder ownership is not required.
            if (!plan.IsUserChosen || !DestinationHoldsExistingFiles(audiobook.BasePath!))
            {
                return ValidationFailure(
                    "destination_path_blocked",
                    "Destination is already assigned to another audiobook in the library.",
                    audiobook.BasePath);
            }

            _logger.LogInformation(
                "Allowing an in-place add to share library folder {BasePath} with audiobook {ExistingAudiobookId}",
                LogRedaction.SanitizeFilePath(audiobook.BasePath),
                existingDestinationOwner.Id);
        }

        var destinationBlockingReason = await _destinationMutationGuard.GetBlockingReasonAsync(
            audiobook.BasePath!,
            cancellationToken);
        return destinationBlockingReason == null
            ? null
            : ValidationFailure(
                "destination_path_blocked",
                destinationBlockingReason,
                audiobook.BasePath);
    }

    private bool DestinationHoldsExistingFiles(string destinationPath)
    {
        try
        {
            return _fileSystem.DirectoryExists(destinationPath)
                && _fileSystem
                    .EnumerateFiles(destinationPath, "*.*", SearchOption.TopDirectoryOnly)
                    .Any(FileUtils.IsAudioFile);
        }
        catch (Exception exception) when (exception is
            IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or PathTooLongException
                or System.Security.SecurityException)
        {
            // Fail closed: without proof of existing files this is not an in-place add.
            return false;
        }
    }
}
