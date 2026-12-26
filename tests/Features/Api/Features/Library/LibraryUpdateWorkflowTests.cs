/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using Listenarr.Application.Common.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Api.Features.Library;

[Trait("Name", "LibraryUpdateWorkflowTests")]
[Trait("Area", "LibraryApi")]
[Trait("Category", "LibraryController")]
public sealed class LibraryUpdateWorkflowTests : BaseTests
{
    [Theory]
    [InlineData("move_already_active")]
    [InlineData("move_recovery_required")]
    [InlineData("root_folder_relocation_active")]
    public async Task UpdateAsync_LegacyFilePathChange_BlockedDuringRecovery(string code)
    {
        const int id = 61;
        var book = new Audiobook { Id = id, Title = "Original", FilePath = "original.m4b" };
        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetForUpdateSnapshotAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(book);
        repository.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(book);
        var queue = new Mock<IMoveQueueService>(MockBehavior.Strict);
        queue.Setup(q => q.EnsureFilesystemMutationAllowedAsync(id, It.IsAny<CancellationToken>(), false))
            .ThrowsAsync(new Listenarr.Application.Common.Exceptions.ApplicationConflictException(code, "Path state is protected"));
        using var mutationCoordinator = new FilesystemMutationCoordinator();
        using var services = new ServiceCollection().AddSingleton(repository.Object)
            .AddSingleton(queue.Object).AddSingleton<IFilesystemMutationCoordinator>(mutationCoordinator)
            .BuildServiceProvider();
        using var coordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IAudiobookDestinationRewriteService>(), coordinator, Mock.Of<IFileSystemSemanticsResolver>(),
            CreateEmptyRootFolderService(), CreateEmptyAudiobookFileRepository(), new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = Assert.IsAssignableFrom<ObjectResult>(await workflow.UpdateAsync(id,
            new AudiobookUpdateRequest { FilePath = "replacement.m4b", Title = "Replacement" }));
        Assert.Equal(409, result.StatusCode);
        Assert.Equal("original.m4b", book.FilePath);
        Assert.Equal("Original", book.Title);
        repository.Verify(r => r.UpdateAsync(It.IsAny<Audiobook>()), Times.Never);
        queue.Verify(q => q.EnsureFilesystemMutationAllowedAsync(id, It.IsAny<CancellationToken>(), false), Times.Once);
    }

