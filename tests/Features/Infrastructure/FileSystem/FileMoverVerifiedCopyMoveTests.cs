using Listenarr.Tests.Builders;
using Listenarr.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.FileSystem;

/// <summary>
/// Covers the organize move used on FUSE storage such as unRAID user shares. The storage is
/// simulated through the FUSE probe unless LISTENARR_TEST_FUSE_PATH names a directory on a
/// real FUSE mount, in which case the native test runs there too.
/// </summary>
[Trait("Name", "FileMoverVerifiedCopyMoveTests")]
[Trait("Category", "Infrastructure")]
public sealed class FileMoverVerifiedCopyMoveTests : BaseTests
{
    private const string FusePathVariable = "LISTENARR_TEST_FUSE_PATH";
    private const string Content = "verified-organize-audio";

    [Theory]
    [InlineData(0x65735546u, true)]
    [InlineData(0xff534d42u, false)]
    [InlineData(0x6969u, false)]
    [InlineData(0xef53u, false)]
    [InlineData(0x58465342u, false)]
    public void FuseIsRecognisedByFileSystemType(uint type, bool expected) =>
        Assert.Equal(expected, LinuxFuseFileSystem.IsFuseType(type));

    [Fact]
    public async Task Move_PublishesVerifiedCopyAndDeletesSource()
    {
        var scenario = await CreateScenarioAsync();

        Assert.True(await MoveAsync(CreateMover(), scenario));

        Assert.False(File.Exists(scenario.Source));
        Assert.Equal(Content, await File.ReadAllTextAsync(scenario.Destination));
        var journal = await GetJournalAsync(scenario.OperationId);
        Assert.Equal(FileMutationJournalState.Completed, journal.State);
        Assert.Equal(FileMutationProtocol.VerifiedCopy, journal.ProtocolVersion);
        Assert.Equal(64, journal.SourceSha256!.Length);
        Assert.Equal(1, FileCount(scenario));
    }

    [Fact]
    public async Task Move_PreservesTheModificationTime()
    {
        var scenario = await CreateScenarioAsync();
        var modified = new DateTime(2020, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(scenario.Source, modified);

        Assert.True(await MoveAsync(CreateMover(), scenario));

        Assert.Equal(modified, File.GetLastWriteTimeUtc(scenario.Destination));
    }

    [Fact]
    public async Task Move_NeverReplacesAnExistingDestination()
    {
        var scenario = await CreateScenarioAsync();
        await File.WriteAllTextAsync(scenario.Destination, "theirs");

        Assert.False(await MoveAsync(CreateMover(), scenario));

        Assert.Equal("theirs", await File.ReadAllTextAsync(scenario.Destination));
        Assert.Equal(Content, await File.ReadAllTextAsync(scenario.Source));
    }

    [Fact]
    public async Task Move_SourceChangedDuringCopy_KeepsSourceAndRemovesCopy()
    {
        var scenario = await CreateScenarioAsync();
        const string edited = "edited while copying, and longer";
        var mover = CreateMover(afterPublished: () =>
            File.WriteAllTextAsync(scenario.Source, edited));

        await Assert.ThrowsAsync<IOException>(() => MoveAsync(mover, scenario));

        // Windows refuses the edit while the source is held open, which also aborts the move.
        Assert.Equal(
            OperatingSystem.IsWindows() ? Content : edited,
            await File.ReadAllTextAsync(scenario.Source));
        Assert.False(File.Exists(scenario.Destination));
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Theory]
    [InlineData(RootFolderStorageState.Changed, RootFolderStorageReason.IdentityMismatch, true, true)]
    [InlineData(RootFolderStorageState.Changed, RootFolderStorageReason.IdentityMismatch, false, false)]
    [InlineData(RootFolderStorageState.Limited, RootFolderStorageReason.ReadOnlyFilesystem, true, false)]
    [InlineData(RootFolderStorageState.Missing, RootFolderStorageReason.PathMissing, true, false)]
    [InlineData(
        RootFolderStorageState.Changed,
        RootFolderStorageReason.FilesystemSemanticsChanged,
        true,
        false)]
    public async Task Move_IgnoresOnlyABareIdentityMismatchOnAFuseRoot(
        RootFolderStorageState state,
        RootFolderStorageReason reason,
        bool isFuse,
        bool expected)
    {
        var scenario = await CreateScenarioAsync();
        var health = new Mock<IRootFolderStorageHealthResolver>();
        health
            .Setup(resolver => resolver.ResolveAsync(
                It.IsAny<RootFolder>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RootFolderStorageObservation(
                state,
                reason,
                "blocked",
                CanConfirmCurrentFolder: false,
                CanChangePath: true,
                CanMutateFilesystem: false,
                ConfirmationToken: null));

        Assert.Equal(
            expected,
            await MoveAsync(CreateMover(isFuse: isFuse, health: health.Object), scenario));

        Assert.Equal(!expected, File.Exists(scenario.Source));
        Assert.Equal(expected, File.Exists(scenario.Destination));
    }

    [Fact]
    public async Task Commit_AcceptsMoveAndRecordsNewFileIdentity()
    {
        var scenario = await CreateScenarioAsync();
        Assert.True(await MoveAsync(CreateMover(), scenario));

        await CommitAsync(scenario, scenario.OperationId);

        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
        await using var db = await CreateDbAsync();
        Assert.False(string.IsNullOrWhiteSpace(
            (await db.AudiobookFiles.SingleAsync(file => file.Id == scenario.FileId))
                .PhysicalObjectIdentity));
    }

    [Fact]
    public async Task Commit_AcceptsAMoveThatWasRolledBack()
    {
        var scenario = await CreateScenarioAsync();
        var rollbackId = Guid.NewGuid();
        var mover = CreateMover();
        Assert.True(await MoveAsync(mover, scenario));
        Assert.True(await mover.MoveFileByVerifiedCopyAsync(
            scenario.Destination,
            scenario.Source,
            rollbackId,
            scenario.AudiobookId,
            scenario.FileId));

        await CommitAsync(scenario, scenario.OperationId, rollbackId);

        Assert.Equal(Content, await File.ReadAllTextAsync(scenario.Source));
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(rollbackId)).State);
    }

