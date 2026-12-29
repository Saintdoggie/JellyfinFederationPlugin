using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Covers "download to server": the synchronous validation StartDownload performs
/// before handing off to a background job (item exists, is actually federated, has
/// a resolvable source, isn't already downloading). The background fetch-and-save
/// itself is not exercised here - it's a real network+disk operation better suited
/// to the same live-server verification the rest of this plugin's streaming path
/// gets, not a unit test.
/// </summary>
[Collection("PluginInstance")]
public class FederationDownloadServiceTests : IDisposable
{
    private readonly RealPluginInstance _plugin;
    private readonly Mock<ILibraryManager> _libraryManager;
    private readonly FederationLibraryManager _federationManager;
    private readonly FederationItemCache _cache;
    private readonly Mock<IRemoteServerClientFactory> _clientFactory;
    private readonly ExternalCatalogRegistry _externalCatalogs;
    private readonly FederationDownloadService _service;

    public FederationDownloadServiceTests()
    {
        _plugin = new RealPluginInstance();
        _plugin.Configuration.PreferHigherQualityRemotes = true;
        _plugin.Configuration.EnableQualityReplacementActions = true;

        _libraryManager = new Mock<ILibraryManager>();
        _clientFactory = new Mock<IRemoteServerClientFactory>();
        _cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var bandwidthMonitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _clientFactory.Object);
        _federationManager = new FederationLibraryManager(_libraryManager.Object, NullLogger<FederationLibraryManager>.Instance, _clientFactory.Object, _cache, bandwidthMonitor, Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());

