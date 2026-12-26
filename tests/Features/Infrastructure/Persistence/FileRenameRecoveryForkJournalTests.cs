using System.Security.Cryptography;
using System.Text;
using Listenarr.Tests.Builders;
using Listenarr.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listenarr.Tests.Features.Infrastructure.Persistence;

/// <summary>
/// Covers organize journals that the fork's 1.4.x releases left behind on FUSE storage such as
/// unRAID user shares.
/// </summary>
[Trait("Name", "FileRenameRecoveryForkJournalTests")]
[Trait("Category", "Infrastructure")]
public sealed class FileRenameRecoveryForkJournalTests : BaseTests
{
    private const string Content = "verified-organize-audio";

    [Theory]
    [InlineData(0x65735546u, true)]
    [InlineData(0xff534d42u, false)]
    [InlineData(0x6969u, false)]
    [InlineData(0xef53u, false)]
    [InlineData(0x58465342u, false)]
    public void FuseIsRecognisedByFileSystemType(uint type, bool expected) =>
        Assert.Equal(expected, LinuxFuseFileSystem.IsFuseType(type));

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
            contentProof: true,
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
    public async Task Recovery_AfterSourceDeleted_UpdatesTrackedPath()
    {
        var scenario = await CreateScenarioAsync();
        await AddJournalAsync(
            scenario,
            contentProof: true,
            FileMutationJournalState.Completed);
        File.Move(scenario.Source, scenario.Destination);

        await RecoverAsync();

        await AssertTrackedPathAsync(scenario, scenario.Destination);
        Assert.Equal(
            FileMutationJournalState.OwnerMetadataReconciled,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    [Fact]
    public async Task Recovery_ShareNotMounted_StaysPendingWithoutFailingStartup()
    {
        var scenario = await CreateScenarioAsync();
        await AddJournalAsync(
            scenario,
            contentProof: true,
            FileMutationJournalState.Completed);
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
            contentProof: false,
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
            contentProof: false,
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
            contentProof: false,
            FileMutationJournalState.NeedsAttention);
        if (bothExist)
        {
            File.Copy(scenario.Source, scenario.Destination);
        }

        await RecoverAsync(isFuse);

        Assert.Equal(
            FileMutationJournalState.NeedsAttention,
            (await GetJournalAsync(scenario.OperationId)).State);
    }

    private Task RecoverAsync(bool isFuse = true) =>
        new FileRenameRecoveryReconciler(
            _provider.GetRequiredService<IDbContextFactory<ListenArrDbContext>>(),
            _provider.GetRequiredService<IAudiobookFilePathIdentityResolver>(),
            _provider.GetRequiredService<IFileSystemSemanticsResolver>(),
            TimeProvider.System,
            NullLogger<FileRenameRecoveryReconciler>.Instance)
        {
            FuseProbe = _ => isFuse
        }.ReconcileAsync();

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
        bool contentProof,
        FileMutationJournalState state)
    {
        await using var db = await CreateDbAsync();
        db.FileMutationJournals.Add(new FileMutationJournal
        {
            OperationId = scenario.OperationId,
            ProtocolVersion = contentProof
                ? 3
                : FileMutationProtocol.ParentGenerationMarkerlessDatabaseState,
            Action = FileAction.Move,
            SourcePath = scenario.Source,
            DestinationPath = scenario.Destination,
            SourceParentDirectoryObjectIdentity = "stale",
            DestinationParentDirectoryObjectIdentity = "stale",
            SourcePhysicalObjectIdentity = contentProof
                ? FileMutationProtocol.ForkContentProofIdentity
                : "stale",
            SourceSha256 = contentProof
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Content)))
                : null,
            SourceLength = Content.Length,
            State = state,
            AudiobookId = scenario.AudiobookId,
            AudiobookFileId = scenario.FileId
        });
        await db.SaveChangesAsync();
    }

    private async Task<Scenario> CreateScenarioAsync()
    {
        var root = FileService.GetTempDirectory("verified-copy-move");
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
}