    [Fact]
    public async Task Commit_RejectsAMissingDestination()
    {
        var scenario = await CreateScenarioAsync();
        Assert.True(await MoveAsync(CreateMover(), scenario));
        File.Delete(scenario.Destination);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            CommitAsync(scenario, scenario.OperationId));

        Assert.Equal(
            FileMutationJournalState.Completed,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Fact]
    public async Task Recovery_AfterSourceDeleted_UpdatesTrackedPath()
    {
        var scenario = await CreateScenarioAsync();
        var mover = CreateMover(afterSourceDeleted: () =>
            throw new IOException("Injected crash after source deletion."));
        await Assert.ThrowsAsync<IOException>(() => MoveAsync(mover, scenario));
        await AssertTrackedPathAsync(scenario, scenario.Source);

        await RecoverAsync();

        await AssertTrackedPathAsync(scenario, scenario.Destination);
        Assert.Equal(Content, await File.ReadAllTextAsync(scenario.Destination));
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("verified-org", false)]
    [InlineData(Content, false)]
    [InlineData("something else", true)]
    public async Task Recovery_InterruptedCopy_KeepsSourceAndDeletesOnlyRedundantBytes(
        string leftover,
        bool leftoverSurvives)
    {
        var scenario = await CreateScenarioAsync();
        await AddJournalAsync(
            scenario,
            FileMutationProtocol.VerifiedCopy,
            FileMutationJournalState.TargetIdentityPersisted);
        await File.WriteAllTextAsync(scenario.Destination, leftover);

        await RecoverAsync();

        Assert.Equal(Content, await File.ReadAllTextAsync(scenario.Source));
        Assert.Equal(leftoverSurvives, File.Exists(scenario.Destination));
        await AssertTrackedPathAsync(scenario, scenario.Source);
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Fact]
    public async Task Recovery_ShareNotMounted_StaysPendingWithoutFailingStartup()
    {
        var scenario = await CreateScenarioAsync();
        Assert.True(await MoveAsync(CreateMover(), scenario));
        Directory.Delete(scenario.Root, recursive: true);

        await RecoverAsync();

        await AssertTrackedPathAsync(scenario, scenario.Source);
        Assert.Equal(
            FileMutationJournalState.Completed,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Fact]
    public async Task Recovery_FileStrandedByEarlierRelease_UpdatesTrackedPath()
    {
        var scenario = await CreateScenarioAsync();
        await AddJournalAsync(
            scenario,
            FileMutationProtocol.Current,
            FileMutationJournalState.NeedsAttention);
        File.Move(scenario.Source, scenario.Destination);

        await RecoverAsync();

        await AssertTrackedPathAsync(scenario, scenario.Destination);
    }

    [Fact]
    public async Task Recovery_EarlierReleaseThatMovedNothing_ClosesJournal()
    {
        var scenario = await CreateScenarioAsync();
        await AddJournalAsync(
            scenario,
            FileMutationProtocol.Current,
            FileMutationJournalState.NeedsAttention);

        await RecoverAsync();

        await AssertTrackedPathAsync(scenario, scenario.Source);
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Recovery_EarlierReleaseThatIsAmbiguousOrNotFuse_StillNeedsRepair(
        bool isFuse,
        bool bothExist)
    {
        var scenario = await CreateScenarioAsync();
        await AddJournalAsync(
            scenario,
            FileMutationProtocol.Current,
            FileMutationJournalState.NeedsAttention);
        if (bothExist)
        {
            File.Copy(scenario.Source, scenario.Destination);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => RecoverAsync(isFuse));

        Assert.Equal(
            FileMutationJournalState.NeedsAttention,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [FuseMountFact]
    public async Task NativeFuseMount_NoReplaceRenameMovesNothingAndVerifiedCopySucceeds()
    {
        var mount = Environment.GetEnvironmentVariable(FusePathVariable)!;
        var scenario = await CreateScenarioAsync(
            Path.Join(mount, $"listenarr-{Guid.NewGuid():N}"));
        Assert.True(LinuxFuseFileSystem.Contains(scenario.Source));
        using (var sourceParent = PinnedDirectoryCreation.OpenPinnedHierarchyNoFollow(
            Path.GetDirectoryName(scenario.Source)!, createMissing: false))
        using (var destinationParent = PinnedDirectoryCreation.OpenPinnedHierarchyNoFollow(
            Path.GetDirectoryName(scenario.Destination)!, createMissing: false))
        using (var entry = sourceParent.OpenExistingFile(
            Path.GetFileName(scenario.Source), requireDeleteAccess: true))
        {
            var attempt = entry.TryMoveToNoReplace(
                destinationParent,
                Path.GetFileName(scenario.Destination));
            Assert.False(attempt.Published);
        }
        Assert.True(File.Exists(scenario.Source));
        Assert.False(File.Exists(scenario.Destination));

        var mover = CreateMover(
            isFuse: null,
            health: _provider.GetRequiredService<IRootFolderStorageHealthResolver>());
        Assert.True(mover.RequiresVerifiedCopyMove(scenario.Source, scenario.Destination));
        Assert.True(await MoveAsync(mover, scenario));

        Assert.False(File.Exists(scenario.Source));
        Assert.Equal(Content, await File.ReadAllTextAsync(scenario.Destination));
        Directory.Delete(scenario.Root, recursive: true);
    }

    private FileMover CreateMover(
        bool? isFuse = true,
        Func<Task>? afterPublished = null,
        Func<Task>? afterSourceDeleted = null,
        IRootFolderStorageHealthResolver? health = null) =>
        new(
            NullLogger<FileMover>.Instance,
            dbContextFactory: _provider
                .GetRequiredService<IDbContextFactory<ListenArrDbContext>>(),
            timeProvider: TimeProvider.System,
            rootFolderRepository: health == null
                ? null
                : _provider.GetRequiredService<IRootFolderRepository>(),
            rootFolderStorageHealthResolver: health)
        {
            FuseProbe = isFuse.HasValue ? _ => isFuse.Value : LinuxFuseFileSystem.Contains,
            FileMoveLockDirectoryForTest = FileService.GetTempDirectory("verified-copy-locks"),
            AfterVerifiedCopyPublishedForTestAsync = afterPublished,
            AfterVerifiedCopySourceDeletedForTestAsync = afterSourceDeleted
        };

    private static Task<bool> MoveAsync(FileMover mover, Scenario scenario) =>
        mover.MoveFileByVerifiedCopyAsync(
            scenario.Source,
            scenario.Destination,
            scenario.OperationId,
            scenario.AudiobookId,
            scenario.FileId);

    private Task RecoverAsync(bool isFuse = true) =>
        new FileRenameRecoveryReconciler(
            _provider.GetRequiredService<IDbContextFactory<ListenArrDbContext>>(),
            _provider.GetRequiredService<IFileMover>(),
            _provider.GetRequiredService<IAudiobookFilePathIdentityResolver>(),
            _provider.GetRequiredService<IFileSystemSemanticsResolver>(),
            TimeProvider.System,
            NullLogger<FileRenameRecoveryReconciler>.Instance)
        {
            FuseProbe = _ => isFuse
        }.ReconcileAsync();

    private async Task CommitAsync(Scenario scenario, params Guid[] operationIds)
    {
        await using var db = await CreateDbAsync();
        await new FileRenameCommitStore(db, TimeProvider.System)
            .CommitOwnerMetadataAsync(scenario.AudiobookId, operationIds);
    }

    private Task<ListenArrDbContext> CreateDbAsync() =>
        _provider.GetRequiredService<IDbContextFactory<ListenArrDbContext>>()
            .CreateDbContextAsync();

    private async Task<FileMutationJournal> GetJournalAsync(Guid operationId)
    {
        await using var db = await CreateDbAsync();
        return await db.FileMutationJournals
            .AsNoTracking()
            .SingleAsync(journal => journal.OperationId == operationId);
    }

    private async Task AssertTrackedPathAsync(Scenario scenario, string expected)
    {
        await using var db = await CreateDbAsync();
        var file = await db.AudiobookFiles
            .AsNoTracking()
            .SingleAsync(candidate => candidate.Id == scenario.FileId);
        Assert.Equal(expected, file.Path);
    }

    private async Task AddJournalAsync(
        Scenario scenario,
        int protocolVersion,
        FileMutationJournalState state)
    {
        await using var db = await CreateDbAsync();
        db.FileMutationJournals.Add(new FileMutationJournal
        {
            OperationId = scenario.OperationId,
            ProtocolVersion = protocolVersion,
            Action = FileAction.Move,
            SourcePath = scenario.Source,
            DestinationPath = scenario.Destination,
            SourceParentDirectoryObjectIdentity = "stale",
            DestinationParentDirectoryObjectIdentity = "stale",
            SourcePhysicalObjectIdentity = "stale",
            SourceLength = Content.Length,
            State = state,
            AudiobookId = scenario.AudiobookId,
            AudiobookFileId = scenario.FileId
        });
        await db.SaveChangesAsync();
    }

    private static int FileCount(Scenario scenario) =>
        Directory.EnumerateFiles(scenario.Root, "*", SearchOption.AllDirectories).Count();

    private async Task<Scenario> CreateScenarioAsync(string? directory = null)
    {
        var root = directory ?? FileService.GetTempDirectory("verified-copy-move");
        var sourceDirectory = Path.Join(root, "Old Folder");
        var destinationDirectory = Path.Join(root, "New Folder");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(destinationDirectory);
        await AddAuthorizedRootAsync(root);
        var source = Path.Join(sourceDirectory, "Source.m4b");
        await File.WriteAllTextAsync(source, Content);

        var audiobook = new AudiobookBuilder()
            .WithTitle("Verified Copy Book")
            .WithBasePath(sourceDirectory)
            .WithFilePath(source)
            .Build();
        var identity = await _provider
            .GetRequiredService<IAudiobookFilePathIdentityResolver>()
            .ResolveAsync(audiobook, source);
        var file = AudiobookFile.CreateUnresolved(source);
        file.ApplyPathIdentity(source, identity);
        audiobook.Files = [file];
        var persisted = await _audiobookRepository.AddAsync(audiobook);
        return new Scenario(
            persisted.Id,
            Assert.Single(persisted.Files!).Id,
            root,
            source,
            Path.Join(destinationDirectory, "Renamed.m4b"),
            Guid.NewGuid());
    }

    private sealed record Scenario(
        int AudiobookId,
        int FileId,
        string Root,
        string Source,
        string Destination,
        Guid OperationId);

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class FuseMountFactAttribute : FactAttribute
    {
        public FuseMountFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(FusePathVariable)))
            {
                Skip = $"Set {FusePathVariable} to a writable directory on a FUSE mount to run this test.";
            }
        }
    }
}