        _externalCatalogs = new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>());
        _service = new FederationDownloadService(_libraryManager.Object, _federationManager, _clientFactory.Object, _externalCatalogs, NullLogger<FederationDownloadService>.Instance);
    }

    public void Dispose() => _plugin.Dispose();

    [Fact]
    public void AvailableSpaceUsesDestinationBeforePartialFileExists()
    {
        var directory = Path.GetFullPath(Path.GetTempPath());
        var volume = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(directory)! : directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".partial");
        var available = _service.FreeSpaceProvider(path);
        Assert.NotNull(available);
        Assert.InRange(available.Value, 0, volume.TotalSize);
        if (volume.AvailableFreeSpace > 1024 * 1024)
            Assert.True(available.Value > 0);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void StartDownload_InvalidItemId_Fails()
    {
        var (success, message, operationId) = _service.StartDownload("not-a-guid");

        Assert.False(success);
        Assert.Contains("Invalid item id", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartDownload_ItemNotFound_Fails()
    {
        var itemId = Guid.NewGuid();
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns((MediaBrowser.Controller.Entities.BaseItem?)null);

        var (success, message, operationId) = _service.StartDownload(itemId.ToString());

        Assert.False(success);
        Assert.Contains("not found", message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartDownload_ItemNotFederated_Fails()
    {
        var itemId = Guid.NewGuid();
        var item = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string>() };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);

        var (success, message, operationId) = _service.StartDownload(itemId.ToString());

        Assert.False(success);
        Assert.Contains("friend's server", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartDownload_FederatedButNotInCache_Fails()
    {
        var itemId = Guid.NewGuid();
        var item = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = "Movies/raw/server-1/" + Guid.NewGuid() } };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);

        var (success, message, operationId) = _service.StartDownload(itemId.ToString());

        Assert.False(success);
        Assert.Contains("source server", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartDownload_ValidFederatedItem_StartsTrackingAndReturnsOperationId()
    {
        var itemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        var item = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key } };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);

        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Some Movie", Container = "mkv" }, 0, "Movie");

        var (success, message, operationId) = _service.StartDownload(itemId.ToString());

        Assert.True(success, message);
        Assert.NotNull(operationId);
        var progress = DownloadProgressTracker.Get(operationId!);
        Assert.NotNull(progress);
        Assert.Equal("Some Movie", progress!.ItemName);
    }

    [Fact]
    public void StartDownload_AlreadyDownloading_Fails()
    {
        var itemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        var item = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key } };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);

        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Some Other Movie", Container = "mkv" }, 0, "Movie");

        DownloadProgressTracker.Start(Guid.NewGuid().ToString(), itemId.ToString(), "Some Other Movie");

        var (success, message, operationId) = _service.StartDownload(itemId.ToString());

        Assert.False(success);
        Assert.Contains("Already downloading", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void CancelDownload_UnknownOperation_Fails()
    {
        var (success, message) = _service.CancelDownload(Guid.NewGuid().ToString());

        Assert.False(success);
        Assert.Contains("not found", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CancelDownload_KnownOperation_Succeeds()
    {
        var itemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        var item = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key } };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);

        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Cancel Me", Container = "mkv" }, 0, "Movie");

        var (started, startMessage, operationId) = _service.StartDownload(itemId.ToString());
        Assert.True(started, startMessage);

        // The background task may already have finished (no HttpClient set up
        // for "server-1", so it fails fast) by the time this runs - cancelling
        // a still-running download and cancelling one that just finished are
        // both a success from the caller's point of view, just worded
        // differently, so only the outcome is asserted here.
        var (success, message) = _service.CancelDownload(operationId!);
        Assert.True(success, message);
    }

    [Fact]
    public void GetDownloadUrl_ControllerResolvesUserFromSession_NotQueryString()
    {
        var method = typeof(FederationController).GetMethod(nameof(FederationController.GetDownloadUrl));
        Assert.NotNull(method);
        var parameters = method!.GetParameters();
        Assert.Single(parameters);
        Assert.Equal("localItemId", parameters[0].Name);
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
        var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.True(string.IsNullOrEmpty(authorize!.Policy));
    }

    [Fact]
    public void StartQualityReplace_InvalidItemId_Fails()
    {
        var (success, message, operationId) = _service.StartQualityReplace("not-a-guid", "server-1", "remote-1", "Movie");

        Assert.False(success);
        Assert.Contains("Invalid item id", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartQualityReplace_ItemNotFound_Fails()
    {
        var itemId = Guid.NewGuid();
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns((MediaBrowser.Controller.Entities.BaseItem?)null);

        var (success, message, operationId) = _service.StartQualityReplace(itemId.ToString(), "server-1", "remote-1", "Movie");

        Assert.False(success);
        Assert.Contains("not found", message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartQualityReplace_ServerNotFound_Fails()
    {
        var itemId = Guid.NewGuid();
        var item = new Movie { Id = itemId, Path = "/media/Movie.mkv" };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);

        var (success, message, operationId) = _service.StartQualityReplace(itemId.ToString(), "no-such-server", "remote-1", "Movie");

        Assert.False(success);
        Assert.Contains("Server not found", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartQualityReplace_DownloadsDisabledForServer_Fails()
    {
        var itemId = Guid.NewGuid();
        var item = new Movie { Id = itemId, Path = "/media/Movie.mkv" };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "server-1",
            Name = "Friend",
            Url = "http://friend.example:8096",
            Enabled = true,
            AllowDownloads = false
        });

        var (success, message, operationId) = _service.StartQualityReplace(itemId.ToString(), "server-1", "remote-1", "Movie");

        Assert.False(success);
        Assert.Contains("disabled", message);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartQualityReplace_ReplacementActionsDisabled_FailsClosed()
    {
        _plugin.Configuration.EnableQualityReplacementActions = false;
        var itemId = Guid.NewGuid();
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(new Movie { Id = itemId, Path = "/media/Movie.mkv" });

        var (success, message, operationId) = _service.StartQualityReplace(itemId.ToString(), "server-1", "remote-1", "Movie");

        Assert.False(success);
        Assert.Contains("not enabled", message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(operationId);
    }

    [Fact]
    public void StartQualityReplace_FederatedOldItem_FailsClosed()
    {
        var itemId = Guid.NewGuid();
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(new Movie
        {
            Id = itemId,
            Path = "/media/Movie.mkv",
            ProviderIds = new Dictionary<string, string> { ["FederationKey"] = "not-local" }
        });

        var (success, message, operationId) = _service.StartQualityReplace(itemId.ToString(), "server-1", "remote-1", "Movie");

        Assert.False(success);
        Assert.Contains("no longer a local", message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(operationId);
    }

    [Fact]
    public void ValidateCompletedDownload_RejectsTinyAndHtmlFiles_ButAcceptsMediaSizedBinary()
    {
        var root = Path.Combine(Path.GetTempPath(), "federation-download-validation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var tiny = Path.Combine(root, "tiny.mkv");
            File.WriteAllBytes(tiny, new byte[16]);
            Assert.False(FederationDownloadService.ValidateCompletedDownload(tiny));

            var html = Path.Combine(root, "error.mkv");
            File.WriteAllText(html, "<!doctype html>" + new string('x', 2048));
            Assert.False(FederationDownloadService.ValidateCompletedDownload(html));

            var media = Path.Combine(root, "movie.mkv");
            var bytes = new byte[4096];
            bytes[0] = 0x1A;
            bytes[1] = 0x45;
            bytes[2] = 0xDF;
            bytes[3] = 0xA3;
            File.WriteAllBytes(media, bytes);
            Assert.True(FederationDownloadService.ValidateCompletedDownload(media));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MarkExternalDownload_PreservesExistingQueryAndDeclaresBulkIntent()
    {
        var marked = FederationDownloadService.MarkExternalDownload(
            "https://companion.example/plex/peer/library/parts/7/file.mkv?X-Plex-Token=relay",
            bulk: true);

        Assert.Contains("X-Plex-Token=relay&", marked, StringComparison.Ordinal);
        Assert.Contains("federationDownload=true", marked, StringComparison.Ordinal);
        Assert.Contains("federationBulk=true", marked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MappedDownload_StampsScannedCopy_SoPeerCannotSeeIt()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "server-1",
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "federation-secret",
            Enabled = true
        });

        var virtualItemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        var virtualItem = new Movie
        {
            Id = virtualItemId,
            ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key }
        };
        _libraryManager.Setup(l => l.GetItemById(virtualItemId)).Returns(virtualItem);
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads" }
        });
        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Friend Movie", Container = "mkv" }, 0, "Movie");

        var scanned = new Movie { Id = Guid.NewGuid(), Name = "Friend Movie" };
        _libraryManager.Setup(l => l.FindByPath(It.IsAny<string>(), It.IsAny<bool?>()))
            .Returns((string path, bool? _) =>
            {
                scanned.Path = path;
                return scanned;
            });
        _libraryManager.Setup(l => l.GetItemById(scanned.Id)).Returns(scanned);
        _libraryManager.Setup(l => l.UpdateItemsAsync(
                It.IsAny<IReadOnlyList<BaseItem>>(),
                It.IsAny<BaseItem>(),
                It.IsAny<ItemUpdateType>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateQualityService(
            (path, token) => File.WriteAllBytesAsync(path, ValidMediaBytes(), token),
            () => true);

        var (started, message, operationId) = service.StartDownload(virtualItemId.ToString());
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.True(completed.Success, completed.Status);
        Assert.Null(FederationLibraryManager.GetFederationKey(scanned));
        Assert.Equal("server-1", FederationLibraryManager.GetFederationDownloadedFrom(scanned));

        var access = new FederationPeerAccessService(_libraryManager.Object);
        Assert.False(access.IsItemVisible(new RemoteServer { ShareAllLibraries = true }, null, scanned.Id, "local-library"));
    }

    private Guid SetUpMappedDownload()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "server-1",
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "federation-secret",
            Enabled = true
        });

        var virtualItemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        _libraryManager.Setup(l => l.GetItemById(virtualItemId)).Returns(new Movie
        {
            Id = virtualItemId,
            ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key }
        });
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads" }
        });
        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Friend Movie", Container = "mkv" }, 0, "Movie");
        return virtualItemId;
    }

    [Fact]
    public async Task MappedDownload_PostMoveFailure_StillCompletes()
    {
        var id = SetUpMappedDownload();
        _libraryManager.Setup(l => l.QueueLibraryScan()).Throws(new InvalidOperationException("scan scheduler down"));
        _libraryManager.Setup(l => l.FindByPath(It.IsAny<string>(), It.IsAny<bool?>())).Throws(new InvalidOperationException("boom"));

        var service = CreateQualityService(
            (path, token) => File.WriteAllBytesAsync(path, ValidMediaBytes(), token),
            () => true);

        var (started, message, operationId) = service.StartDownload(id.ToString());
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.True(completed.Success, completed.Status);
        Assert.True(File.Exists(completed.DestinationPath));
    }

    [Fact]
    public async Task MappedDownload_DiskFull_FailsClearlyInsteadOfPausing()
    {
        var id = SetUpMappedDownload();
        var service = CreateQualityService(
            (path, token) => throw new IOException("No space left on device"),
            () => true);

        var (started, message, operationId) = service.StartDownload(id.ToString());
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.False(completed.Success);
        Assert.Contains("Not enough disk space", completed.Status);
    }

    [Theory]
    [InlineData("No space left on device", 0, true)]
    [InlineData("x", 28, true)]
    [InlineData("x", unchecked((int)0x80070070), true)]
    [InlineData("x", unchecked((int)0x80070027), true)]
    [InlineData("connection reset", 0, false)]
    public void IsOutOfDiskSpace_RecognisesDiskFull(string message, int hresult, bool expected)
    {
        var ex = new IOException(message, hresult);
        Assert.Equal(expected, FederationDownloadService.IsOutOfDiskSpace(ex));
        Assert.Equal(expected, FederationDownloadService.IsOutOfDiskSpace(new InvalidOperationException("w", ex)));
    }

    [Fact]
    public async Task QualityReplace_DownloadsValidatesAndCommitsBeforeDeletingExactOldItem()
    {
        var events = new ConcurrentQueue<string>();
        var item = ConfigureQualityReplacement();
        var validationCalls = 0;
        string? stagedPath = null;
        _libraryManager.Setup(l => l.DeleteItem(item, It.IsAny<DeleteOptions>()))
            .Callback(() =>
            {
                events.Enqueue("delete");
                Assert.NotNull(stagedPath);
                Assert.False(File.Exists(stagedPath));
            });

        var service = CreateQualityService(
            async (path, token) =>
            {
                stagedPath = path;
                events.Enqueue("download");
                await File.WriteAllBytesAsync(path, ValidMediaBytes(), token);
            },
            () =>
            {
                var call = Interlocked.Increment(ref validationCalls);
                events.Enqueue("validate-" + call);
                return true;
            });

        var (started, message, operationId) = service.StartQualityReplace(item.Id.ToString(), "server-1", "remote-1", "Untrusted browser name");
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.True(completed.Success, completed.Status);
        Assert.True(File.Exists(completed.DestinationPath));
        Assert.Equal(
            new[] { "validate-1", "download", "validate-2", "delete" },
            events.ToArray());
        Assert.Equal("Approved Movie", completed.ItemName);
        _libraryManager.Verify(l => l.DeleteItem(item, It.Is<DeleteOptions>(o => o.DeleteFileLocation)), Times.Once);
    }

    [Fact]
    public async Task QualityReplace_InvalidDownloadedBodyNeverDeletesAndCleansPartialFile()
    {
        var item = ConfigureQualityReplacement();
        var service = CreateQualityService(
            (path, token) => File.WriteAllTextAsync(path, "<!doctype html>" + new string('x', 2048), token),
            () => true);

        var (started, message, operationId) = service.StartQualityReplace(item.Id.ToString(), "server-1", "remote-1", item.Name);
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.False(completed.Success);
        Assert.Contains("did not look like media", completed.Status, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(completed.DestinationPath));
        Assert.Empty(Directory.GetFiles(FederationDownloadService.GetDownloadsRoot(), "*.partial"));
        _libraryManager.Verify(l => l.DeleteItem(It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task QualityReplace_CancellationNeverDeletesAndCleansPartialFile()
    {
        var item = ConfigureQualityReplacement();
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateQualityService(
            async (path, token) =>
            {
                await File.WriteAllBytesAsync(path, ValidMediaBytes(), token);
                transferStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
            () => true);

        var (started, message, operationId) = service.StartQualityReplace(item.Id.ToString(), "server-1", "remote-1", item.Name);
        Assert.True(started, message);
        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (cancelled, cancelMessage) = service.CancelDownload(operationId!);
        Assert.True(cancelled, cancelMessage);
        var completed = await WaitForCompletion(operationId!);

        Assert.False(completed.Success);
        Assert.Contains("Cancelled", completed.Status, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(completed.DestinationPath));
        Assert.Empty(Directory.GetFiles(FederationDownloadService.GetDownloadsRoot(), "*.partial"));
        _libraryManager.Verify(l => l.DeleteItem(It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task QualityReplace_StaleApprovalAfterDownloadKeepsBothCopies()
    {
        var item = ConfigureQualityReplacement();
        var validationCalls = 0;
        var service = CreateQualityService(
            (path, token) => File.WriteAllBytesAsync(path, ValidMediaBytes(), token),
            () => Interlocked.Increment(ref validationCalls) == 1);

        var (started, message, operationId) = service.StartQualityReplace(item.Id.ToString(), "server-1", "remote-1", item.Name);
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.False(completed.Success);
        Assert.Contains("changed before replacement", completed.Status, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(completed.DestinationPath));
        Assert.Equal(2, validationCalls);
        _libraryManager.Verify(l => l.DeleteItem(It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDownloadsLibraryAsync_CreatesLibrary_WhenMissing()
    {
        var root = Path.Combine(Path.GetTempPath(), "federation-downloads-create");
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>());
        _libraryManager.Setup(l => l.AddVirtualFolder(
                It.IsAny<string>(),
                It.IsAny<CollectionTypeOptions?>(),
                It.IsAny<LibraryOptions>(),
                It.IsAny<bool>()))
            .Returns(Task.CompletedTask);

        await InvokeEnsureDownloadsLibraryAsync(root);

        _libraryManager.Verify(
            l => l.AddVirtualFolder(
                "Federation Downloads",
                CollectionTypeOptions.mixed,
                It.Is<LibraryOptions>(o => o.PathInfos != null && o.PathInfos.Length == 1 && o.PathInfos[0].Path == root),
                false),
            Times.Once);
        _libraryManager.Verify(l => l.AddMediaPath(It.IsAny<string>(), It.IsAny<MediaPathInfo>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDownloadsLibraryAsync_AttachesPath_WhenLibraryExistsWithoutLocations()
    {
        var root = Path.Combine(Path.GetTempPath(), "federation-downloads-attach");
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads" }
        });

        await InvokeEnsureDownloadsLibraryAsync(root);

        _libraryManager.Verify(l => l.AddVirtualFolder(It.IsAny<string>(), It.IsAny<CollectionTypeOptions?>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()), Times.Never);
        _libraryManager.Verify(
            l => l.AddMediaPath(
                "Federation Downloads",
                It.Is<MediaPathInfo>(p => p.Path == root)),
            Times.Once);
    }

    [Fact]
    public async Task EnsureDownloadsLibraryAsync_AttachesPath_WhenLibraryExistsWithOtherLocation()
    {
        var root = Path.Combine(Path.GetTempPath(), "federation-downloads-merge");
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads", Locations = new[] { "/old/downloads" } }
        });

        await InvokeEnsureDownloadsLibraryAsync(root);

        _libraryManager.Verify(l => l.AddVirtualFolder(It.IsAny<string>(), It.IsAny<CollectionTypeOptions?>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()), Times.Never);
        _libraryManager.Verify(
            l => l.AddMediaPath(
                "Federation Downloads",
                It.Is<MediaPathInfo>(p => p.Path == root)),
            Times.Once);
    }

    [Fact]
    public async Task EnsureDownloadsLibraryAsync_IsIdempotent_WhenPathAlreadyAttached()
    {
        var root = Path.Combine(Path.GetTempPath(), "federation-downloads-ready");
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads", Locations = new[] { root } }
        });

        await InvokeEnsureDownloadsLibraryAsync(root);

        _libraryManager.Verify(l => l.AddVirtualFolder(It.IsAny<string>(), It.IsAny<CollectionTypeOptions?>(), It.IsAny<LibraryOptions>(), It.IsAny<bool>()), Times.Never);
        _libraryManager.Verify(l => l.AddMediaPath(It.IsAny<string>(), It.IsAny<MediaPathInfo>()), Times.Never);
    }

    private Movie ConfigureQualityReplacement()
    {
        var item = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Approved Movie",
            Path = "/media/Approved Movie.mkv",
            ProviderIds = new Dictionary<string, string> { ["tmdb"] = "123" }
        };
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "server-1",
            Name = "Friend",
            Url = "http://friend.example:8096",
            Enabled = true,
            AllowDownloads = true
        });
        _libraryManager.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads" }
        });
        return item;
    }

    [Theory]
    [InlineData("mkv", "mkv")]
    [InlineData(".MP4", "mp4")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "mov")]
    [InlineData(null, "mkv")]
    [InlineData("", "mkv")]
    [InlineData("mkv/../../../plugins/evil.dll", "mkv")]
    [InlineData("..", "mkv")]
    [InlineData("mkv\\..\\evil", "mkv")]
    [InlineData("/etc/passwd", "mkv")]
    [InlineData("averyveryverylongextension", "mkv")]
    public void SafeExtension_AcceptsOnlyShortAlphanumericContainers(string? container, string expected)
    {
        Assert.Equal(expected, FederationDownloadService.SafeExtension(container, "mkv"));
    }

    [Fact]
    public void AreJobPathsInsideRoot_RejectsTraversalAndForeignPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "federation-root-" + Guid.NewGuid().ToString("N"));
        var inside = Path.Combine(root, "Movie.mkv");
        var partial = Path.Combine(root, ".Movie.mkv.op.partial");

        Assert.True(FederationDownloadService.AreJobPathsInsideRoot(root, inside, partial));
        Assert.False(FederationDownloadService.AreJobPathsInsideRoot(root, Path.Combine(root, "Movie.mkv/../../evil.dll"), partial));
        Assert.False(FederationDownloadService.AreJobPathsInsideRoot(root, inside, Path.Combine(root, "../evil.partial")));
        Assert.False(FederationDownloadService.AreJobPathsInsideRoot(root, root + "-sibling/Movie.mkv", partial));
        Assert.False(FederationDownloadService.AreJobPathsInsideRoot(root, null, partial));
    }

    [Fact]
    public async Task MappedDownload_MaliciousRemoteContainer_StaysInsideDownloadsRoot()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "server-1",
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "federation-secret",
            Enabled = true
        });

        var virtualItemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        _libraryManager.Setup(l => l.GetItemById(virtualItemId)).Returns(new Movie
        {
            Id = virtualItemId,
            ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key }
        });
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads" }
        });

        // A hostile friend controls Container. Before the fix this became
        // "<root>/Evil Movie.mkv/../../<escape>" and File.Move resolved it
        // outside the downloads folder.
        var escapeName = "escape-" + Guid.NewGuid().ToString("N") + ".dll";
        var container = "mkv/../../" + escapeName;
        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Evil Movie", Container = container }, 0, "Movie");

        string? stagedPath = null;
        var service = CreateQualityService(
            (path, token) =>
            {
                stagedPath = path;
                return File.WriteAllBytesAsync(path, ValidMediaBytes(), token);
            },
            () => true);

        var root = FederationDownloadService.GetDownloadsRoot();
        var escapedTarget = Path.GetFullPath(Path.Combine(root, "Evil Movie." + container));
        Assert.False(escapedTarget.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal));

        var (started, message, operationId) = service.StartDownload(virtualItemId.ToString());
        Assert.True(started, message);
        var completed = await WaitForCompletion(operationId!);

        Assert.True(completed.Success, completed.Status);
        Assert.False(File.Exists(escapedTarget));
        Assert.True(FederationDownloadService.IsDownloadedFilePath(completed.DestinationPath));
        Assert.True(FederationDownloadService.IsDownloadedFilePath(stagedPath));
        Assert.Equal("Evil Movie.mkv", Path.GetFileName(completed.DestinationPath));
    }

    private FederationDownloadService CreateQualityService(
        Func<string, CancellationToken, Task> download,
        Func<bool> validate)
    {
        return new FederationDownloadService(
            _libraryManager.Object,
            _federationManager,
            _clientFactory.Object,
            _externalCatalogs,
            NullLogger<FederationDownloadService>.Instance,
            (_, _, path, _, token) => download(path, token),
            (_, _, _) => validate());
    }

    private static byte[] ValidMediaBytes()
    {
        var bytes = new byte[4096];
        bytes[0] = 0x1A;
        bytes[1] = 0x45;
        bytes[2] = 0xDF;
        bytes[3] = 0xA3;
        return bytes;
    }

    private async Task InvokeEnsureDownloadsLibraryAsync(string downloadsRoot)
    {
        var method = typeof(FederationDownloadService).GetMethod("EnsureDownloadsLibraryAsync", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        await (Task)method!.Invoke(_service, new object[] { downloadsRoot })!;
    }

    [Fact]
    public async Task CompletedTransferSurvivesUnwritableRegistryAndResumeWithoutDownloadingAgain()
    {
        var folder = Directory.CreateTempSubdirectory("fed-guard-");
        var repo = Path.Combine(folder.FullName, "registry.json");
        DownloadedFileRegistry.StorePathOverride = repo;
        try
        {
            ConfigureQualityReplacement();
            var block = Directory.CreateDirectory(repo + ".origins.tmp");
            var downloads = 0;
            var service = CreateQualityService((path, token) =>
            {
                downloads++;
                return File.WriteAllBytesAsync(path, ValidMediaBytes(), token);
            }, () => true);
            var (started, message, operation) = service.StartBrowseDownload("server-1", "movie", "Test");
            Assert.True(started, message);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (DownloadProgressTracker.Get(operation!)?.Paused != true) await Task.Delay(10, stop.Token);
            var job = Assert.IsType<DownloadJob>(new FederationDownloadQueue().Get(operation!));
            Assert.False(File.Exists(job.DestinationPath));
            Assert.Equal(ValidMediaBytes(), await File.ReadAllBytesAsync(job.PartialPath!));
            block.Delete();
            DownloadedFileRegistry.Reset();
            var restart = CreateQualityService((_, _) => { downloads++; return Task.CompletedTask; }, () => true);
            await restart.ResumeIncompleteDownloadsAsync(stop.Token);
            var complete = await WaitForCompletion(operation!);
            Assert.True(complete.Success, complete.Status);
            Assert.Equal(1, downloads);
            Assert.Equal(ValidMediaBytes(), await File.ReadAllBytesAsync(job.DestinationPath!));
            Assert.Equal("server-1", DownloadedFileRegistry.Find(job.DestinationPath)?.Friend);
        }
        finally
        {
            DownloadedFileRegistry.StorePathOverride = null;
            DownloadedFileRegistry.Reset();
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task RestartRepairsOrdinaryLibraryStampAndFinishesAlreadyRenamedJob()
    {
        var folder = Directory.CreateTempSubdirectory("fed-origin-");
        try
        {
            var destination = Path.Combine(folder.FullName, "Saved.mkv");
            var partial = destination + ".partial";
            await File.WriteAllBytesAsync(partial, ValidMediaBytes());
            var job = new DownloadJob
            {
                OperationId = Guid.NewGuid().ToString("N"), Kind = DownloadJob.KindBrowse, ItemName = "Saved",
                ServerId = "original-owner", TargetRoot = folder.FullName, TargetLibrary = "Movies",
                DestinationPath = destination, PartialPath = partial,
                ValidatedLength = new FileInfo(partial).Length, ValidatedWriteTicks = File.GetLastWriteTimeUtc(partial).Ticks
            };
            var queue = new FederationDownloadQueue();
            queue.Upsert(job);
            DownloadedFileRegistry.Publish(partial, destination, job.ServerId, job.OperationId);
            DownloadedFileRegistry.Reset();
            var copy = new Movie { Id = Guid.NewGuid(), Path = destination };
            _libraryManager.Setup(l => l.FindByPath(destination, false)).Returns(copy);
            _libraryManager.Setup(l => l.GetItemById(copy.Id)).Returns(copy);
            var saved = 0;
            _libraryManager.Setup(l => l.UpdateItemsAsync(It.IsAny<IReadOnlyList<BaseItem>>(),
                It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
                .Returns(() => ++saved == 1 ? Task.FromException(new IOException("busy")) : Task.CompletedTask);
            await _service.StampExistingDownloadedItemsAsync(default);
            Assert.Equal(1, saved);
            Assert.Null(FederationLibraryManager.GetFederationDownloadedFrom(copy));
            Assert.False(new FederationPeerAccessService(_libraryManager.Object).IsItemVisible(
                new RemoteServer { ShareAllLibraries = true }, null, copy.Id, "Movies"));
            await _service.StampExistingDownloadedItemsAsync(default);
            Assert.Equal("original-owner", FederationLibraryManager.GetFederationDownloadedFrom(copy));
            await _service.ResumeIncompleteDownloadsAsync(default);
            Assert.True((await WaitForCompletion(job.OperationId)).Success);
            Assert.Equal(2, saved);
            Assert.Null(queue.Get(job.OperationId));
            Assert.Equal(ValidMediaBytes(), await File.ReadAllBytesAsync(destination));
            _clientFactory.VerifyNoOtherCalls();
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void BrokenDownloadRecordsArePreservedAndNeverAssumedEmpty()
    {
        var folder = Directory.CreateTempSubdirectory("fed-broken-");
        var registry = Path.Combine(folder.FullName, "registry.json");
        DownloadedFileRegistry.StorePathOverride = registry;
        try
        {
            File.WriteAllText(registry, "{ broken");
            var partial = Path.Combine(folder.FullName, "new.partial");
            var final = Path.Combine(folder.FullName, "new.mkv");
            File.WriteAllBytes(partial, ValidMediaBytes());
            Assert.False(DownloadedFileRegistry.Available);
            Assert.Throws<IOException>(() => DownloadedFileRegistry.Publish(partial, final, "friend", "job"));
            Assert.True(File.Exists(partial));
            Assert.False(File.Exists(final));
            Assert.Equal("{ broken", File.ReadAllText(registry));
            Assert.True(FederationLibraryManager.IsIneligibleForOutgoingShare(new Movie { Path = final }));
            File.WriteAllText(registry, "[]");
            DownloadedFileRegistry.Reset();
            Assert.True(DownloadedFileRegistry.Available);
            File.WriteAllText(final, "original");
            Assert.Throws<IOException>(() => DownloadedFileRegistry.Publish(partial, final, "friend", "job"));
            Assert.Equal("original", File.ReadAllText(final));
            Assert.False(DownloadedFileRegistry.Contains(final));
        }
        finally
        {
            DownloadedFileRegistry.StorePathOverride = null;
            DownloadedFileRegistry.Reset();
            folder.Delete(true);
        }
    }

    [Theory]
    [InlineData("running")]
    [InlineData("paused")]
    public async Task LegacyReplacementNeverResumesOrRemovesFiles(string state)
    {
        var item = ConfigureQualityReplacement();
        var transfers = 0;
        var service = CreateQualityService((_, _) => { transfers++; return Task.CompletedTask; }, () => true);
        var root = FederationDownloadService.GetDownloadsRoot();
        Directory.CreateDirectory(root);
        var job = new DownloadJob
        {
            OperationId = Guid.NewGuid().ToString("N"), Kind = DownloadJob.KindQualityReplace,
            LocalItemId = item.Id.ToString(), ServerId = "server-1", RemoteItemId = "remote-1",
            DedupeKey = "qreplace:" + item.Id, State = state, ItemName = item.Name,
            DestinationPath = Path.Combine(root, "new.mkv"), PartialPath = Path.Combine(root, ".new.partial")
        };
        await File.WriteAllTextAsync(job.PartialPath, "kept");
        var queue = new FederationDownloadQueue();
        queue.Upsert(job);
        service.HydrateProgressFromQueue();
        await service.ResumeIncompleteDownloadsAsync(default);
        service.PauseForServer("server-1", "offline");
        service.ResumePausedForServer("server-1");
        var held = Assert.IsType<DownloadJob>(queue.Get(job.OperationId));
        Assert.Equal(DownloadJob.StatePaused, held.State);
        Assert.Contains("Storage cleanup", held.PauseReason);
        Assert.True(DownloadProgressTracker.Get(job.OperationId)!.Paused);
        Assert.True(_plugin.Configuration.EnableQualityReplacementActions);
        Assert.Equal(0, transfers);
        Assert.Equal("kept", await File.ReadAllTextAsync(job.PartialPath));
        _libraryManager.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.True(service.CancelDownload(job.OperationId).Success);
        Assert.Null(queue.Get(job.OperationId));
    }

    [Fact]
    public void HydrateProgressFromQueue_RestoresPausedTransfer()
    {
        var itemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        var item = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key } };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(item);
        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Resume Me", Container = "mkv" }, 0, "Movie");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "server-1", Name = "Friend", Url = "http://friend.example:8096", Enabled = true });

        var root = FederationDownloadService.GetDownloadsRoot();
        Directory.CreateDirectory(root);
        var partial = Path.Combine(root, ".Resume Me.mkv." + Guid.NewGuid().ToString("N") + ".partial");
        File.WriteAllBytes(partial, ValidMediaBytes());

        var queue = new FederationDownloadQueue();
        var job = new DownloadJob
        {
            OperationId = Guid.NewGuid().ToString(),
            Kind = DownloadJob.KindFederated,
            State = DownloadJob.StatePaused,
            DedupeKey = itemId.ToString(),
            ItemName = "Resume Me",
            ServerId = "server-1",
            RemoteItemId = remoteItemId.ToString(),
            FederationKey = key,
            LocalItemId = itemId.ToString(),
            DestinationPath = Path.Combine(root, "Resume Me.mkv"),
            PartialPath = partial,
            BytesDownloaded = ValidMediaBytes().Length,
            TotalBytes = 20_000,
            PauseReason = "Paused — the source server is unreachable",
            StartedUtc = DateTime.UtcNow
        };
        queue.Upsert(job);

        _service.HydrateProgressFromQueue();
        var progress = DownloadProgressTracker.Get(job.OperationId);
        Assert.NotNull(progress);
        Assert.True(progress!.Paused);
        Assert.False(progress.IsComplete);
        Assert.Equal("Resume Me", progress.ItemName);
        Assert.Equal(ValidMediaBytes().Length, progress.BytesDownloaded);
        Assert.Equal(0, progress.BytesPerSecond);
    }

    [Theory]
    [InlineData(false, "disconnect", true)]
    [InlineData(false, "timeout", true)]
    [InlineData(false, "503", true)]
    [InlineData(false, "429", true)]
    [InlineData(false, "cap", false)]
    [InlineData(false, "truncated", true)]
    [InlineData(false, "403", false)]
    [InlineData(false, "404", false)]
    [InlineData(false, "forwarded", false)]
    [InlineData(false, "other-item", false)]
    [InlineData(false, "incoming-disabled", false)]
    [InlineData(false, "peer-revoked", false)]
    [InlineData(true, "disconnect", true)]
    [InlineData(true, "timeout", true)]
    [InlineData(true, "408", true)]
    [InlineData(true, "429", true)]
    [InlineData(true, "502", true)]
    [InlineData(true, "truncated", true)]
    [InlineData(true, "cap", false)]
    [InlineData(true, "cap-body", false)]
    [InlineData(true, "403-body", false)]
    [InlineData(true, "401", false)]
    [InlineData(true, "403", false)]
    [InlineData(true, "wrong-purpose", false)]
    public async Task SavedTransfer_PreflightKeepsPartialOnlyForInterruptions(bool tokenStage, string failure, bool retry)
    {
        var server = new RemoteServer { Id = "friend", Name = "Friend", Enabled = true, Url = "https://friend.example", ApiKey = "k" };
        _plugin.Configuration.RemoteServers.Add(server);
        var root = FederationDownloadService.GetDownloadsRoot();
        Directory.CreateDirectory(root);
        var prefix = ValidMediaBytes();
        var job = new DownloadJob
        {
            Kind = DownloadJob.KindBrowse, State = DownloadJob.StatePaused, OperationId = Guid.NewGuid().ToString(),
            ItemName = "Saved", ServerId = server.Id, RemoteItemId = Guid.NewGuid().ToString(),
            DestinationPath = Path.Combine(root, "Saved.mkv"), PartialPath = Path.Combine(root, ".Saved.partial"),
            BytesDownloaded = prefix.Length, TotalBytes = prefix.Length * 2, StartedUtc = DateTime.UtcNow
        };
        await File.WriteAllBytesAsync(job.PartialPath, prefix);
        var queue = new FederationDownloadQueue();
        queue.Upsert(job);
        if (failure == "incoming-disabled") _plugin.Configuration.IncomingFilter.AllowDownloads = false;
        if (failure == "peer-revoked") server.PeerAllowsDownloads = false;
        var handler = new PreflightHandler(tokenStage, failure);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(server.Url) };
        _clientFactory.Setup(f => f.GetClient(server)).Returns(new RemoteServerClient(server, NullLogger.Instance, http));
        var retries = 0;
        _service.RetryDelay = attempt => { Interlocked.Increment(ref retries); return Timeout.InfiniteTimeSpan; };
        await _service.ResumeIncompleteDownloadsAsync(CancellationToken.None);
        for (var i = 0; i < 250 && retries == 0 && DownloadProgressTracker.Get(job.OperationId)?.IsComplete != true; i++)
        {
            await Task.Delay(10);
        }

        var progress = Assert.IsType<DownloadProgress>(DownloadProgressTracker.Get(job.OperationId));
        var blockedLocally = failure is "incoming-disabled" or "peer-revoked";
        Assert.Equal(blockedLocally ? 0 : tokenStage ? 2 : 1, handler.Calls);
        Assert.False(handler.DenialBody.ReadAttempted);
        Assert.Equal(retry, progress.Paused);
        Assert.Equal(!retry, progress.IsComplete);
        Assert.False(progress.Success);
        Assert.Equal(retry ? 1 : 0, retries);
        if (retry)
        {
            var saved = Assert.IsType<DownloadJob>(queue.Get(job.OperationId));
            Assert.Equal(DownloadJob.StatePaused, saved.State);
            Assert.Equal(job.BytesDownloaded, saved.BytesDownloaded);
            Assert.Equal(job.TotalBytes, saved.TotalBytes);
            Assert.Equal(prefix, await File.ReadAllBytesAsync(job.PartialPath));
        }
        else
        {
            Assert.Null(queue.Get(job.OperationId));
        }
    }

    private sealed class BrokenDenialBody : HttpContent
    {
        public bool ReadAttempted { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            ReadAttempted = true;
            throw new IOException("denial body interrupted");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class PreflightHandler(bool tokenStage, string failure) : HttpMessageHandler
    {
        public BrokenDenialBody DenialBody { get; } = new();

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.Method == HttpMethod.Get && (tokenStage || failure is "forwarded" or "other-item"))
            {
                var id = failure == "other-item" ? Guid.NewGuid().ToString() : request.RequestUri!.Segments.Last();
                var providers = failure == "forwarded" ? "{\"FederationKey\":\"remote\"}" : "{}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"Id\":\"{id}\",\"ProviderIds\":{providers}}}")
                });
            }

            if (failure == "403-body")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = DenialBody });
            }

            if (failure is "cap" or "cap-body")
            {
                var refused = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (failure == "cap-body") refused.Content = DenialBody;
                refused.Headers.Add(FriendDataLimits.RefusalHeader, FriendDataLimits.DataLimitReason);
                return Task.FromResult(refused);
            }

            return failure switch
            {
                "wrong-purpose" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"play-only\",\"purpose\":\"Playback\"}")
                }),
                "truncated" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") }),
                "other-item" or "forwarded" or "incoming-disabled" or "peer-revoked" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)),
                "disconnect" => throw new HttpRequestException("connection reset"),
                "timeout" => throw new TaskCanceledException("request timed out"),
                _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)int.Parse(failure)))
            };
        }
    }

    [Fact]
    public async Task PauseForServer_KeepsPartialAndShowsPausedProgress()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "server-1",
            Name = "Friend",
            Url = "http://friend.example:8096",
            Enabled = true,
            AllowDownloads = true
        });
        var transferStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateQualityService(
            async (path, token) =>
            {
                await File.WriteAllBytesAsync(path, ValidMediaBytes(), token);
                transferStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            },
            () => true);

        var itemId = Guid.NewGuid();
        var remoteItemId = Guid.NewGuid();
        var key = FederationItemCache.BuildRawKey("Movies", "server-1", remoteItemId);
        var federated = new Movie { Id = itemId, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = key } };
        _libraryManager.Setup(l => l.GetItemById(itemId)).Returns(federated);
        _libraryManager.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
        {
            new VirtualFolderInfo { Name = "Federation Downloads" }
        });
        _cache.UpsertRaw("Movies", "server-1", remoteItemId, new BaseItemDto { Name = "Hold Me", Container = "mkv" }, 0, "Movie");

        var (started, message, operationId) = service.StartDownload(itemId.ToString());
        Assert.True(started, message);
        await transferStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.PauseForServer("server-1", "Paused — the source server is unreachable");
        DownloadProgress? progress = null;
        for (var i = 0; i < 50; i++)
        {
            progress = DownloadProgressTracker.Get(operationId!);
            if (progress?.Paused == true)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(progress);
        Assert.True(progress!.Paused);
        Assert.False(progress.IsComplete);
        Assert.NotEmpty(Directory.GetFiles(FederationDownloadService.GetDownloadsRoot(), "*.partial"));
    }

    private static async Task<DownloadProgress> WaitForCompletion(string operationId)
    {
        for (var attempt = 0; attempt < 250; attempt++)
        {
            var progress = DownloadProgressTracker.Get(operationId);
            if (progress?.IsComplete == true)
            {
                return progress;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Download operation did not complete within five seconds.");
    }
}
