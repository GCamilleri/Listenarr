/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using Listenarr.Domain.Common;

namespace Listenarr.Api.Features.Downloads;

/// <summary>
/// Decides whether an incoming file can join an audiobook that already has files. Manual
/// import registers by explicit audiobook id and keeps the book's existing folder, so a
/// wrong match would silently mix two books in one folder. The file therefore has to show
/// that it belongs: by ASIN, or by a tag, file or folder name that names this book.
/// </summary>
public static class ManualImportMergeGuard
{
    public const string RefusalWarningCode = "audiobook_already_has_files";

    public const string RefusalMessage =
        "The audiobook already has files, and nothing in this file's tags or name shows that it is the same book. "
        + "Importing it could mix two books together.";

    // Words that surround a title without naming a different book.
    private static readonly HashSet<string> NeutralWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "the", "by", "of",
        "abridged", "unabridged", "audiobook", "audio", "book", "bk", "vol", "volume",
        "part", "pt", "cd", "disc", "disk", "chapter", "track",
        "mp3", "m4b", "m4a", "flac", "kbps"
    };

    public static bool BelongsToAudiobook(
        Audiobook audiobook,
        AudioMetadata? metadata,
        string sourcePath)
    {
        ArgumentNullException.ThrowIfNull(audiobook);
        if (!string.IsNullOrWhiteSpace(audiobook.Asin)
            && string.Equals(
                audiobook.Asin.Trim(),
                metadata?.Asin?.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var seriesWords = Words(audiobook.Series)
            .Concat(audiobook.SeriesMemberships?.SelectMany(series => Words(series.SeriesName)) ?? [])
            .ToHashSet(StringComparer.Ordinal);
        var titleWords = SignificantWords(audiobook.Title);
        // "Mistborn: The Final Empire" in the Mistborn series is often tagged without the
        // series name, so only the rest of the title is required.
        var requiredWords = titleWords.Where(word => !seriesWords.Contains(word)).ToList();
        if (requiredWords.Count == 0)
        {
            requiredWords = titleWords;
        }
        if (requiredWords.Count == 0)
        {
            return false;
        }

        var knownWords = titleWords
            .Concat(seriesWords)
            .Concat(Words(audiobook.Subtitle))
            .Concat(audiobook.Authors?.SelectMany(Words) ?? [])
            .Concat(audiobook.Narrators?.SelectMany(Words) ?? [])
            .ToHashSet(StringComparer.Ordinal);

        return Labels(metadata, sourcePath).Any(label =>
        {
            var labelWords = Words(label).ToList();
            // Words left over belong to another title: "Mistborn: Secret History" is not
            // "Mistborn", even though it contains it.
            return requiredWords.All(labelWords.Contains)
                && labelWords.All(word =>
                    knownWords.Contains(word)
                    || NeutralWords.Contains(word)
                    // A number is a track, year or series position, unless the title is one.
                    || word.All(char.IsDigit));
        });
    }

    private static IEnumerable<string?> Labels(AudioMetadata? metadata, string sourcePath)
    {
        yield return metadata?.Album;
        yield return metadata?.Title;
        yield return Path.GetFileNameWithoutExtension(sourcePath);

        var folder = Path.GetDirectoryName(sourcePath);
        while (DiscFolderRules.IsDiscDirectory(Path.GetFileName(folder)))
        {
            folder = Path.GetDirectoryName(folder);
        }
        yield return Path.GetFileName(folder);
    }

    private static List<string> SignificantWords(string? value)
    {
        var words = Words(value).ToList();
        var significant = words.Where(word => !NeutralWords.Contains(word)).ToList();
        return significant.Count > 0 ? significant : words;
    }

    private static IEnumerable<string> Words(string? value) =>
        FileUtils.NormalizeComparisonValue(value?.Replace("'", string.Empty).Replace("\u2019", string.Empty))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
