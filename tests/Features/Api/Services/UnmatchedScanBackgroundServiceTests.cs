/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */

namespace Listenarr.Tests.Features.Api.Services
{
    public class UnmatchedScanBackgroundServiceTests
    {
        [Fact]
        public void BuildGroupedFilesForFolder_MergesForewordIntoSingleBookGroup()
        {
            var folder = @"D:\test\Jack of Shadows - Roger Zelazny (narrated by Eric Jason Martin)";
            var files = new[]
            {
                Path.Join(folder, "(Foreword by Joe Haldeman).mp3"),
                Path.Join(folder, "Chapter 01.mp3"),
                Path.Join(folder, "Chapter 02.mp3")
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            var group = Assert.Single(groups);
            Assert.Equal(3, group.Count);
            Assert.Contains(Path.Join(folder, "(Foreword by Joe Haldeman).mp3"), group);
            Assert.Contains(Path.Join(folder, "Chapter 01.mp3"), group);
            Assert.Contains(Path.Join(folder, "Chapter 02.mp3"), group);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_KeepsDistinctTitlesSeparated()
        {
            var folder = @"D:\test\Roger Zelazny";
            var files = new[]
            {
                Path.Join(folder, "Jack of Shadows.mp3"),
                Path.Join(folder, "Lord of Light.mp3")
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == Path.Join(folder, "Jack of Shadows.mp3"));
            Assert.Contains(groups, group => group.Single() == Path.Join(folder, "Lord of Light.mp3"));
        }

        [Fact]
        public void BuildGroupedFilesForFolder_UsesEmbeddedTitleAndAuthorToMergeMixedFolderTracks()
        {
            var folder = @"D:\test\test-import";
            var foreword = Path.Join(folder, "(Foreword by Joe Haldeman).mp3");
            var chapter1 = Path.Join(folder, "Chapter 01.mp3");
            var alchemised = Path.Join(folder, "Alchemised (Spanish Edition)_ No queda nadie a quien salvar.m4b");
            var files = new[]
            {
                foreword,
                chapter1,
                alchemised
            };

            var embeddedTags = new Dictionary<string, PathParsedMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [foreword] = new() { Title = "Jack of Shadows", Author = "Roger Zelazny" },
                [chapter1] = new() { Title = "Jack of Shadows", Author = "Roger Zelazny" },
                [alchemised] = new() { Title = "Alchemised (Spanish Edition)", Author = "SenLinYu" }
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault,
                embeddedTags);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Count == 2 && group.Contains(foreword) && group.Contains(chapter1));
            Assert.Contains(groups, group => group.Count == 1 && group.Contains(alchemised));
        }