    [Theory]
    [InlineData(FileSystemCaseSensitivityMode.Sensitive, true)]
    [InlineData(FileSystemCaseSensitivityMode.Insensitive, false)]
    public async Task UpdateAsync_CaseOnlyDestinationEdit_UsesConfiguredRootMode(
        FileSystemCaseSensitivityMode mode, bool shouldRewrite)
    {
        var root = FileService.GetTempDirectory("destination-edit-case-mode");
        var source = Path.Join(root, "Book");
        var target = Path.Join(root, "book");
        const int id = 59;
        var before = new Audiobook { Id = id, Title = "Book", BasePath = source };
        var after = new Audiobook { Id = id, Title = "Book", BasePath = shouldRewrite ? target : source };
        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(r => r.GetForUpdateSnapshotAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(before);
        repository.Setup(r => r.GetByIdAsync(id)).ReturnsAsync(after);
        var roots = new Mock<IRootFolderService>();
        roots.Setup(r => r.GetAllAsync()).ReturnsAsync([new RootFolder { Id = 1, Path = root, CaseSensitivityMode = mode }]);
        var resolver = new Mock<IFileSystemSemanticsResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<FileSystemCaseSensitivityMode>(), It.IsAny<CancellationToken>()))
            .Returns<string, FileSystemCaseSensitivityMode, CancellationToken>((path, requested, _) =>
                ValueTask.FromResult(new FileSystemSemanticsResolution(
                    new FileSystemPathSemantics(FileSystemPathSemantics.CurrentHostDefault.Syntax,
                        requested == FileSystemCaseSensitivityMode.Sensitive
                            ? FileSystemCaseSensitivity.Sensitive : FileSystemCaseSensitivity.Insensitive),
                    PathIdentityState.Valid, path)));
        var rewrite = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        if (shouldRewrite)
            rewrite.Setup(r => r.RewriteDestinationAsync(id, target, source, It.IsAny<CancellationToken>(), true))
                .ReturnsAsync(new AudiobookDestinationRewriteResult(id, target, source));
        using var services = new ServiceCollection().AddSingleton(repository.Object).AddSingleton(roots.Object)
            .AddSingleton(Mock.Of<IMoveQueueService>()).BuildServiceProvider();
        using var coordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(services.GetRequiredService<IServiceScopeFactory>(),
            rewrite.Object, coordinator, resolver.Object,
            CreateEmptyRootFolderService(), CreateEmptyAudiobookFileRepository(), new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);
        Assert.IsType<OkObjectResult>(await workflow.UpdateAsync(id, new AudiobookUpdateRequest { BasePath = target }));
        rewrite.Verify(r => r.RewriteDestinationAsync(id, target, source, It.IsAny<CancellationToken>(), true),
            shouldRewrite ? Times.Once() : Times.Never());
    }

    private static IRootFolderService CreateEmptyRootFolderService()
    {
        var rootFolderService = new Mock<IRootFolderService>();
        rootFolderService.Setup(service => service.GetAllAsync()).ReturnsAsync([]);
        return rootFolderService.Object;
    }

    private static IAudiobookFileRepository CreateEmptyAudiobookFileRepository()
    {
        var fileRepository = new Mock<IAudiobookFileRepository>();
        fileRepository
            .Setup(repository => repository.GetByAudiobookIdAsync(
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return fileRepository.Object;
    }

    [WindowsFact]
    public async Task UpdateAsync_ForeignPersistedBasePathAlias_RoutesThroughAuthoritativeRewrite()
    {
        var id = 41;
        var nativeTarget = Path.Join(
            Path.GetPathRoot(Environment.CurrentDirectory)!,
            "listenarr-update-foreign-alias",
            Guid.NewGuid().ToString("N"));
        var foreignSource = TempFileService
            .GetWindowsRootRelativeForeignAlias(nativeTarget);
        var before = new Audiobook
        {
            Id = id,
            Title = "Book",
            BasePath = foreignSource
        };
        var after = new Audiobook
        {
            Id = id,
            Title = "Book",
            BasePath = nativeTarget
        };

        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        repository.Setup(candidate => candidate.GetByIdAsync(id))
            .ReturnsAsync(after);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        rewriteService
            .Setup(candidate => candidate.RewriteDestinationAsync(
                id,
                nativeTarget,
                foreignSource,
                It.IsAny<CancellationToken>(),
                true))
            .ReturnsAsync(new AudiobookDestinationRewriteResult(
                id,
                nativeTarget,
                foreignSource));

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IMoveQueueService>());
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            CreateEmptyRootFolderService(),
            CreateEmptyAudiobookFileRepository(),
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(
            id,
            new AudiobookUpdateRequest { BasePath = nativeTarget });

        Assert.IsType<OkObjectResult>(result);
        rewriteService.Verify(candidate => candidate.RewriteDestinationAsync(
            id,
            nativeTarget,
            foreignSource,
            It.IsAny<CancellationToken>(),
                true), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_DestinationOnlyRewrite_DoesNotIssueMetadataWrite()
    {
        var id = 42;
        var source = Path.Join(Path.GetTempPath(), $"listenarr-update-source-{Guid.NewGuid():N}");
        var target = Path.Join(Path.GetTempPath(), $"listenarr-update-target-{Guid.NewGuid():N}");
        var before = new Audiobook
        {
            Id = id,
            Title = "Book",
            BasePath = source,
            Explicit = true,
            Abridged = true,
            Monitored = false
        };
        var after = new Audiobook
        {
            Id = id,
            Title = "Book",
            BasePath = target,
            Explicit = true,
            Abridged = true,
            Monitored = false
        };

        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        repository.Setup(candidate => candidate.GetByIdAsync(id))
            .ReturnsAsync(after);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        rewriteService
            .Setup(candidate => candidate.RewriteDestinationAsync(
                id,
                target,
                source,
                It.IsAny<CancellationToken>(),
                true))
            .ReturnsAsync(new AudiobookDestinationRewriteResult(id, target, source));

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IMoveQueueService>());
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            CreateEmptyRootFolderService(),
            CreateEmptyAudiobookFileRepository(),
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(id, new AudiobookUpdateRequest { BasePath = target });

        Assert.IsType<OkObjectResult>(result);
        repository.Verify(candidate => candidate.UpdateAsync(It.IsAny<Audiobook>()), Times.Never);
        Assert.True(after.Explicit);
        Assert.True(after.Abridged);
        Assert.False(after.Monitored);
    }

    [Fact]
    public async Task UpdateAsync_CancelledAfterDestinationCommit_CompletesRequestedMetadataFinalization()
    {
        var id = 44;
        var source = Path.Join(Path.GetTempPath(), $"listenarr-update-source-{Guid.NewGuid():N}");
        var target = Path.Join(Path.GetTempPath(), $"listenarr-update-target-{Guid.NewGuid():N}");
        var before = new Audiobook
        {
            Id = id,
            Title = "Original",
            BasePath = source
        };
        var after = new Audiobook
        {
            Id = id,
            Title = "Original",
            BasePath = target
        };
        using var cancellation = new CancellationTokenSource();
        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        repository.Setup(candidate => candidate.GetByIdAsync(id))
            .ReturnsAsync(after);
        repository.Setup(candidate => candidate.UpdateAsync(after)).ReturnsAsync(true);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        rewriteService
            .Setup(candidate => candidate.RewriteDestinationAsync(
                id,
                target,
                source,
                It.IsAny<CancellationToken>(),
                true))
            .Returns(() =>
            {
                cancellation.Cancel();
                return Task.FromResult(
                    new AudiobookDestinationRewriteResult(id, target, source));
            });

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IMoveQueueService>());
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            CreateEmptyRootFolderService(),
            CreateEmptyAudiobookFileRepository(),
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(
            id,
            new AudiobookUpdateRequest
            {
                BasePath = target,
                Title = "Edited"
            },
            cancellation.Token);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("Edited", after.Title);
        repository.Verify(candidate => candidate.UpdateAsync(after), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_DestinationAndMetadataUpdate_PreservesOmittedBooleans()
    {
        var id = 43;
        var source = Path.Join(Path.GetTempPath(), $"listenarr-update-source-{Guid.NewGuid():N}");
        var target = Path.Join(Path.GetTempPath(), $"listenarr-update-target-{Guid.NewGuid():N}");
        var before = new Audiobook
        {
            Id = id,
            Title = "Original",
            BasePath = source,
            Explicit = true,
            Abridged = true,
            Monitored = false
        };
        var after = new Audiobook
        {
            Id = id,
            Title = "Original",
            BasePath = target,
            Explicit = true,
            Abridged = true,
            Monitored = false
        };

        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        repository.Setup(candidate => candidate.GetByIdAsync(id))
            .ReturnsAsync(after);
        repository.Setup(candidate => candidate.UpdateAsync(after)).ReturnsAsync(true);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        rewriteService
            .Setup(candidate => candidate.RewriteDestinationAsync(
                id,
                target,
                source,
                It.IsAny<CancellationToken>(),
                true))
            .ReturnsAsync(new AudiobookDestinationRewriteResult(id, target, source));

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IMoveQueueService>());
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            CreateEmptyRootFolderService(),
            CreateEmptyAudiobookFileRepository(),
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(
            id,
            new AudiobookUpdateRequest
            {
                BasePath = target,
                Title = "Edited"
            });

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("Edited", after.Title);
        Assert.True(after.Explicit);
        Assert.True(after.Abridged);
        Assert.False(after.Monitored);
        repository.Verify(candidate => candidate.UpdateAsync(after), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_BasePathEqualToConfiguredRoot_IsRejected()
    {
        var id = 45;
        var root = Path.Join(Path.GetTempPath(), $"listenarr-update-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var before = new Audiobook
        {
            Id = id,
            Title = "Book",
            BasePath = Path.Join(root, "Author", "Title")
        };

        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        var rootFolderService = new Mock<IRootFolderService>();
        rootFolderService.Setup(service => service.GetAllAsync()).ReturnsAsync(
            [new RootFolder { Id = 1, Name = "Library", Path = root }]);

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IMoveQueueService>());
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            rootFolderService.Object,
            CreateEmptyAudiobookFileRepository(),
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(
            id,
            new AudiobookUpdateRequest { BasePath = root });

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(
            "destination_base_path_is_root",
            System.Text.Json.JsonSerializer.Serialize(badRequest.Value),
            StringComparison.Ordinal);
        rewriteService.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, "destination_base_path_missing_files")]
    [InlineData(true, "move_already_active")]
    public async Task UpdateAsync_BasePathWithoutTheRegisteredFiles_IsRejected(
        bool moveIsRunning,
        string expectedCode)
    {
        var id = 46;
        var root = Path.Join(Path.GetTempPath(), $"listenarr-update-missing-{Guid.NewGuid():N}");
        var source = Path.Join(root, "Author", "Original");
        var target = Path.Join(root, "Author", "Empty Target");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var registeredFile = Path.Join(source, "book.m4b");
        await File.WriteAllTextAsync(registeredFile, "book");
        var before = new Audiobook
        {
            Id = id,
            Title = "Book",
            BasePath = source
        };

        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        var rootFolderService = new Mock<IRootFolderService>();
        rootFolderService.Setup(service => service.GetAllAsync()).ReturnsAsync(
            [new RootFolder { Id = 1, Name = "Library", Path = root }]);
        var fileRepository = new Mock<IAudiobookFileRepository>();
        fileRepository
            .Setup(candidate => candidate.GetByAudiobookIdAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AudiobookFile { Id = 1, AudiobookId = id, Path = registeredFile }]);

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        var moveQueue = new Mock<IMoveQueueService>();
        if (moveIsRunning)
        {
            moveQueue.Setup(queue => queue.EnsureFilesystemMutationAllowedAsync(
                    id,
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new ApplicationConflictException(expectedCode, "A move is running."));
        }
        services.AddSingleton(moveQueue.Object);
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            rootFolderService.Object,
            fileRepository.Object,
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(
            id,
            new AudiobookUpdateRequest { BasePath = target });

        var rejection = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(moveIsRunning ? 409 : 400, rejection.StatusCode);
        Assert.Contains(
            expectedCode,
            System.Text.Json.JsonSerializer.Serialize(rejection.Value),
            StringComparison.Ordinal);
        Assert.True(File.Exists(registeredFile));
        rewriteService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpdateAsync_BasePathWhereTheRegisteredFilesAlreadyAre_IsAllowed()
    {
        var id = 47;
        var root = Path.Join(Path.GetTempPath(), $"listenarr-update-present-{Guid.NewGuid():N}");
        var source = Path.Join(root, "Author", "Original");
        var target = Path.Join(root, "Author", "Populated Target");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(target);
        var registeredFile = Path.Join(source, "book.m4b");
        await File.WriteAllTextAsync(registeredFile, "book");
        await File.WriteAllTextAsync(Path.Join(target, "book.m4b"), "book");
        var before = new Audiobook { Id = id, Title = "Book", BasePath = source };
        var after = new Audiobook { Id = id, Title = "Book", BasePath = target };

        var repository = new Mock<IAudiobookRepository>(MockBehavior.Strict);
        repository.Setup(candidate => candidate.GetForUpdateSnapshotAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(before);
        repository.Setup(candidate => candidate.GetByIdAsync(id)).ReturnsAsync(after);
        var rewriteService = new Mock<IAudiobookDestinationRewriteService>(MockBehavior.Strict);
        rewriteService
            .Setup(candidate => candidate.RewriteDestinationAsync(
                id,
                target,
                source,
                It.IsAny<CancellationToken>(),
                true))
            .ReturnsAsync(new AudiobookDestinationRewriteResult(id, target, source));
        var rootFolderService = new Mock<IRootFolderService>();
        rootFolderService.Setup(service => service.GetAllAsync()).ReturnsAsync(
            [new RootFolder { Id = 1, Name = "Library", Path = root }]);
        var fileRepository = new Mock<IAudiobookFileRepository>();
        fileRepository
            .Setup(candidate => candidate.GetByAudiobookIdAsync(
                id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new AudiobookFile { Id = 1, AudiobookId = id, Path = registeredFile }]);

        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(Mock.Of<IMoveQueueService>());
        using var provider = services.BuildServiceProvider();
        using var operationCoordinator = new AudiobookOperationCoordinator();
        var workflow = new LibraryUpdateWorkflow(
            provider.GetRequiredService<IServiceScopeFactory>(),
            rewriteService.Object,
            operationCoordinator,
            new FileSystemSemanticsResolver(),
            rootFolderService.Object,
            fileRepository.Object,
            new LocalFileSystem(),
            NullLogger<LibraryUpdateWorkflow>.Instance);

        var result = await workflow.UpdateAsync(
            id,
            new AudiobookUpdateRequest { BasePath = target });

        Assert.IsType<OkObjectResult>(result);
        rewriteService.Verify(candidate => candidate.RewriteDestinationAsync(
            id,
            target,
            source,
            It.IsAny<CancellationToken>(),
            true), Times.Once);
    }
}
