/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using Listenarr.Api.Dtos.ManualImport;
using Listenarr.Domain.Common;

namespace Listenarr.Api.Features.Downloads;

public partial class ManualImportController
{
    /// <summary>
    /// Library state the destination guards need, as it was before the batch published
    /// anything. Loaded on first use, because most imports trip neither guard.
    /// </summary>
    private sealed class ManualImportGuardContext(
        IAudiobookRepository audiobookRepository,
        IAudiobookFileRepository fileRepository,
        IFileSystem fileSystem,
        bool allowMergeIntoExistingAudiobook)
    {
        private readonly Dictionary<int, IReadOnlyList<string>> _presentFilesByAudiobook = [];
        private readonly Dictionary<int, IReadOnlyCollection<string>> _otherPathsByAudiobook = [];

        public bool AllowMergeIntoExistingAudiobook { get; } = allowMergeIntoExistingAudiobook;

        /// <summary>
        /// The audiobook's files that are still on disk. A book whose files are gone has
        /// nothing to mix with, and re-importing it is how its owner gets them back.
        /// </summary>
        public async Task<IReadOnlyList<string>> GetPresentFilesAsync(
            int audiobookId,
            CancellationToken cancellationToken)
        {
            if (!_presentFilesByAudiobook.TryGetValue(audiobookId, out var paths))
            {
                var files = await fileRepository.GetByAudiobookIdAsync(audiobookId, cancellationToken);
                paths = files.Select(StoredPath).OfType<string>().Where(fileSystem.FileExists).ToList();
                _presentFilesByAudiobook[audiobookId] = paths;
            }

            return paths;
        }

        public async Task<IReadOnlyCollection<string>> GetOtherAudiobookPathsAsync(
            int audiobookId,
            CancellationToken cancellationToken)
        {
            if (!_otherPathsByAudiobook.TryGetValue(audiobookId, out var paths))
            {
                var audiobooks = await audiobookRepository.GetAllAsync();
                var files = await fileRepository.GetAllAsync(cancellationToken);
                paths = audiobooks
                    .Where(other => other.Id != audiobookId)
                    .Select(other => other.BasePath)
                    .Concat(files.Where(file => file.AudiobookId != audiobookId).Select(StoredPath))
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(path => path!)
                    .ToList();
                _otherPathsByAudiobook[audiobookId] = paths;
            }

            return paths;
        }

        private static string? StoredPath(AudiobookFile file) =>
            string.IsNullOrWhiteSpace(file.CanonicalPath) ? file.Path : file.CanonicalPath;
    }

    /// <summary>
    /// Refuses a file that would join an audiobook that already has files without showing
    /// that it is the same book. Runs before anything is published.
    /// </summary>
    private async Task<ManualImportResultDto?> EvaluateMergeGuardAsync(
        ManualImportGuardContext guardContext,
        Audiobook audiobook,
        AudioMetadata? metadata,
        string sourcePath,
        string destinationPath,
        FileSystemPathSemantics destinationSemantics,
        CancellationToken cancellationToken)
    {
        var presentFiles = await guardContext.GetPresentFilesAsync(audiobook.Id, cancellationToken);
        if (presentFiles.Count == 0
            || presentFiles.Any(path => FileSystemPathIdentity.StoredPathMayIdentifySamePath(
                path,
                destinationPath,
                destinationSemantics)))
        {
            return null;
        }

        if (guardContext.AllowMergeIntoExistingAudiobook)
        {
            _logger.LogInformation(
                "Manual import adds {Path} to audiobook {AudiobookId}, which already has {FileCount} file(s), because the request allows it",
                LogRedaction.SanitizeFilePath(sourcePath),
                audiobook.Id,
                presentFiles.Count);
            return null;
        }

        metadata ??= await _metadataService.ExtractFileMetadataAsync(sourcePath);
        if (ManualImportMergeGuard.BelongsToAudiobook(audiobook, metadata, sourcePath))
        {
            return null;
        }

        return RefuseImport(
            audiobook,
            sourcePath,
            ManualImportMergeGuard.RefusalWarningCode,
            ManualImportMergeGuard.RefusalMessage);
    }

    /// <summary>
    /// Refuses to keep using a stored folder that holds other audiobooks as this book's
    /// folder. A configured root is exempt: a flat library keeps its books there on purpose.
    /// </summary>
    private async Task<ManualImportResultDto?> EvaluateSharedFolderGuardAsync(
        ManualImportGuardContext guardContext,
        Audiobook audiobook,
        string audiobookBasePath,
        string sourcePath,
        IEnumerable<RootFolder> rootFolders,
        FileSystemPathSemantics semantics,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(audiobook.BasePath)
            || string.IsNullOrWhiteSpace(audiobookBasePath)
            || rootFolders.Any(root => FileSystemPathIdentity.StoredPathMayIdentifySamePath(
                root.Path,
                audiobookBasePath,
                semantics)))
        {
            return null;
        }

        var otherPaths = await guardContext.GetOtherAudiobookPathsAsync(audiobook.Id, cancellationToken);
        return ManualImportSharedFolderGuard.ContainsOtherAudiobookPaths(
                audiobookBasePath,
                otherPaths,
                semantics)
            ? RefuseImport(
                audiobook,
                sourcePath,
                ManualImportSharedFolderGuard.RefusalWarningCode,
                ManualImportSharedFolderGuard.RefusalMessage)
            : null;
    }

    private ManualImportResultDto RefuseImport(
        Audiobook audiobook,
        string sourcePath,
        string code,
        string message)
    {
        _logger.LogWarning(
            "Refused manual import of {Path} into audiobook {AudiobookId}: {Code}",
            LogRedaction.SanitizeFilePath(sourcePath),
            audiobook.Id,
            code);
        return new ManualImportResultDto
        {
            Success = false,
            Error = message,
            WarningCode = code,
            SourcePath = sourcePath,
            Audiobook = audiobook
        };
    }
}