        [Fact]
        public void BuildGroupedFilesForFolder_NumberedChapterFilesAreOneBook()
        {
            var folder = @"D:\test\The Hobbit";
            var files = Enumerable.Range(1, 30)
                .Select(i => Path.Join(folder, $"The Hobbit - {i:D2}.mp3"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            var group = Assert.Single(groups);
            Assert.Equal(30, group.Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_ChapterTitledFilesWithLeadingNumbersAreOneBook()
        {
            var folder = @"D:\test\The Hobbit";
            var files = new[]
            {
                Path.Join(folder, "01 - An Unexpected Party.mp3"),
                Path.Join(folder, "02 - Roast Mutton.mp3"),
                Path.Join(folder, "03 - A Short Rest.mp3")
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            var group = Assert.Single(groups);
            Assert.Equal(3, group.Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_DistinctContainerTitlesUnderAuthorFolderStaySeparate()
        {
            var folder = @"D:\test\Brandon Sanderson";
            var elantris = Path.Join(folder, "Elantris.m4b");
            var warbreaker = Path.Join(folder, "Warbreaker.m4b");

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { elantris, warbreaker },
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == elantris);
            Assert.Contains(groups, group => group.Single() == warbreaker);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_NumberedContainerFilesUnderAuthorFolderStaySeparate()
        {
            // A numbered run of single-file containers is a series in one folder, not one
            // book in parts, so the trailing-number rule must not merge them.
            var folder = @"D:\test\Brandon Sanderson";
            var files = new[]
            {
                Path.Join(folder, "Mistborn 1.m4b"),
                Path.Join(folder, "Mistborn 2.m4b"),
                Path.Join(folder, "Mistborn 3.m4b")
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(3, groups.Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_SeriesNumberedAlbumTagsAreNotMergedBySubstring()
        {
            var folder = @"D:\test\Robert Jordan";
            var first = Path.Join(folder, "wot01.m4b");
            var eleventh = Path.Join(folder, "wot11.m4b");
            var embeddedTags = new Dictionary<string, PathParsedMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [first] = new() { Title = "Wheel of Time 1", Author = "Robert Jordan" },
                [eleventh] = new() { Title = "Wheel of Time 11", Author = "Robert Jordan" }
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { first, eleventh },
                folder,
                FileSystemPathSemantics.CurrentHostDefault,
                embeddedTags);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == first);
            Assert.Contains(groups, group => group.Single() == eleventh);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_ParenthesisedEditionSuffixStillMergesWithBareTitle()
        {
            var folder = @"D:\test\bounded-tolerance";
            var bare = Path.Join(folder, "alpha.m4b");
            var suffixed = Path.Join(folder, "beta.m4b");
            var embeddedTags = new Dictionary<string, PathParsedMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [bare] = new() { Title = "Elantris", Author = "Brandon Sanderson" },
                [suffixed] = new() { Title = "Elantris (Unabridged)", Author = "Brandon Sanderson" }
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { bare, suffixed },
                folder,
                FileSystemPathSemantics.CurrentHostDefault,
                embeddedTags);

            var group = Assert.Single(groups);
            Assert.Equal(2, group.Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_UntaggedDistinctFileDoesNotAttachToTaggedGroup()
        {
            var folder = @"D:\test\half-tagged";
            var tagged = Path.Join(folder, "Elantris.m4b");
            var untagged = Path.Join(folder, "Warbreaker.m4b");
            var embeddedTags = new Dictionary<string, PathParsedMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [tagged] = new() { Title = "Elantris", Author = "Brandon Sanderson" },
                [untagged] = new()
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { tagged, untagged },
                folder,
                FileSystemPathSemantics.CurrentHostDefault,
                embeddedTags);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == tagged);
            Assert.Contains(groups, group => group.Single() == untagged);
        }

        [Fact]
        public void ResolveBookFolder_CollapsesDiscSubfoldersIntoTheBookFolder()
        {
            var semantics = FileSystemPathSemantics.CurrentHostDefault;
            var root = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unmatched-disc-root"));
            var book = Path.Join(root, "Author", "Book Title");

            var first = UnmatchedScanProcessor.ResolveBookFolder(
                Path.Join(book, "CD1", "01.mp3"),
                root,
                semantics);
            var second = UnmatchedScanProcessor.ResolveBookFolder(
                Path.Join(book, "CD2", "01.mp3"),
                root,
                semantics);

            Assert.Equal(book, first);
            Assert.Equal(book, second);
        }

        [Fact]
        public void ResolveBookFolder_LeavesNonDiscFolderAlone()
        {
            var semantics = FileSystemPathSemantics.CurrentHostDefault;
            var root = Path.GetFullPath(Path.Join(Path.GetTempPath(), "unmatched-plain-root"));
            var book = Path.Join(root, "Author", "Book Title");

            var resolved = UnmatchedScanProcessor.ResolveBookFolder(
                Path.Join(book, "01.mp3"),
                root,
                semantics);

            Assert.Equal(book, resolved);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_DiscSubfolderFilesFormOneGroup()
        {
            var book = @"D:\test\Author\Book Title";
            var files = new[]
            {
                Path.Join(book, "CD1", "01.mp3"),
                Path.Join(book, "CD1", "02.mp3"),
                Path.Join(book, "CD2", "01.mp3"),
                Path.Join(book, "CD2", "02.mp3")
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                book,
                FileSystemPathSemantics.CurrentHostDefault);

            var group = Assert.Single(groups);
            Assert.Equal(4, group.Count);
        }

        [Fact]
        public void SelectRepresentative_PrefersLargestFileOverSortFirstFile()
        {
            var folder = @"D:\test\Jack of Shadows";
            var foreword = Path.Join(folder, "(Foreword by Joe Haldeman).mp3");
            var body = Path.Join(folder, "Chapter 01.mp3");
            var ordered = new List<string> { foreword, body };
            var lengths = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                [foreword] = 1_000,
                [body] = 900_000
            };

            var representative = UnmatchedScanProcessor.SelectRepresentative(
                ordered,
                lengths,
                embeddedTagsByFile: null);

            Assert.Equal(body, representative);
        }

        [Fact]
        public void SelectRepresentative_WithoutLengthsPrefersFirstTaggedFile()
        {
            var folder = @"D:\test\Jack of Shadows";
            var foreword = Path.Join(folder, "(Foreword by Joe Haldeman).mp3");
            var body = Path.Join(folder, "Chapter 01.mp3");
            var ordered = new List<string> { foreword, body };
            var tags = new Dictionary<string, PathParsedMetadata>(StringComparer.Ordinal)
            {
                [foreword] = new(),
                [body] = new() { Title = "Jack of Shadows" }
            };

            var representative = UnmatchedScanProcessor.SelectRepresentative(
                ordered,
                new Dictionary<string, long>(StringComparer.Ordinal),
                tags);

            Assert.Equal(body, representative);
        }

        [Fact]
        public void SelectRepresentative_EqualLengthsIsDeterministic()
        {
            var folder = @"D:\test\stable";
            var a = Path.Join(folder, "a.mp3");
            var b = Path.Join(folder, "b.mp3");
            var lengths = new Dictionary<string, long>(StringComparer.Ordinal)
            {
                [a] = 5_000,
                [b] = 5_000
            };

            var forward = UnmatchedScanProcessor.SelectRepresentative(
                new List<string> { a, b },
                lengths,
                embeddedTagsByFile: null);
            var reversed = UnmatchedScanProcessor.SelectRepresentative(
                new List<string> { b, a },
                lengths,
                embeddedTagsByFile: null);

            Assert.Equal(forward, reversed);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_UsesAuthorToKeepSameTitleSeparated()
        {
            var folder = @"D:\test\same-title";
            var fileA = Path.Join(folder, "Book A.m4b");
            var fileB = Path.Join(folder, "Book B.m4b");
            var files = new[] { fileA, fileB };

            var embeddedTags = new Dictionary<string, PathParsedMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [fileA] = new() { Title = "Shared Title", Author = "Roger Zelazny" },
                [fileB] = new() { Title = "Shared Title", Author = "SenLinYu" }
            };

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault,
                embeddedTags);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == fileA);
            Assert.Contains(groups, group => group.Single() == fileB);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_GroupsChapterFilesIndexedAsNumberOfTotal()
        {
            // A chapter-per-file rip that numbers its parts "N of M". The index carries its
            // own total, so it describes a set rather than distinct works, and every file
            // belongs to the one book the folder names.
            var folder = @"D:\test\A Princess of Mars";
            var files = Enumerable.Range(1, 4)
                .Select(n => Path.Join(folder, $"A Princess of Mars {n:000} of 004.mp3"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            var group = Assert.Single(groups);
            Assert.Equal(4, group.Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_GroupsBareNumberOfTotalFilenames()
        {
            // The same convention with no title in the filename at all. Stripping the index
            // empties the stem, which is what lets the folder-name fallback gather them.
            //
            // The totals deliberately disagree. A rip that was renamed while it was still
            // being produced carries a different M in each file, and that is the only shape
            // of this case that the strip order actually decides. When every file shares one
            // M, stripping the leading number first leaves the identical remainder "of 003"
            // in all of them, so they group by accident whether or not this fix is present
            // and the test proves nothing.
            var folder = @"D:\test\A Princess of Mars";
            var files = Enumerable.Range(1, 3)
                .Select(n => Path.Join(folder, $"{n:000} of {497 + n:000}.mp3"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            var group = Assert.Single(groups);
            Assert.Equal(3, group.Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_KeepsTitlesWhoseOwnWordsReadLikeAnIndex()
        {
            // "of" between two words is not an index, and a trailing number is not a total.
            // Two separate works in one author folder must stay separate.
            var folder = @"D:\test\Edgar Rice Burroughs";
            var princess = Path.Join(folder, "A Princess of Mars.mp3");
            var gods = Path.Join(folder, "The Gods of Mars 2.mp3");

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { princess, gods },
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == princess);
            Assert.Contains(groups, group => group.Single() == gods);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_KeepsSeriesFilesSpelledBookNumberOfTotalSeparate()
        {
            // A boxed set names every volume "Book N of M". Each file is a different work, so
            // the folder must stay at one item per book. Stripping the index here would also
            // cost them the embedded-tag rescue, which only runs when filename grouping
            // produced more than one group.
            var folder = @"D:\test\Barsoom";
            var files = Enumerable.Range(1, 3)
                .Select(n => Path.Join(folder, $"Barsoom Book {n} of 6.m4b"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(3, groups.Count);
            Assert.All(groups, group => Assert.Single(group));
        }

        [Fact]
        public void BuildGroupedFilesForFolder_KeepsSeriesFilesSpelledVolumeNumberOfTotalSeparate()
        {
            // The other spelling of the same convention, and the abbreviation beside it.
            var folder = @"D:\test\Anne of Green Gables";
            var volumeOne = Path.Join(folder, "Anne of Green Gables Volume 1 of 8.m4b");
            var volumeTwo = Path.Join(folder, "Anne of Green Gables Volume 2 of 8.m4b");
            var volumeThree = Path.Join(folder, "Anne of Green Gables Vol 3 of 8.m4b");

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { volumeOne, volumeTwo, volumeThree },
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(3, groups.Count);
            Assert.Contains(groups, group => group.Single() == volumeOne);
            Assert.Contains(groups, group => group.Single() == volumeTwo);
            Assert.Contains(groups, group => group.Single() == volumeThree);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_StillGroupsBareNumberOfTotalAfterTheSeriesWordNarrowing()
        {
            // The control for the two above. Narrowing the strip must not reach a chapter rip
            // that carries no series word, whether the filename is bare or titled. Both shapes
            // are seeded here so a narrowing that over-reaches fails this rather than only the
            // older cases.
            var bareFolder = @"D:\test\A Princess of Mars";
            var bare = Enumerable.Range(1, 3)
                .Select(n => Path.Join(bareFolder, $"{n:000} of {497 + n:000}.mp3"))
                .ToArray();

            var bareGroups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                bare,
                bareFolder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(3, Assert.Single(bareGroups).Count);

            var titledFolder = @"D:\test\The Wonderful Wizard of Oz";
            var titled = Enumerable.Range(1, 4)
                .Select(n => Path.Join(titledFolder, $"The Wonderful Wizard of Oz {n:000} of 004.mp3"))
                .ToArray();

            var titledGroups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                titled,
                titledFolder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(4, Assert.Single(titledGroups).Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_GroupsAChapterRipWhoseTitleMerelyEndsInBook()
        {
            // The narrowing keys on the whole word, so a title ending in "book" is not a series
            // marker and its chapter rip still collapses to one item.
            var folder = @"D:\test\The Storybook";
            var files = Enumerable.Range(1, 3)
                .Select(n => Path.Join(folder, $"The Storybook {n} of 30.mp3"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(3, Assert.Single(groups).Count);
        }

        [Fact]
        public void BuildGroupedFilesForFolder_KeepsSeriesFilesWithATwoDigitBookIndexSeparate()
        {
            // An index whose match could start at its second digit used to slip past the series
            // word: "1 of 20" read as an index after "Series Book 1", so both files collapsed to
            // the stem "Series Book 1".
            var folder = @"D:\test\Series";
            var eleventh = Path.Join(folder, "Series Book 11 of 20.m4b");
            var twelfth = Path.Join(folder, "Series Book 12 of 20.m4b");

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                new[] { eleventh, twelfth },
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(2, groups.Count);
            Assert.Contains(groups, group => group.Single() == eleventh);
            Assert.Contains(groups, group => group.Single() == twelfth);
        }

        [Theory]
        [InlineData("Rougon-Macquart Book {0} of 20", 11)]
        [InlineData("Rougon-Macquart Book {0:000} of 020", 11)]
        [InlineData("Barsoom Book {0:000} of 006", 1)]
        [InlineData("Rougon-Macquart Bk {0} of 20", 11)]
        [InlineData("Rougon-Macquart Vol {0} of 20", 11)]
        [InlineData("Rougon-Macquart Volume {0} of 20", 10)]
        [InlineData("Rougon-Macquart Vol {0} of 20", 2)]
        [InlineData("Rougon-Macquart Book{0}of20", 11)]
        [InlineData("Rougon-Macquart Vol. {0} of 20", 11)]
        [InlineData("Rougon-Macquart Book #{0} of 20", 11)]
        [InlineData("Rougon-Macquart Book    {0} of 20", 11)]
        public void BuildGroupedFilesForFolder_KeepsSeriesFilesSeparateWhateverTheIndexLooksLike(
            string nameFormat,
            int firstPosition)
        {
            // Three consecutive works of one series, with the index multi-digit, zero-padded,
            // abbreviated, punctuated or spaced out. The series word has to hold for every
            // shape, so the index is never read from inside the number or past a "." or "#".
            var folder = @"D:\test\Boxed Set";
            var files = Enumerable.Range(firstPosition, 3)
                .Select(n => Path.Join(
                    folder,
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, nameFormat, n) + ".m4b"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(3, groups.Count);
            Assert.All(groups, group => Assert.Single(group));
        }

        [Theory]
        [InlineData("A Princess of Mars {0:000} of 006", 1, 6)]
        [InlineData("A Princess of Mars {0:000} of 120", 10, 3)]
        [InlineData("The Wonderful Wizard of Oz - {0} of 24", 10, 3)]
        public void BuildGroupedFilesForFolder_StillGroupsChapterFilesWithAMultiDigitIndex(
            string nameFormat,
            int firstPosition,
            int count)
        {
            // The control for the series cases: anchoring the index at the start of its number
            // must not stop a chapter rip without a series word from collapsing to one item.
            var folder = @"D:\test\A Princess of Mars";
            var files = Enumerable.Range(firstPosition, count)
                .Select(n => Path.Join(
                    folder,
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, nameFormat, n) + ".mp3"))
                .ToArray();

            var groups = UnmatchedScanBackgroundService.BuildGroupedFilesForFolder(
                files,
                folder,
                FileSystemPathSemantics.CurrentHostDefault);

            Assert.Equal(count, Assert.Single(groups).Count);
        }
    }
}
