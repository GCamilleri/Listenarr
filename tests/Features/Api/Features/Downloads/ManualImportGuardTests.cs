/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Api.Features.Downloads;

[Trait("Name", "ManualImportGuardTests")]
[Trait("Category", "ManualImport")]
public class ManualImportGuardTests : BaseTests
{
    [Theory]
    // The book itself, in the shapes its files usually come in.
    [InlineData("The Final Empire", "/in/x/01.mp3", true)]
    [InlineData("Mistborn 1: The Final Empire (Unabridged)", "/in/x/01.mp3", true)]
    [InlineData("Final Empire", "/in/x/01.mp3", true)]
    [InlineData(null, "/in/Brandon Sanderson - The Final Empire (2006)/01.mp3", true)]
    [InlineData(null, "/in/The Final Empire/CD2/01.mp3", true)]
    [InlineData(null, "/in/The Final Empire - Part 02.mp3", true)]
    // Other books, including one that carries the same series and author.
    [InlineData("The Well of Ascension", "/in/x/01.mp3", false)]
    [InlineData("Mistborn: Secret History", "/in/x/01.mp3", false)]
    [InlineData("The Final Empire Companion", "/in/x/01.mp3", false)]
    [InlineData(null, "/in/downloads/01.mp3", false)]
    [InlineData(null, "/in/Brandon Sanderson/Mistborn 2.mp3", false)]
    public void BelongsToAudiobook_NeedsALabelThatNamesTheBook(
        string? album,
        string sourcePath,
        bool expected)
    {
        var book = new Audiobook
        {
            Title = "Mistborn: The Final Empire",
            Series = "Mistborn",
            Authors = ["Brandon Sanderson"]
        };

        Assert.Equal(
            expected,
            ManualImportMergeGuard.BelongsToAudiobook(
                book,
                new AudioMetadata { Album = album ?? string.Empty },
                sourcePath));
    }

    [Fact]
    public void BelongsToAudiobook_BookNamedAfterItsSeries_RejectsAnotherBookOfTheSeries()
    {
        var book = new Audiobook { Title = "Mistborn", Series = "Mistborn", Authors = ["Brandon Sanderson"] };

        Assert.True(ManualImportMergeGuard.BelongsToAudiobook(
            book, new AudioMetadata { Album = "Mistborn" }, "/in/x/01.mp3"));
        Assert.False(ManualImportMergeGuard.BelongsToAudiobook(
            book, new AudioMetadata { Album = "Mistborn: Secret History" }, "/in/x/01.mp3"));
    }

    [Fact]
    public void BelongsToAudiobook_SameAsin_IsEnough()
    {
        Assert.True(ManualImportMergeGuard.BelongsToAudiobook(
            new Audiobook { Title = "The Final Empire", Asin = "B002UZMRFC" },
            new AudioMetadata { Album = "Nebel der Zeit", Asin = "b002uzmrfc" },
            "/in/x/01.mp3"));
    }

    [Fact]
    public void SharedFolder_OnlyAStrictDescendantCounts()
    {
        var semantics = FileSystemPathSemantics.CurrentHostDefault;
        var folder = Path.GetFullPath(Path.Join(Path.GetTempPath(), "shared-folder"));

        Assert.True(ManualImportSharedFolderGuard.ContainsOtherAudiobookPaths(
            folder, [Path.Join(folder, "Other Book")], semantics));
        Assert.False(ManualImportSharedFolderGuard.ContainsOtherAudiobookPaths(
            folder, [folder, folder + " sibling", null], semantics));
    }
}
