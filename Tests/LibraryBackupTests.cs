using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Json;
using System.Text.Json;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class LibraryBackupTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();

    [Fact]
    public void ExpiryInvalidatesAnOtherwiseEligibleBackupPeer()
    {
        Assert.True(BackupPolicies.Direct(_peer));
        _peer.Privacy.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1);
        Assert.False(BackupPolicies.Direct(_peer));
    }
    private readonly RemoteServer _peer = new()
    {
        Name = "Friend", FederationId = Guid.NewGuid().ToString("N"), Url = "https://friend.invalid",
        ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken(),
        AllowDownloads = true, AllowBulkDownloads = true
    };
    private readonly Guid _admin = Guid.NewGuid();
    private readonly string _root = Plugin.Instance!.DataFolderPath;
    public LibraryBackupTests()
    {
        _plugin.Configuration.LocalFederationId = Guid.NewGuid().ToString("D");
        _plugin.Configuration.RemoteServers.Add(_peer);
    }
    public void Dispose()
    {
        _plugin.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void ConsentIsOffByDefaultDurableAndBoundToPairing()
    {
        var policies = new BackupPolicies();
        Assert.Empty(policies.Current());
        var options = new BackupOptions();
        Assert.False(options.Pull || options.AllowBackup);
        Assert.False(policies.Save(_peer, _admin, options with { Pull = true }));
        Assert.False(policies.Save(_peer, _admin, options with { StartUtc = 7, EndUtc = 7 }));
        Assert.False(policies.Save(_peer, _admin, options with { KiBPerSecond = 0 }));
        Assert.True(policies.Save(_peer, _admin, options with { AllowBackup = true }, receiverKey: BackupIdentity.PublicKey()));
        var grant = Assert.Single(new BackupPolicies().Current());
        Assert.True(grant.Options.AllowBackup);
        Assert.Equal(_admin, grant.Admin);
        Assert.DoesNotContain(_peer.ApiKey, File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "*backup*.json"))));
        _peer.Enabled = false;
        Assert.Empty(policies.Current());
        _peer.Enabled = true;
        _peer.ViaLinkedServerId = "borrowed";
        Assert.Empty(policies.Current());
        _peer.ViaLinkedServerId = "";
        _peer.Kind = ServerKind.JellyfinAccount;
        Assert.Empty(policies.Current());
        _peer.Kind = ServerKind.Jellyfin;
        _peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
        Assert.Empty(policies.Current());
    }

    [Theory]
    [InlineData(23, 5, 23, true)]
    [InlineData(23, 5, 4, true)]
    [InlineData(23, 5, 5, false)]
    [InlineData(23, 5, 22, false)]
    [InlineData(1, 6, 0, false)]
    [InlineData(1, 6, 3, true)]
    public void UsesHalfOpenUtcWindow(int start, int end, int now, bool due)
        => Assert.Equal(due, new BackupOptions { StartUtc = start, EndUtc = end }.InWindow(now));

    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly BackupPolicies _policies = new();
    private readonly Guid _item = Guid.NewGuid();
    private readonly Guid _viewer = Guid.NewGuid();
    private readonly Dictionary<string, string> _ids = new() { ["Tmdb"] = "1234567" };
    private readonly byte[] _bytes = new byte[1024 * 1024 + 124];

    private User Admin()
    {
        var user = new User("admin", "auth", "reset") { Id = _admin };
        user.AddDefaultPermissions();
        user.SetPermission(PermissionKind.EnableContentDownloading, true);
        user.SetPermission(PermissionKind.IsAdministrator, true);
        _users.Setup(u => u.GetUserById(_admin)).Returns(user);
        return user;
    }

    private Movie Native()
    {
        Directory.CreateDirectory(_root);
        new Random(17).NextBytes(_bytes);
        var movie = new Movie { Id = _item, Name = "Synthetic", Path = Path.Combine(_root, "fixture.mkv"),
            RunTimeTicks = 200000000, ProviderIds = _ids };
        File.WriteAllBytes(movie.Path, _bytes);
        _library.Setup(l => l.GetItemById(_item)).Returns(movie);
        return movie;
    }

    [Fact]
    public async Task BorrowedFederationKeyAndValidBulkPermitCannotReadManifest()
    {
        var input = new BackupRequest(_item, BackupTitle.Identity(Native())!);
        Admin();
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object),
            tokens, limits, () => false);
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { AllowBackup = true }, receiverKey: BackupIdentity.PublicKey()));
        var permit = tokens.Issue(_item.ToString("N"), _peer.FederationId, FederationTokenPurpose.BulkDownload, _viewer.ToString("N"));
        var api = new BackupPeerController(source) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        api.Request.Headers[FederationTokenAuth.Header] = _peer.IssuedApiKey;
        api.Request.Headers[BackupSource.PermitHeader] = permit;
        Assert.Same(_peer, FederationTokenAuth.ResolveCaller(api.Request));
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await api.Read(input, default)).StatusCode);
        // Both friendship credentials lack authority to sign for this receiver.
        Assert.IsType<NoContentResult>(api.GetChallenge());
        var nonce = api.Response.Headers[BackupProof.ChallengeHeader].Single()!;
        api.Request.Headers[BackupProof.ProofHeader] = BackupProof.Sign(_peer.ApiKey, _peer.IssuedApiKey,
            _peer.FederationId, _plugin.Configuration.LocalFederationId, nonce, permit, input);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await api.Read(input, default)).StatusCode);
        using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var proof = api.Request.Headers[BackupProof.ProofHeader].Single()!;
        api.Request.Headers[BackupIdentity.SignatureHeader] = BackupIdentity.Sign(other, proof);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await api.Read(input, default)).StatusCode);
        Assert.Equal(0, limits.UsedThisMonth(_peer.FederationId));
        using var approved = BackupIdentity.Open();
        api.Request.Headers[BackupIdentity.SignatureHeader] = BackupIdentity.Sign(approved, proof);
        Assert.IsType<OkObjectResult>(await api.Read(input, default));
    }

    [Fact]
    public void PinRequiresAnExplicitGrantAndCannotRotateSilently()
    {
        var options = new BackupOptions { AllowBackup = true };
        Assert.False(_policies.Save(_peer, _admin, options));
        Assert.False(_policies.Save(_peer, _admin, options, receiverKey: "invalid"));
        var key = BackupIdentity.PublicKey();
        Assert.True(_policies.Save(_peer, _admin, options, receiverKey: key));
        var grant = Assert.Single(new BackupPolicies().Current());
        Assert.Equal(key, grant.ReceiverKey);
        Assert.Equal(key, BackupIdentity.PublicKey());
        using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var replacement = Convert.ToBase64String(other.ExportSubjectPublicKeyInfo());
        Assert.False(_policies.Save(_peer, _admin, options, grant.Revision, replacement));
        Assert.Equal(key, Assert.Single(_policies.Current()).ReceiverKey);
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions(), grant.Revision));
        Assert.Null(Assert.Single(new BackupPolicies().Current()).ReceiverKey);
        Assert.True(_policies.Save(_peer, _admin, options, Assert.Single(_policies.Current()).Revision, replacement));
        Assert.Equal(replacement, Assert.Single(_policies.Current()).ReceiverKey);
    }

    private sealed class Enrollment(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(send(request));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("prefix")]
    [InlineData("prefix-trailing-slash")]
    [InlineData("redirect")]
    [InlineData("wrong-server")]
    [InlineData("duplicate")]
    [InlineData("bad-key")]
    [InlineData("rotated")]
    [InlineData("inactive")]
    public async Task EnrollmentOnlyAcceptsOnePublicIdentityFromTheCurrentDirectPeer(string mode)
    {
        var pin = BackupIdentity.PublicKey();
        int calls = 0;
        if (mode == "inactive") _peer.Enabled = false;
        if (mode == "prefix") _peer.Url += "/media/jellyfin";
        if (mode == "prefix-trailing-slash") _peer.Url += "/media/jellyfin/";
        var transport = new Enrollment(request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal(new Uri(_peer.Url.TrimEnd('/') + "/Plugins/Federation/Peer/Backup/v3/Identity"), request.RequestUri);
            Assert.Null(request.Content);
            Assert.Equal(_peer.ApiKey, request.Headers.GetValues(FederationTokenAuth.Header).Single());
            Assert.False(request.Headers.Contains(BackupSource.PermitHeader));
            var response = new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
            response.Headers.Add(BackupIdentity.KeyHeader, mode == "bad-key" ? "invalid" : pin);
            response.Headers.Add(BackupIdentity.ServerHeader, mode == "wrong-server" ? Guid.NewGuid().ToString() : _peer.FederationId);
            if (mode == "redirect")
            {
                response.StatusCode = HttpStatusCode.Redirect;
                response.Headers.Location = new Uri("https://unrelated.invalid/");
            }
            if (mode == "duplicate") response.Headers.Add(BackupIdentity.KeyHeader, pin);
            if (mode == "rotated") _peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
            return response;
        });
        var fetched = await BackupIdentity.FetchAsync(_peer, default, transport);
        Assert.Equal(mode is "valid" or "prefix" or "prefix-trailing-slash" ? pin : null, fetched);
        Assert.Equal(mode == "inactive" ? 0 : 1, calls);
        Assert.Empty(_policies.Current());
    }

    [Fact]
    public void UnpinnedOldGrantsAndDamagedLocalIdentitiesFailClosed()
    {
        var pin = BackupIdentity.PublicKey();
        var file = Path.Combine(_root, "replica-signing.dat");
        var protectedKey = File.ReadAllText(file);
        Assert.StartsWith("fedenc:v1:", protectedKey);
        Assert.DoesNotContain(pin, protectedKey);
        if (!OperatingSystem.IsWindows()) Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(file)
            & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite));
        File.WriteAllText(file, "invalid");
        Assert.Throws<InvalidDataException>(() => BackupIdentity.PublicKey());
        Assert.Equal("invalid", File.ReadAllText(file));
        var old = new BackupGrant(_peer.Id, BackupPolicies.Binding(_peer), _admin, Guid.NewGuid(),
            new BackupOptions { AllowBackup = true });
        File.WriteAllText(Path.Combine(_root, "library-backup.json"), JsonSerializer.Serialize(new[] { old }));
        Assert.False(Assert.Single(new BackupPolicies().Current()).Options.AllowBackup);
    }

    [Fact]
    public async Task MissingIdentityAtConfiguredPrefixDoesNotRetryAtRoot()
    {
        _peer.Url = "https://friend.example/jellyfin";
        var calls = 0;
        var transport = new Enrollment(request =>
        {
            calls++;
            Assert.StartsWith("/jellyfin/", request.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
        });
        Assert.Null(await BackupIdentity.FetchAsync(_peer, default, transport));
        Assert.Equal(1, calls);
    }

    private sealed class ProofClock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    [Fact]
    public async Task ProofBindsBothDirectionsAndEveryFieldAndIsFreshAndSingleUseAcrossControllers()
    {
        var input = new BackupRequest(_item, BackupTitle.Identity(Native())!);
        Admin();
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var clock = new ProofClock();
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object),
            tokens, limits, () => false, clock);
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { AllowBackup = true, KiBPerSecond = 102400 }, receiverKey: BackupIdentity.PublicKey()));
        string Permit(Guid viewer) => tokens.Issue(_item.ToString("N"), _peer.FederationId, FederationTokenPurpose.BulkDownload, viewer.ToString("N"));
        var permit = Permit(_viewer);
        BackupPeerController Api()
        {
            var api = new BackupPeerController(source) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
            api.Request.Headers[FederationTokenAuth.Header] = _peer.IssuedApiKey;
            return api;
        }
        string Challenge()
        {
            var api = Api();
            Assert.IsType<NoContentResult>(api.GetChallenge());
            return api.Response.Headers[BackupProof.ChallengeHeader].Single()!;
        }
        var nonce = Challenge();
        string Sign(BackupRequest request, string? key = null, string? ordinary = null, string? receiver = null, string? owner = null)
            => BackupProof.Sign(key ?? _peer.ApiKey, ordinary ?? _peer.IssuedApiKey, receiver ?? Guid.Parse(_peer.FederationId).ToString("D"),
                owner ?? Guid.Parse(_plugin.Configuration.LocalFederationId).ToString("N"), nonce, permit, request);
        Task<IActionResult> Send(BackupRequest request, string proof, string? token = null)
        {
            var api = Api();
            api.Request.Headers[BackupSource.PermitHeader] = token ?? permit;
            api.Request.Headers[BackupProof.ProofHeader] = proof;
            using var signing = BackupIdentity.Open();
            api.Request.Headers[BackupIdentity.SignatureHeader] = BackupIdentity.Sign(signing, proof);
            return api.Read(request, default);
        }
        async Task Denied(BackupRequest request, string proof, string? token = null) =>
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(await Send(request, proof, token)).StatusCode);

        var signed = Sign(input);
        await Denied(input, Sign(input, key: _peer.IssuedApiKey)); // The only key a borrower received.
        await Denied(input, Sign(input, ordinary: FederationTokenAuth.GenerateToken()));
        await Denied(input, Sign(input, receiver: Guid.NewGuid().ToString()));
        await Denied(input, Sign(input, owner: Guid.NewGuid().ToString()));
        await Denied(input, signed, Permit(Guid.NewGuid()));
        await Denied(input, signed[..^1] + (signed[^1] == 'A' ? 'B' : 'A'));
        await Denied(input, Sign(input with { ItemId = Guid.NewGuid() }));
        await Denied(input, Sign(input with { Identity = BackupPolicies.Hash("other") }));
        await Denied(input, Sign(input with { Digest = BackupPolicies.Hash("file") }));
        await Denied(input, Sign(input with { PrefixDigest = BackupPolicies.Hash("prefix") }));
        Assert.Equal(nonce, Challenge()); // An invalid submission cannot burn a direct friend's challenge.
        var manifest = Assert.IsType<BackupManifest>(Assert.IsType<OkObjectResult>(await Send(input, signed)).Value);
        await Denied(input, signed);
        var block = input with { Digest = manifest.Digest };
        nonce = Challenge();
        var expired = Sign(block);
        clock.Seconds += 120;
        await Denied(block, expired);
        nonce = Challenge();
        var valid = Sign(block);
        await Denied(block with { Offset = 1 }, valid);
        await Denied(block with { Offset = manifest.Length }, valid);
        Assert.Equal(0, limits.UsedThisMonth(_peer.FederationId));
        Assert.IsType<FileContentResult>(await Send(block, valid));
        await Denied(block, valid);
        Assert.Equal(BackupSource.BlockSize, limits.UsedThisMonth(_peer.FederationId));

        nonce = Challenge();
        var beforeWithdrawal = Sign(input);
        var grant = Assert.Single(_policies.Current());
        Assert.True(_policies.Save(_peer, _admin, grant.Options with { AllowBackup = false }, grant.Revision));
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(Api().GetChallenge()).StatusCode);
        Assert.True(_policies.Save(_peer, _admin, grant.Options, Assert.Single(_policies.Current()).Revision, receiverKey: BackupIdentity.PublicKey()));
        await Denied(input, beforeWithdrawal);
    }

    private Task<BackupReply> ReadSigned(BackupSource source, string permit, BackupRequest request, CancellationToken ct)
    {
        var challenge = source.Challenge(_peer);
        var proof = challenge == null ? "" : BackupProof.Sign(_peer.ApiKey, _peer.IssuedApiKey,
            _peer.FederationId, _plugin.Configuration.LocalFederationId, challenge, permit, request);
        using var signing = BackupIdentity.Open();
        return source.ReadAsync(_peer, permit, request, proof,
            challenge == null ? "" : BackupIdentity.Sign(signing, proof), ct);
    }

    [Fact]
    public async Task SourceRequiresFreshGrantAndViewerBoundBulkPermitAndRejectsChangedBytes()
    {
        var movie = Native();
        var admin = Admin();
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object),
            tokens, limits, () => false);
        string Permit(FederationTokenPurpose purpose) => tokens.Issue(_item.ToString("N"), _peer.FederationId, purpose, _viewer.ToString("N"));
        var permit = Permit(FederationTokenPurpose.BulkDownload);
        var input = new BackupRequest(_item, BackupTitle.Identity(movie)!);
        async Task<int> Status(string token) => (await ReadSigned(source, token, input, default)).Status;
        Assert.Equal(403, await Status(permit));
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { AllowBackup = true, KiBPerSecond = 102400 }, receiverKey: BackupIdentity.PublicKey()));
        Assert.Equal(403, await Status(Permit(FederationTokenPurpose.Download)));
        Assert.Equal(403, await Status(tokens.Issue(_item.ToString("N"), _peer.FederationId, FederationTokenPurpose.BulkDownload)));
        var first = await ReadSigned(source, permit, input, default);
        Assert.Equal(200, first.Status);
        var manifest = Assert.IsType<BackupManifest>(first.Manifest);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_bytes)), manifest.Digest);
        var block = input with { Digest = manifest.Digest };
        Assert.Equal(_bytes.Take(1024 * 1024), (await ReadSigned(source, permit, block, default)).Bytes!);
        _peer.AllowBulkDownloads = false;
        Assert.Equal(403, (await ReadSigned(source, permit, block, default)).Status);
        _peer.AllowBulkDownloads = true;
        _peer.AllowDownloads = false;
        Assert.Equal(403, await Status(permit));
        _peer.AllowDownloads = true;
        _peer.RemoteUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _viewer.ToString(), AllowDownload = false });
        Assert.Equal(403, await Status(permit));
        _peer.RemoteUserAccessRules.Clear();
        _peer.ExcludedItemIds.Add(_item.ToString());
        Assert.Equal(403, await Status(permit));
        _peer.ExcludedItemIds.Clear();
        _ids["FederationKey"] = "virtual";
        Assert.Equal(403, await Status(permit));
        _ids.Remove("FederationKey");
        var time = File.GetLastWriteTimeUtc(movie.Path);
        _bytes[0] ^= 1;
        File.WriteAllBytes(movie.Path, _bytes);
        File.SetLastWriteTimeUtc(movie.Path, time);
        Assert.Equal(409, (await ReadSigned(source, permit, block, default)).Status);
        admin.SetPermission(PermissionKind.IsAdministrator, false);
        Assert.Equal(403, await Status(permit));
    }

    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private BackupCatalog Catalog() => new(_cache, _library.Object, _users.Object);
    private FederatedCacheEntry Synced()
    {
        Admin();
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        _plugin.Configuration.LibraryMappings.Add(new LibraryMapping { LocalLibraryName = "Features", RemoteServerIds = { _peer.Id } });
        return _cache.UpsertRaw("Features", _peer.Id, _item, new BaseItemDto { Name = "Synthetic", RunTimeTicks = 200000000,
            ProviderIds = _ids, MediaSources = [new MediaSourceInfo { Size = _bytes.Length }] }, 0, "Movie");
    }

    [Fact]
    public void FullPageChecksLocalCopiesOnceAndVerifiesAgainBeforeTransfer()
    {
        Synced();
        for (int i = 0; i < 31; i++)
            _cache.UpsertRaw("Features", _peer.Id, Guid.NewGuid(), new BaseItemDto
            {
                Name = "Movie " + i, RunTimeTicks = 200000000, ProviderIds = new() { ["Tmdb"] = (100000 + i).ToString() }
            }, 0, "Movie");
        var local = new Movie { ProviderIds = new() { ["Tmdb"] = "100005" } };
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new BaseItem[] { local });
        var catalog = Catalog();
        var page = catalog.Page(_peer, _admin, null, 0);
        Assert.Equal(32, page.Length);
        Assert.Contains("Movie 5", Assert.Single(page, row => row.Duplicate).Label);
        _library.Verify(l => l.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Once);
        var selected = page.First(row => !row.Duplicate);
        Assert.False(catalog.Current(_peer, _admin, selected, true));
        _library.Verify(l => l.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Exactly(2));
    }

    [Fact]
    public void PreviewChecksKnownCopiesMappingAndIncomingPolicyWithoutMovingFiles()
    {
        var entry = Synced();
        var catalog = Catalog();
        var row = Assert.Single(catalog.Page(_peer, _admin, null, 0));
        Assert.Equal(_bytes.Length, row.Size);
        Assert.False(row.Duplicate);
        Assert.Empty(catalog.Page(_peer, _admin, [], 0));
        Assert.Single(catalog.Page(_peer, _admin, [row.Title], 0));
        Assert.Single(catalog.Page(_peer, _admin, [row.Library], 0));
        Assert.False(Directory.Exists(Path.Combine(_root, "federation-replicas")));
        _peer.PeerAllowsDownloads = false;
        Assert.Empty(catalog.Page(_peer, _admin, null, 0));
        _peer.PeerAllowsDownloads = true;
        _plugin.Configuration.IncomingFilter.AllowDownloads = false;
        Assert.Empty(catalog.Page(_peer, _admin, null, 0));
        _plugin.Configuration.IncomingFilter.AllowDownloads = true;
        _peer.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _admin.ToString(), AllowDownload = false });
        Assert.Empty(catalog.Page(_peer, _admin, null, 0));
        _peer.FriendUserAccessRules.Clear();
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new BaseItem[] { new Movie() });
        Assert.True(Assert.Single(catalog.Page(_peer, _admin, null, 0)).Duplicate);
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        entry.Sources[0].LinkedRevision = new string('A', 64);
        Assert.Empty(catalog.Page(_peer, _admin, null, 0));
        entry.Sources[0].LinkedRevision = null;
        _cache.UpsertRaw("Elsewhere", "second", Guid.NewGuid(), new BaseItemDto { Name = "Other", ProviderIds = _ids }, 0, "Movie");
        Assert.True(Assert.Single(catalog.Page(_peer, _admin, null, 0)).Duplicate);
        _plugin.Configuration.LibraryMappings.Clear();
        Assert.Empty(catalog.Page(_peer, _admin, null, 0));
    }

    [Fact]
    public async Task InterruptedTransferResumesAfterRestartWithoutOverwritingOrHiding()
    {
        var movie = Native();
        Synced();
        var row = Assert.Single(Catalog().Page(_peer, _admin, null, 0));
        var options = new BackupOptions { AllowBackup = true, Pull = true, Selections = [row.Library], KiBPerSecond = 102400 };
        Assert.True(_policies.Save(_peer, _admin, options, receiverKey: BackupIdentity.PublicKey()));
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object),
            tokens, limits, () => false);
        var token = tokens.Issue(_item.ToString("N"), _peer.FederationId, FederationTokenPurpose.BulkDownload, _admin.ToString("N"));
        bool interrupt = true, allowed = true;
        var offsets = new List<long>();
        async Task<BackupReply> Fetch(BackupRequest request, CancellationToken ct)
        {
            if (request.Digest != null && request.Offset < _bytes.Length)
            {
                if (interrupt && request.Offset > 0) throw new HttpRequestException();
                offsets.Add(request.Offset);
            }
            return await ReadSigned(source, token, request, ct);
        }
        var store = new BackupStorage(() => 20L << 30);
        Task<string> Copy() => FederationDownloadService.CopyReplicaAsync(store, Assert.Single(new BackupPolicies().Current()), row,
            Fetch, _ => allowed, default);
        await Assert.ThrowsAsync<HttpRequestException>(Copy);
        var partial = Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.partial"));
        Assert.Equal(BackupSource.BlockSize, new FileInfo(partial).Length);
        interrupt = false;
        var changed = _bytes.ToArray();
        changed[^1] ^= 4;
        File.WriteAllBytes(movie.Path, changed);
        Assert.Equal("changed", await Copy());
        Assert.Equal(BackupSource.BlockSize, new FileInfo(partial).Length);
        File.WriteAllBytes(movie.Path, _bytes);
        allowed = false;
        Assert.Equal("paused", await Copy());
        allowed = true;
        store = new BackupStorage(() => 20L << 30);
        Assert.Equal("complete", await Copy());
        var done = Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.replica"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(BackupStorage.Root) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead));
        Assert.Equal(_bytes, File.ReadAllBytes(done));
        var receipt = File.ReadAllText(Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.json")));
        Assert.Contains("Synthetic", receipt);
        Assert.DoesNotContain(_root, receipt);
        Assert.DoesNotContain(_peer.ApiKey, receipt);
        Assert.Contains(Path.GetFileNameWithoutExtension(done).Split('.')[1], receipt);
        Assert.True(FederationDownloadService.IsDownloadedFilePath(done));
        Assert.Empty(_plugin.Configuration.HiddenFederatedItemIds);
        Assert.Equal("exists", await Copy());
        Assert.Equal(new long[] { 0, BackupSource.BlockSize }, offsets);
        Assert.Equal(_bytes, File.ReadAllBytes(movie.Path));
    }

    [Fact]
    public async Task LimitsAndRevocationStopWritesAndCorruptionCannotCommit()
    {
        Native();
        Synced();
        var row = Assert.Single(Catalog().Page(_peer, _admin, null, 0));
        var options = new BackupOptions { Pull = true, Selections = [row.Title], KiBPerSecond = 102400, QuotaGiB = 1, ReserveGiB = 1 };
        Assert.True(_policies.Save(_peer, _admin, options));
        var grant = Assert.Single(_policies.Current());
        long? free = null;
        var store = new BackupStorage(() => free);
        bool allowed = true, revoke = false;
        var calls = 0;
        var manifest = new BackupManifest(_item, row.Identity, new string('A', 64), _bytes.Length);
        Task<BackupReply> Fetch(BackupRequest request, CancellationToken ct)
        {
            calls++;
            if (request.Digest == null || request.Offset == _bytes.Length) return Task.FromResult(new BackupReply(200, manifest));
            if (revoke) allowed = false;
            return Task.FromResult(new BackupReply(206, manifest, _bytes.Skip((int)request.Offset).Take(BackupSource.BlockSize).ToArray()));
        }
        Task<string> Copy() => FederationDownloadService.CopyReplicaAsync(store, grant, row, Fetch, _ => allowed, default);
        Assert.Equal("space", await Copy());
        free = (1L << 30) + _bytes.Length - 1;
        Assert.Equal("space", await Copy());
        Assert.Equal(0, calls);
        free = 20L << 30;
        Assert.False(store.Fits(options, 1L << 30, 1));
        revoke = true;
        Assert.Equal("paused", await Copy());
        Assert.Equal(0, store.Used());
        allowed = true;
        revoke = false;
        Assert.Equal("integrity", await Copy());
        Assert.Empty(Directory.GetFiles(BackupStorage.Root, "*.replica"));
        Assert.Equal(_bytes.Length, store.Used());
    }

    // The in-process pair has one Plugin.Instance. Switch to the owner's
    // identity for dispatch, but pass through the actual HTTP headers unchanged.
    private sealed class LocalPeer(LibraryBackupTests fixture, BackupPeerController controller, FederationPlaybackTokenService tokens) : HttpMessageHandler
    {
        public int Permits, Blocks, Reads;
        public int ChallengeCount = 1;
        public Action<BackupRequest, HttpRequest>? BeforeRead;
        public string CallerId { get; } = Guid.Parse(fixture._plugin.Configuration.LocalFederationId).ToString("N");
        public bool CompactIds;
        public bool BadRange;
        public Action? AfterPermit;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var config = fixture._plugin.Configuration;
            var receiver = config.LocalFederationId;
            config.LocalFederationId = Guid.Parse(fixture._peer.FederationId).ToString("D");
            try
            {
                if (config.RemoteServers.Count == 1)
                {
                    var caller = new RemoteServer
                    {
                        FederationId = CallerId, Url = "https://receiver.invalid", ApiKey = fixture._peer.IssuedApiKey,
                        IssuedApiKey = fixture._peer.ApiKey, AllowDownloads = true, AllowBulkDownloads = true
                    };
                    config.RemoteServers.Add(caller);
                    Assert.True(fixture._policies.Save(caller, fixture._admin, new BackupOptions { AllowBackup = true, KiBPerSecond = 102400 }, receiverKey: BackupIdentity.PublicKey()));
                }
                return await Dispatch(message, ct);
            }
            finally { config.LocalFederationId = receiver; }
        }

        private async Task<HttpResponseMessage> Dispatch(HttpRequestMessage message, CancellationToken ct)
        {
            var context = new DefaultHttpContext();
            foreach (var header in message.Headers) context.Request.Headers[header.Key] = header.Value.ToArray();
            Assert.Equal(fixture._peer.ApiKey, message.Headers.GetValues(FederationTokenAuth.Header).Single());
            Assert.Equal(CallerId, FederationTokenAuth.ResolveCaller(context.Request)?.FederationId);
            Assert.Empty(message.RequestUri!.Query);
            var prefix = new Uri(fixture._peer.Url).AbsolutePath.TrimEnd('/');
            Assert.Equal(new Uri(fixture._peer.Url).Authority, message.RequestUri.Authority);
            if (message.RequestUri.AbsolutePath == prefix + "/Plugins/Federation/PlaybackToken")
            {
                Assert.Equal(HttpMethod.Post, message.Method);
                Assert.False(message.Headers.Contains(BackupProof.ProofHeader));
                Permits++;
                var admin = message.Headers.GetValues(RemoteServerClient.RemoteUserIdHeader).Single();
                Assert.Equal(fixture._admin.ToString("N"), admin);
                var dto = await message.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Assert.Equal(fixture._item.ToString("N"), dto.GetProperty("ItemId").GetString());
                Assert.Equal("BulkDownload", dto.GetProperty("Purpose").GetString());
                var permit = tokens.Issue(fixture._item.ToString("N"), CallerId, FederationTokenPurpose.BulkDownload, admin);
                AfterPermit?.Invoke();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { token = permit, purpose = "BulkDownload" }) };
            }
            Assert.Equal(prefix + "/Plugins/Federation/Peer/Backup/v3", message.RequestUri.AbsolutePath);
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            HttpResponseMessage Reply(HttpStatusCode status, HttpContent? content = null)
            {
                var reply = new HttpResponseMessage(status) { Content = content };
                reply.Headers.Add(BackupProof.ChallengeHeader, context.Response.Headers[BackupProof.ChallengeHeader].Single());
                return reply;
            }
            if (message.Method == HttpMethod.Head)
            {
                Assert.IsType<NoContentResult>(controller.GetChallenge());
                var bootstrap = Reply(HttpStatusCode.NoContent);
                if (ChallengeCount == 0) bootstrap.Headers.Remove(BackupProof.ChallengeHeader);
                if (ChallengeCount == 2) bootstrap.Headers.Add(BackupProof.ChallengeHeader, BackupPolicies.Hash("extra"));
                return bootstrap;
            }
            Assert.Equal(HttpMethod.Post, message.Method);
            Reads++;
            var body = await message.Content!.ReadAsStringAsync(ct);
            if (CompactIds) body = body.Replace(fixture._item.ToString("D"), fixture._item.ToString("N"), StringComparison.Ordinal);
            var request = Assert.IsType<BackupRequest>(JsonSerializer.Deserialize<BackupRequest>(body));
            var proof = message.Headers.GetValues(BackupProof.ProofHeader).Single();
            Assert.True(BackupPolicies.IsHash(proof));
            Assert.NotEqual(fixture._peer.IssuedApiKey, proof);
            BeforeRead?.Invoke(request, context.Request);
            var result = await controller.Read(request, ct);
            if (result is OkObjectResult ok)
            {
                var manifest = Assert.IsType<BackupManifest>(ok.Value);
                // Jellyfin serializes GUIDs as compact strings, unlike JsonContent's default.
                return Reply(HttpStatusCode.OK, JsonContent.Create(new
                {
                    ItemId = manifest.ItemId.ToString(CompactIds ? "N" : "D"), manifest.Identity, manifest.Digest, manifest.Length
                }));
            }
            if (result is StatusCodeResult error) return new HttpResponseMessage((HttpStatusCode)error.StatusCode);
            var file = Assert.IsType<FileContentResult>(result);
            Blocks++;
            var reply = Reply((HttpStatusCode)context.Response.StatusCode, new ByteArrayContent(file.FileContents));
            reply.Content.Headers.TryAddWithoutValidation("Content-Range", BadRange ? "bytes 0-3/4" : context.Response.Headers.ContentRange.ToString());
            reply.Headers.TryAddWithoutValidation("ETag", context.Response.Headers.ETag.ToString());
            return reply;
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("modified")]
    [InlineData("expired")]
    [InlineData("replayed")]
    [InlineData("missing-signature")]
    [InlineData("wrong-signer")]
    public async Task ScheduledPullRejectsBadProofThenResumesWithFreshSignedPrefixAndBlocks(string fault)
    {
        Native();
        Synced();
        var catalog = Catalog();
        var row = Assert.Single(catalog.Page(_peer, _admin, null, 0));
        var options = new BackupOptions { Pull = true, AllowBackup = true, Selections = [row.Title], KiBPerSecond = 102400 };
        Assert.True(_policies.Save(_peer, _admin, options, receiverKey: BackupIdentity.PublicKey()));
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var clock = new ProofClock();
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object), tokens, limits, () => false, clock);
        using var handler = new LocalPeer(this, new BackupPeerController(source), tokens);
        string? previous = null;
        handler.BeforeRead = (request, wire) =>
        {
            var proof = wire.Headers[BackupProof.ProofHeader].Single()!;
            if (request.Offset == 0) previous = proof;
            else if (fault == "missing") wire.Headers.Remove(BackupProof.ProofHeader);
            else if (fault == "modified") wire.Headers[BackupProof.ProofHeader] = BackupPolicies.Hash(proof);
            else if (fault == "expired") clock.Seconds += 120;
            else if (fault == "replayed") wire.Headers[BackupProof.ProofHeader] = previous;
            else if (fault == "missing-signature") wire.Headers.Remove(BackupIdentity.SignatureHeader);
            else if (fault == "wrong-signer")
            {
                using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
                wire.Headers[BackupIdentity.SignatureHeader] = BackupIdentity.Sign(other, proof);
            }
        };
        var now = new DateTime(2026, 9, 6, 3, 0, 0, DateTimeKind.Utc);
        using var worker = new LibraryBackupService(_policies, catalog, new BackupStorage(() => 20L << 30), () => false, () => now, () => new HttpClient(handler, false));
        await worker.TickAsync(default);
        Assert.Equal("denied", worker.Status(_policies.For(_peer)));
        Assert.Equal(1, handler.Blocks);
        Assert.Equal(BackupSource.BlockSize, new FileInfo(Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.partial"))).Length);
        Assert.Equal(BackupSource.BlockSize, limits.UsedThisMonth(handler.CallerId));
        Assert.Equal(2, handler.Permits); // Even the one automatic renewal must prove the request.
        handler.BeforeRead = null;
        now = now.AddMinutes(6);
        await worker.TickAsync(default);
        Assert.Equal("complete", worker.Status(_policies.For(_peer)));
        Assert.Equal(2, handler.Blocks);
        Assert.Equal(_bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.replica"))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task SchedulerNeverFallsBackIfPeerDoesNotSupplyOneChallenge(int count)
    {
        Native();
        Synced();
        var catalog = Catalog();
        var row = Assert.Single(catalog.Page(_peer, _admin, null, 0));
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { Pull = true, Selections = [row.Title] }));
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object), tokens, limits, () => false);
        using var handler = new LocalPeer(this, new BackupPeerController(source), tokens) { ChallengeCount = count };
        using var worker = new LibraryBackupService(_policies, catalog, new BackupStorage(() => 20L << 30), () => false,
            () => new DateTime(2026, 9, 6, 3, 0, 0, DateTimeKind.Utc), () => new HttpClient(handler, false));
        await worker.TickAsync(default);
        Assert.Equal(1, handler.Permits);
        Assert.Equal("denied", worker.Status(_policies.For(_peer)));
        Assert.Equal(0, handler.Reads);
        Assert.False(Directory.Exists(BackupStorage.Root));
    }

    [Fact]
    public async Task OwnerStreamDefersScheduledReplicaAndRetriesWithANewPermitAfterQuietWindow()
    {
        Native();
        Synced();
        var catalog = Catalog();
        var row = Assert.Single(catalog.Page(_peer, _admin, null, 0));
        var options = new BackupOptions { Pull = true, AllowBackup = true, Selections = [row.Title], KiBPerSecond = 102400 };
        Assert.True(_policies.Save(_peer, _admin, options, receiverKey: BackupIdentity.PublicKey()));
        using var tokens = new FederationPlaybackTokenService(null);
        var now = new DateTime(2026, 9, 6, 3, 0, 0, DateTimeKind.Utc);
        using var limits = new FriendDataLimits(null, () => null) { UtcNow = () => now };
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object), tokens, limits, () => false);
        using var handler = new LocalPeer(this, new BackupPeerController(source), tokens) { CompactIds = true };
        using var worker = new LibraryBackupService(_policies, catalog, new BackupStorage(() => 20L << 30), () => false, () => now, () => new HttpClient(handler, false));
        using (var lease = limits.TryOpenStream(handler.CallerId, "movie", 1))
        {
            await worker.TickAsync(default);
            Assert.Equal(0, handler.Blocks);
            Assert.Equal(1, handler.Permits);
        }
        now = now.AddMinutes(1);
        await worker.TickAsync(default);
        Assert.Equal(1, handler.Permits);
        Assert.Equal(0, handler.Blocks);
        now = now.AddSeconds(90);
        await worker.TickAsync(default);
        Assert.Equal(2, handler.Permits);
        Assert.Equal(_bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.replica"))));
    }

    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [InlineData(true, "/home/media/")]
    [InlineData(false, "/home/media")]
    public async Task ScheduledPullUsesBulkHttpAndPeerGateAndYieldsToPlayback(bool compactIds, string prefix)
    {
        _peer.Url += prefix;
        Native();
        Synced();
        var catalog = Catalog();
        var row = Assert.Single(catalog.Page(_peer, _admin, null, 0));
        var options = new BackupOptions { Pull = true, AllowBackup = true, Selections = [row.Title], KiBPerSecond = 102400 };
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object), tokens, limits, () => false);
        var controller = new BackupPeerController(source) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.Read(new(_item, row.Identity), default)).StatusCode);
        using var handler = new LocalPeer(this, controller, tokens) { CompactIds = compactIds };
        var clock = new DateTime(2025, 10, 5, 15, 0, 0, DateTimeKind.Utc);
        var busy = false;
        var storage = new BackupStorage(() => 20L << 30);
        LibraryBackupService Worker() => new(_policies, catalog, storage, () => busy, () => clock, () => new HttpClient(handler, false));
        using var worker = Worker();
        await worker.TickAsync(default);
        Assert.True(_policies.Save(_peer, _admin, options, receiverKey: BackupIdentity.PublicKey()));
        await worker.TickAsync(default);
        clock = clock.AddHours(11);
        busy = true;
        await worker.TickAsync(default);
        Assert.Equal(0, handler.Permits);
        busy = false;
        handler.AfterPermit = () => busy = true;
        await worker.TickAsync(default);
        Assert.Equal(1, handler.Permits);
        Assert.Equal(0, handler.Blocks);
        handler.AfterPermit = null;
        busy = false;
        handler.BadRange = true;
        using var other = Worker();
        await other.TickAsync(default);
        Assert.Equal(1, handler.Blocks);
        Assert.Equal(0, storage.Used());
        handler.BadRange = false;
        clock = clock.AddMinutes(31);
        await other.TickAsync(default);
        Assert.Equal(_bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(BackupStorage.Root, "*.replica"))));
        Assert.Equal(3, handler.Permits);
        clock = clock.AddMinutes(31);
        await other.TickAsync(default);
        Assert.Equal(3, handler.Permits);
        Assert.Equal(3, handler.Blocks);
    }

    [Fact]
    public async Task AdminRoutesAreElevatedRedactedLocalOnlyAndRejectStaleEdits()
    {
        var services = new ServiceCollection();
        services.AddLibraryBackup();
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService));
        Assert.Contains(services, d => d.ServiceType == typeof(BackupSource));
        services.AddSingleton(_library.Object);
        services.AddSingleton(_users.Object);
        services.AddSingleton(_cache);
        services.AddSingleton(Mock.Of<MediaBrowser.Controller.Session.ISessionManager>());
        services.AddSingleton<FederationPeerAccessService>();
        services.AddSingleton<FederationPlaybackTokenService>();
        services.AddSingleton<FriendDataLimits>();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        Assert.NotNull(provider.GetRequiredService<BackupSource>());
        var hosted = provider.GetRequiredService<IHostedService>();
        Assert.Same(provider.GetRequiredService<LibraryBackupService>(), hosted);
        await hosted.StartAsync(default);
        await hosted.StopAsync(default);
        var policy = Assert.Single(typeof(BackupController).GetCustomAttributes(typeof(AuthorizeAttribute), false));
        Assert.Equal("RequiresElevation", ((AuthorizeAttribute)policy).Policy);
        Synced();
        var auth = new Mock<IAuthorizationContext>();
        var info = new AuthorizationInfo { IsAuthenticated = true };
        typeof(AuthorizationInfo).GetProperty("User")!.SetValue(info, Admin());
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(info);
        var catalog = Catalog();
        var storage = new BackupStorage(() => 20L << 30);
        using var worker = new LibraryBackupService(_policies, catalog, storage, () => false, client: () => throw new InvalidOperationException());
        var api = new BackupController(auth.Object, _users.Object, _policies, catalog, storage, worker)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var data = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await api.Settings()).Value);
        foreach (var secret in new[] { _peer.ApiKey, _peer.IssuedApiKey, _peer.Url, _admin.ToString(), _root }) Assert.DoesNotContain(secret, data);
        var handle = JsonSerializer.Deserialize<JsonElement>(data).GetProperty("Peers")[0].GetProperty("Handle").GetString()!;
        var row = Assert.Single(catalog.Page(_peer, _admin, null, 0));
        var input = new BackupEdit(handle, Guid.Empty, new BackupOptions { Pull = true, Selections = [row.Title] });
        var plan = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await api.Preview(input)).Value);
        Assert.Contains("Synthetic", plan);
        Assert.DoesNotContain(_item.ToString(), plan);
        Assert.Empty(_policies.Current());
        Assert.False(Directory.Exists(BackupStorage.Root));
        Assert.IsType<BadRequestResult>(await api.Save(input with { Options = input.Options with { Selections = [new string('A', 64)] } }));
        Assert.IsType<OkObjectResult>(await api.Save(input));
        Assert.IsType<OkObjectResult>(await api.Save(input));
        var grant = Assert.Single(_policies.Current());
        Assert.Equal(_admin, grant.Admin);
        var off = input with { Options = new BackupOptions() };
        Assert.IsType<ConflictResult>(await api.Save(off));
        Assert.IsType<OkObjectResult>(await api.Save(off with { Revision = grant.Revision }));
        Assert.False(Assert.Single(_policies.Current()).Options.Pull);
        _peer.ApiKey = FederationTokenAuth.GenerateToken();
        Assert.IsType<NotFoundResult>(await api.Preview(input));
        info.IsAuthenticated = false;
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await api.Settings()).StatusCode);
    }

    [Fact]
    public void RejectsNonDirectAndUnsupportedTransports()
    {
        _peer.Paired = true;
        _peer.PairPeerConfirmed = _peer.PairSafetyConfirmed = true;
        _peer.Url = FederationHttp.PairUrl(42);
        Assert.False(BackupPolicies.Direct(_peer));
        _peer.Paired = false;
        _peer.Url = "https://friend.invalid/?detail=private";
        Assert.False(BackupPolicies.Direct(_peer));
        _peer.Url = "https://friend.invalid";
        Assert.True(BackupPolicies.Direct(_peer));
        var remote = _peer.FederationId;
        _peer.FederationId = Guid.Parse(_plugin.Configuration.LocalFederationId).ToString("N");
        Assert.False(BackupPolicies.Direct(_peer));
        _peer.FederationId = remote;
        _peer.IssuedApiKey = _peer.ApiKey;
        Assert.False(BackupPolicies.Direct(_peer));
        _peer.IssuedApiKey = "";
        Assert.False(BackupPolicies.Direct(_peer));
    }

    [Fact]
    public async Task RejectsTamperedPrefixAndChangedEditionBeforeReturningData()
    {
        var item = Native();
        Admin();
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var busy = false;
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object),
            tokens, limits, () => busy);
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { AllowBackup = true }, receiverKey: BackupIdentity.PublicKey()));
        var permit = tokens.Issue(_item.ToString("N"), _peer.FederationId, FederationTokenPurpose.BulkDownload, _viewer.ToString("N"));
        var request = new BackupRequest(_item, BackupTitle.Identity(item)!, Offset: 10, PrefixDigest: new string('0', 64));
        Assert.Equal(409, (await ReadSigned(source, permit, request, default)).Status);
        var full = new BackupRequest(_item, request.Identity);
        item.Name += " (Extended)";
        Assert.Equal(403, (await ReadSigned(source, permit, full, default)).Status);
        item.Name = "Synthetic";
        item.LocalAlternateVersions = ["alternate"];
        Assert.Equal(403, (await ReadSigned(source, permit, full, default)).Status);
        item.LocalAlternateVersions = [];
        item.AdditionalParts = ["part2"];
        Assert.Equal(403, (await ReadSigned(source, permit, full, default)).Status);
        item.AdditionalParts = [];
        busy = true;
        Assert.Equal(429, (await ReadSigned(source, permit, full, default)).Status);
        busy = false;
        _peer.MonthlyDataCapGb = 1;
        limits.Reserve(_peer.FederationId, FriendDataLimits.CapBytes(1), FriendDataLimits.CapBytes(1));
        Assert.Equal(429, (await ReadSigned(source, permit, full, default)).Status);
        _peer.MonthlyDataCapGb = 0;
        var grant = Assert.Single(_policies.Current());
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions(), grant.Revision));
        Assert.Equal(403, (await ReadSigned(source, permit, full, default)).Status);
    }

    [Fact]
    public void RealVolumeCheckAndRootLinkRefusal()
    {
        Directory.CreateDirectory(_root);
        Assert.True(BackupStorage.Available() >= 0);
        if (OperatingSystem.IsWindows()) return;
        var elsewhere = Directory.CreateDirectory(Path.Combine(_root, "other"));
        Directory.CreateSymbolicLink(BackupStorage.Root, elsewhere.FullName);
        Assert.Throws<IOException>(() => BackupStorage.Files());
    }

    [Fact]
    public void ConflictingPairIdentityCannotReuseConsent()
    {
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { AllowBackup = true }, receiverKey: BackupIdentity.PublicKey()));
        var other = new RemoteServer { FederationId = _peer.FederationId, Url = "https://other.invalid",
            ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken() };
        _plugin.Configuration.RemoteServers.Add(other);
        Assert.Empty(_policies.Current());
        other.FederationId = Guid.NewGuid().ToString();
        Assert.Single(_policies.Current());
        other.IssuedApiKey = _peer.IssuedApiKey;
        Assert.Empty(_policies.Current());
    }

    [Fact]
    public async Task OwnerPacesEveryBlockAndRechecksRevocationAfterWaiting()
    {
        var movie = Native();
        Admin();
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var source = new BackupSource(_policies, _library.Object, _users.Object, new FederationPeerAccessService(_library.Object), tokens, limits, () => false);
        Assert.True(_policies.Save(_peer, _admin, new BackupOptions { AllowBackup = true, KiBPerSecond = 4096 }, receiverKey: BackupIdentity.PublicKey()));
        var permit = tokens.Issue(_item.ToString("N"), _peer.FederationId, FederationTokenPurpose.BulkDownload, _viewer.ToString("N"));
        var input = new BackupRequest(_item, BackupTitle.Identity(movie)!);
        var manifest = (await ReadSigned(source, permit, input, default)).Manifest!;
        var block = input with { Digest = manifest.Digest };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(206, (await ReadSigned(source, permit, block, default)).Status);
        Assert.True(watch.ElapsedMilliseconds >= 230);
        var waiting = ReadSigned(source, permit, block, default);
        _peer.AllowBulkDownloads = false;
        Assert.Equal(403, (await waiting).Status);
        Assert.Equal(BackupSource.BlockSize, limits.UsedThisMonth(_peer.FederationId));
        _peer.AllowBulkDownloads = true;
        movie.Path = Path.Combine(FederationDownloadService.GetDownloadsRoot(), "fixture.mkv");
        Assert.Equal(403, (await ReadSigned(source, permit, input, default)).Status);
    }
}
