/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 */
using System.Text.RegularExpressions;
using Listenarr.Domain.Common;

namespace Listenarr.Infrastructure.Library.Scanning
{
    public partial class UnmatchedScanProcessor
    {
        // "01 - ", "Track 01 - ", "1. "
        private static readonly Regex LeadingTrackNumberPattern = new(
            @"^(track\s*)?\d+[\s\-_\.]+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // "- Part 1", "CD2", "Disc 2", "pt00"
        private static readonly Regex TrailingPartKeywordPattern = new(
            @"[\s\-_]*(part|cd|disc|chapter|pt)\s*\d+$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // "The Hobbit - 01", "The Hobbit 30"
        private static readonly Regex TrailingBareNumberPattern = new(
            @"^(?<core>.*?)[\s\-_\.]+(?<number>\d+)$",
            RegexOptions.Compiled);

        private static readonly Regex SeriesWordPattern = new(
            @"\b(?:book|bk|vol|volume)[^\p{L}\d]*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string[] SingleBookContainerExtensions = { ".m4b" };

        /// <summary>
        /// The book folder for a file: its parent directory, with any trailing disc
        /// subfolders (CD1, Disc 02, Part_3) collapsed away so the discs of one book
        /// group together instead of becoming one book each.
        /// </summary>
        internal static string ResolveBookFolder(
            string filePath,
            string canonicalRootFolderPath,
            FileSystemPathSemantics semantics)
        {
            var directory = Path.GetFullPath(
                Path.GetDirectoryName(filePath) ?? canonicalRootFolderPath);
            if (!FileSystemPathIdentity.TryGetRelativePathWithinBase(
                    canonicalRootFolderPath,
                    directory,
                    semantics,
                    out var relative)
                || string.IsNullOrWhiteSpace(relative))
            {
                return directory;
            }

            var separators = semantics.Syntax == FileSystemPathSyntax.Windows
                ? new[] { '\\', '/' }
                : new[] { '/' };
            var segments = relative
                .Split(separators, StringSplitOptions.RemoveEmptyEntries)
                .ToList();
            while (segments.Count > 1 && DiscFolderRules.IsDiscDirectory(segments[^1]))
            {
                segments.RemoveAt(segments.Count - 1);
            }

            return segments.Count == 0
                ? canonicalRootFolderPath
                : Path.GetFullPath(Path.Join(canonicalRootFolderPath, Path.Join(segments.ToArray())));
        }

        /// <summary>
        /// Picks the file that best represents a group: the largest one, falling back to
        /// the first file whose tags carried a title, then to the first file. Every branch
        /// is a total order over the group, so the choice does not move between scans.
        /// </summary>
        internal static string SelectRepresentative(
            IReadOnlyList<string> orderedFiles,
            IReadOnlyDictionary<string, long> fileLengths,
            IReadOnlyDictionary<string, PathParsedMetadata>? embeddedTagsByFile)
        {
            var best = orderedFiles[0];
            var bestLength = -1L;
            foreach (var file in orderedFiles)
            {
                var length = fileLengths.TryGetValue(file, out var value) ? value : 0L;
                if (length > bestLength
                    || (length == bestLength && string.CompareOrdinal(file, best) < 0))
                {
                    best = file;
                    bestLength = length;
                }
            }

            if (bestLength > 0)
            {
                return best;
            }

            if (embeddedTagsByFile != null)
            {
                var firstTagged = orderedFiles.FirstOrDefault(file =>
                    embeddedTagsByFile.TryGetValue(file, out var tags)
                    && !string.IsNullOrWhiteSpace(tags.Title));
                if (firstTagged != null)
                {
                    return firstTagged;
                }
            }

            return orderedFiles[0];
        }

        /// <summary>
        /// Normalized form of a title with one trailing parenthesised qualifier removed,
        /// so "Elantris (Unabridged)" can still meet "Elantris". Returns empty when there
        /// is no such suffix, which keeps the tolerance bounded to that one shape.
        /// </summary>
        private static string StripParentheticalSuffix(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return string.Empty;
            }

            var stripped = Regex.Replace(title, @"\s*\([^()]*\)\s*$", string.Empty);
            if (string.Equals(stripped, title, StringComparison.Ordinal))
            {
                return string.Empty;
            }

            return FileUtils.NormalizeComparisonValue(stripped);
        }

        private static bool TitlesAndAuthorsMatch(GroupCandidate left, GroupCandidate right)
        {
            return TitleKeysMatch(left, right)
                && CompareAuthors(left.AuthorKey, right.AuthorKey) != AuthorCompatibility.Conflict;
        }

        /// <summary>
        /// Exact normalized equality, plus the single bounded tolerance of a trailing
        /// parenthesised qualifier. Substring containment used to be the test, which
        /// merged "Wheel of Time 1" into "Wheel of Time 11".
        /// </summary>
        private static bool TitleKeysMatch(GroupCandidate left, GroupCandidate right)
        {
            if (string.IsNullOrWhiteSpace(left.TitleKey) || string.IsNullOrWhiteSpace(right.TitleKey))
            {
                return false;
            }

            if (string.Equals(left.TitleKey, right.TitleKey, StringComparison.Ordinal))
            {
                return true;
            }

            return KeysEqual(left.TitleKeyWithoutSuffix, right.TitleKey)
                || KeysEqual(left.TitleKey, right.TitleKeyWithoutSuffix)
                || KeysEqual(left.TitleKeyWithoutSuffix, right.TitleKeyWithoutSuffix);
        }

        private static bool KeysEqual(string left, string right) =>
            !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(left, right, StringComparison.Ordinal);

        private enum AuthorCompatibility
        {
            Match,
            Unknown,
            Conflict
        }

        /// <summary>
        /// A blank author is unknown, not compatible. Callers that used to read "true"
        /// here treated "no information" as "same author".
        /// </summary>
        private static AuthorCompatibility CompareAuthors(string? leftAuthor, string? rightAuthor)
        {
            if (string.IsNullOrWhiteSpace(leftAuthor) || string.IsNullOrWhiteSpace(rightAuthor))
            {
                return AuthorCompatibility.Unknown;
            }

            return FileUtils.ValuesOverlap(leftAuthor, rightAuthor)
                ? AuthorCompatibility.Match
                : AuthorCompatibility.Conflict;
        }

        /// <summary>
        /// True when every filename in the directory reads as one part of a single
        /// ordered work: either they all carry a leading track number, or they all share
        /// one stem and differ only by a trailing number. Single-file container formats
        /// are excluded from the second rule, because "Mistborn 1.m4b" beside
        /// "Mistborn 2.m4b" is a series sitting in one folder, not one book in two parts.
        /// </summary>
        private static bool IsSinglePartedBookDirectory(IReadOnlyCollection<string> files)
        {
            if (files.Count < 2)
            {
                return false;
            }

            var names = files
                .Select(file => Path.GetFileNameWithoutExtension(file) ?? string.Empty)
                .ToList();

            if (names.All(name => LeadingTrackNumberPattern.IsMatch(name)))
            {
                return true;
            }

            if (files.All(file => SingleBookContainerExtensions.Contains(
                    Path.GetExtension(file),
                    StringComparer.OrdinalIgnoreCase)))
            {
                return false;
            }

            string? sharedCore = null;
            var numbers = new List<int>(names.Count);
            foreach (var name in names)
            {
                var withoutLeadingTrack = LeadingTrackNumberPattern.Replace(name, string.Empty);
                var match = TrailingBareNumberPattern.Match(withoutLeadingTrack);
                if (!match.Success)
                {
                    return false;
                }

                var core = NormalizeGroupKey(match.Groups["core"].Value);
                // "Barsoom Book 1.mp3" beside "Barsoom Book 2.mp3" is a series in one
                // folder, not one book in two parts.
                if (SeriesWordPattern.IsMatch(core))
                {
                    return false;
                }

                if (core.Length == 0
                    || !int.TryParse(match.Groups["number"].Value, out var number))
                {
                    return false;
                }

                sharedCore ??= core;
                if (!string.Equals(sharedCore, core, StringComparison.Ordinal))
                {
                    return false;
                }

                numbers.Add(number);
            }

            return numbers.Distinct().Count() == numbers.Count;
        }

        private static bool HasDistinctTitleStems(
            IEnumerable<string> files,
            string folderPath) =>
            files
                .Select(file => ExtractTitleStem(file, folderPath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Skip(1)
                .Any();

        private static string ResolveFormat(IEnumerable<string> files) =>
            files
                .Select(file => Path.GetExtension(file).TrimStart('.').ToUpperInvariant())
                .Where(extension => !string.IsNullOrEmpty(extension))
                .GroupBy(extension => extension, StringComparer.Ordinal)
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => group.Key)
                .FirstOrDefault() ?? string.Empty;
    }
}
