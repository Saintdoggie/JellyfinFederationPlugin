using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// The remote-transcode handoff hands a viewer's transcode to the server that
/// owns the file. These pin what may cross (and what never may): the native
/// paths, the credentials stripped from every forwarded query and playlist URI,
/// the friend's limits, and the receiver's memory of grants and capability.
/// </summary>
[Collection("PluginInstance")]
public class RemoteTranscodeHandoffTests
{
    private static PeerPlaybackGrants.Issuer RegisterOwner(RealPluginInstance plugin)
    {
        var owner = new Configuration.RemoteServer { Id = "owner", Url = "https://owner.example" };
        plugin.Configuration.RemoteServers.Add(owner);
        return PeerPlaybackGrants.Issuer.Capture(owner);
    }

    private static readonly Guid Item = Guid.Parse("0123456789abcdef0123456789abcdef");
    private static readonly Guid Source = Guid.Parse("fedcba9876543210fedcba9876543210");

    [Theory]
    [InlineData("master.m3u8", "?federationPrepared=1&federationOwnerOnly=1", true)]
    [InlineData("master.m3u8", "?federationPrepared=1", false)]
    [InlineData("master.m3u8", "?federationOwnerOnly=1", false)]
    [InlineData("stream.mp4", "?federationPrepared=1&federationOwnerOnly=1", false)]
    public void UpgradeCanOnlyRestrictFallbackAndTheHintStaysLocal(string suffix, string query, bool expected)
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString(query);
        Assert.True(RemoteMediaPath.TryParse($"/Videos/{Item:N}/{suffix}", out var path));
        Assert.Equal(expected, FederationRemoteTranscodeFilter.RequiresOwner(path!, request));
        Assert.DoesNotContain("federationOwnerOnly", RemoteMediaPath.FilterQuery(request.Query));
    }

    [Fact]
    public void GatewayBase_UsesConfiguredPublicUrl_NotRequestHost()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("attacker.example");
        Assert.Equal("https://media.example/jellyfin/Plugins/Federation/Peer/Play/", FederationRemoteTranscodeGateway.PublicGatewayBase("https://media.example/jellyfin"));
        Assert.Equal(string.Empty, FederationRemoteTranscodeGateway.PublicGatewayBase((string?)null));
    }

    [Fact]
    public void GatewayBase_WithoutAPublicAddress_IsAPathTheReceiverPutsOnItsOwnAddress()
    {
        Assert.Equal("/Plugins/Federation/Peer/Play/", FederationRemoteTranscodeGateway.HostlessGatewayBase(null));
        Assert.Equal("/jellyfin/Plugins/Federation/Peer/Play/", FederationRemoteTranscodeGateway.HostlessGatewayBase("/jellyfin"));
        var playlist = "#EXTM3U\n#EXT-X-MAP:URI=\"" + FederationRemoteTranscodeGateway.HostlessGatewayBase(null) + "tok/videos/x/hls1/main/-1.mp4\"\n"
            + FederationRemoteTranscodeGateway.HostlessGatewayBase(null) + "tok/videos/x/hls1/main/0.mp4\n";
        var rewritten = HandoffPlaylistLinks.Rewrite(playlist, "https://flix.example.net", null);
        Assert.Contains("URI=\"https://flix.example.net/Plugins/Federation/Peer/Play/tok/videos/x/hls1/main/-1.mp4\"", rewritten);
        Assert.Contains("\nhttps://flix.example.net/Plugins/Federation/Peer/Play/tok/videos/x/hls1/main/0.mp4\n", rewritten);
    }

    [Theory]
    [InlineData("/videos/0123456789abcdef0123456789abcdef/master.m3u8", RemoteMediaKind.HlsMaster, false)]
    [InlineData("/Videos/01234567-89AB-CDEF-0123-456789ABCDEF/main.m3u8", RemoteMediaKind.HlsVariant, false)]
    [InlineData("videos/0123456789abcdef0123456789abcdef/hls1/main/0.ts", RemoteMediaKind.HlsSegment, false)]
    [InlineData("videos/0123456789abcdef0123456789abcdef/hls1/main/-1.mp4", RemoteMediaKind.HlsSegment, false)]
    [InlineData("videos/0123456789abcdef0123456789abcdef/stream", RemoteMediaKind.Stream, false)]
    [InlineData("videos/0123456789abcdef0123456789abcdef/stream.mkv", RemoteMediaKind.Stream, false)]
    [InlineData("Audio/0123456789abcdef0123456789abcdef/universal", RemoteMediaKind.UniversalAudio, true)]
    [InlineData("audio/0123456789abcdef0123456789abcdef/master.m3u8", RemoteMediaKind.HlsMaster, true)]
    [InlineData("Videos/0123456789abcdef0123456789abcdef/fedcba9876543210fedcba9876543210/Subtitles/3/Stream.vtt", RemoteMediaKind.Subtitle, false)]
    [InlineData("Videos/0123456789abcdef0123456789abcdef/fedcba9876543210fedcba9876543210/Subtitles/3/0/Stream.ass", RemoteMediaKind.Subtitle, false)]
    [InlineData("Videos/0123456789abcdef0123456789abcdef/fedcba9876543210fedcba9876543210/Subtitles/3/subtitles.m3u8", RemoteMediaKind.SubtitlePlaylist, false)]
    [InlineData("Videos/0123456789abcdef0123456789abcdef/fedcba9876543210fedcba9876543210/Attachments/2", RemoteMediaKind.Attachment, false)]
    public void AllowedShapes_Parse(string path, RemoteMediaKind kind, bool audio)
    {
        Assert.True(RemoteMediaPath.TryParse(path, out var parsed));
        Assert.Equal(kind, parsed!.Kind);
        Assert.Equal(audio, parsed.Audio);
        Assert.Equal(Item, parsed.ItemId);
    }

    [Theory]
    [InlineData("videos/0123456789abcdef0123456789abcdef/../../System/Info")]
    [InlineData("videos/0123456789abcdef0123456789abcdef/master.m3u8/../x")]
    [InlineData("Items/0123456789abcdef0123456789abcdef/PlaybackInfo")]
    [InlineData("videos/0123456789abcdef0123456789abcdef/universal")]
    [InlineData("videos/notanid/master.m3u8")]
    [InlineData("videos/0123456789abcdef0123456789abcdef/live.m3u8")]
    [InlineData("videos/0123456789abcdef0123456789abcdef/AdditionalParts")]
    [InlineData("Users/0123456789abcdef0123456789abcdef/Items")]
    [InlineData("videos/0123456789abcdef0123456789abcdef\\master.m3u8")]
    [InlineData("")]
    public void EverythingElse_IsRefused(string path)
        => Assert.False(RemoteMediaPath.TryParse(path, out _));

    [Fact]
    public void NativePath_SwapsIds_KeepsSuffix()
    {
        Assert.True(RemoteMediaPath.TryParse("/Videos/0123456789abcdef0123456789abcdef/fedcba9876543210fedcba9876543210/Subtitles/3/0/Stream.vtt", out var subtitle));
        var remote = Guid.NewGuid();
        Assert.Equal($"videos/{remote:N}/{remote:N}/Subtitles/3/0/Stream.vtt", subtitle!.ToNativePath(remote, remote));

        Assert.True(RemoteMediaPath.TryParse("/Audio/0123456789abcdef0123456789abcdef/hls1/main/4.aac", out var segment));
        Assert.Equal($"audio/{remote:N}/hls1/main/4.aac", segment!.ToNativePath(remote, null));
    }

    [Fact]
    public void SubtitleGrant_IsKeptApartFromTheConversionGrant()
    {
        // A friend that converts nothing for us serves subtitles only: its
        // grant must never make a conversion go to that friend.
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        using var plugin = new RealPluginInstance();
        PeerPlaybackGrants.RecordDirect(user, item, item.ToString("N"), RegisterOwner(plugin), item, "token", "remote-source");

        Assert.Null(PeerPlaybackGrants.Find(user, item, null));
        var grant = PeerPlaybackGrants.FindDirect(user, item, null);
        Assert.NotNull(grant);
        Assert.Equal("token", grant!.Token);
        Assert.Equal("remote-source", grant.RemoteMediaSourceId);
        Assert.Null(PeerPlaybackGrants.FindDirect(Guid.NewGuid(), item, null));

        PeerPlaybackGrants.ForgetDirect(user, item, null);
        Assert.Null(PeerPlaybackGrants.FindDirect(user, item, null));
    }

    [Fact]
    public void SubtitleCapability_IsSeparateFromConverting_AndOffForOlderFriends()
    {
        var friend = "subtitle-cap-" + Guid.NewGuid().ToString("N");
        Assert.False(PeerTranscodeCapability.ServesSubtitles(friend));

        PeerTranscodeCapability.RecordSubtitles(friend, true);
        Assert.True(PeerTranscodeCapability.ServesSubtitles(friend));
        Assert.False(PeerTranscodeCapability.IsAvailable(friend));

        PeerTranscodeCapability.RecordSubtitles(friend, false);
        Assert.False(PeerTranscodeCapability.ServesSubtitles(friend));
    }

    [Theory]
    [InlineData("/Videos/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef/Subtitles/3/Stream.vtt", true)]
    [InlineData("/Videos/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef/Attachments/2", true)]
    [InlineData("/Videos/0123456789abcdef0123456789abcdef/master.m3u8", false)]
    [InlineData("/Videos/0123456789abcdef0123456789abcdef/hls1/main/4.ts", false)]
    public void OnlySubtitlesAndFonts_AreServedWithoutConverting(string path, bool expected)
    {
        Assert.True(RemoteMediaPath.TryParse(path, out var parsed));
        Assert.Equal(expected, parsed!.IsSubtitleOrFont);
        Assert.False(expected && parsed.StartsWork);
    }

    [Fact]
    public void PlaybackGrant_RetainsExactRemoteMediaSource()
    {
        PeerPlaybackGrants.Reset();
        try
        {
            var user = Guid.NewGuid();
            var remoteMediaSource = Guid.NewGuid().ToString("N");
            using var plugin = new RealPluginInstance();
            PeerPlaybackGrants.Record(user, Item, Source.ToString("N"), RegisterOwner(plugin), Item, "token", remoteMediaSource);
            var grant = PeerPlaybackGrants.Find(user, Item, Source.ToString("N"));
            Assert.NotNull(grant);
            Assert.Equal(remoteMediaSource, grant!.RemoteMediaSourceId);
        }
        finally
        {
            PeerPlaybackGrants.Reset();
        }
    }

    [Fact]
    public void FilterQuery_DropsCredentialsAndIdentity_KeepsPlaybackParameters()
    {
        var query = RemoteMediaPath.ParseQuery("?DeviceId=d&MediaSourceId=abc&VideoCodec=h264&ApiKey=SECRET&api_key=SECRET&X-Emby-Token=SECRET&userId=u&LiveStreamId=l&PlaySessionId=p&DeviceProfileId=x");

        var filtered = RemoteMediaPath.FilterQuery(query);

        Assert.DoesNotContain("SECRET", filtered, StringComparison.Ordinal);
        Assert.DoesNotContain("userId", filtered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LiveStreamId", filtered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DeviceProfileId", filtered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DeviceId=d", filtered, StringComparison.Ordinal);
        Assert.Contains("VideoCodec=h264", filtered, StringComparison.Ordinal);
        Assert.Contains("PlaySessionId=p", filtered, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ApiKey", false)]
    [InlineData("api_key", false)]
    [InlineData("X-Emby-Token", true)]
    public void LocalConversionQuery_PreservesViewerAuthenticationAndNativeParameters(string tokenKey, bool handheld)
    {
        var requested = new QueryCollection(new Dictionary<string, StringValues>
        {
            [tokenKey] = "viewer+token/value=",
            ["MediaSourceId"] = Source.ToString("N"),
            ["VideoBitrate"] = "40000000",
            ["AudioBitrate"] = "192000",
            ["MaxStreamingBitrate"] = "60000000",
            ["LiveStreamId"] = "local-stream",
            ["DeviceProfileId"] = "local-profile",
            ["Tag"] = new StringValues(new[] { "first+value", "second&value" })
        });

        var capped = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(
            FederationRemoteTranscodeFilter.LocalConversionQuery(requested, 20, handheld));

        Assert.Equal("viewer+token/value=", capped[tokenKey].ToString());
        Assert.Equal(Source.ToString("N"), capped["MediaSourceId"].ToString());
        Assert.Equal("18808000", capped["VideoBitrate"].ToString());
        Assert.Equal("19000000", capped["MaxStreamingBitrate"].ToString());
        Assert.Equal("local-stream", capped["LiveStreamId"].ToString());
        Assert.Equal("local-profile", capped["DeviceProfileId"].ToString());
        Assert.Equal(new[] { "first+value", "second&value" }, capped["Tag"].ToArray());
        Assert.Equal(handheld, capped.ContainsKey("MaxHeight"));
        if (handheld)
        {
            Assert.Equal("1080", capped["MaxHeight"].ToString());
        }

        // The local viewer's credentials still must never travel to a friend.
        Assert.DoesNotContain("viewer", RemoteMediaPath.FilterQuery(requested), StringComparison.Ordinal);
    }

    [Fact]
    public void LocalConversionQuery_WithoutACapDoesNotInventAuthenticationOrChangeNativeValues()
    {
        var requested = RemoteMediaPath.ParseQuery("?MediaSourceId=local&VideoBitrate=40000000&MaxHeight=720&Tag=a%2Bb%3D");
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(
            FederationRemoteTranscodeFilter.LocalConversionQuery(requested, null, true));

        Assert.Equal("local", query["MediaSourceId"].ToString());
        Assert.Equal("40000000", query["VideoBitrate"].ToString());
        Assert.Equal("720", query["MaxHeight"].ToString());
        Assert.Equal("a+b=", query["Tag"].ToString());
        Assert.False(query.ContainsKey("ApiKey"));
        Assert.False(query.ContainsKey("api_key"));
    }

    [Fact]
    public void ReceiverQuery_MapsSourceToFriendItem_AndHoldsBitratesToTheCap()
    {
        var remote = Guid.NewGuid();
        var query = RemoteMediaPath.ParseQuery("?MediaSourceId=abc&VideoBitrate=40000000&AudioBitrate=192000&MaxStreamingBitrate=60000000&VideoCodec=h264");

        string Rewrite(int? cap) => RemoteMediaPath.FilterQuery(query, (k, v) => FederationRemoteTranscodeFilter.RewriteQueryValue(k, v, remote, cap, query));

        var capped = Rewrite(20);
        Assert.Contains($"MediaSourceId={remote:N}", capped, StringComparison.Ordinal);
        Assert.Contains("VideoBitrate=18808000", capped, StringComparison.Ordinal);
        Assert.Contains("MaxStreamingBitrate=19000000", capped, StringComparison.Ordinal);

        var uncapped = Rewrite(null);
        Assert.Contains("VideoBitrate=40000000", uncapped, StringComparison.Ordinal);
        Assert.Contains($"MediaSourceId={remote:N}", uncapped, StringComparison.Ordinal);

        var low = RemoteMediaPath.ParseQuery("?VideoBitrate=1000000");
        Assert.Contains("VideoBitrate=1000000", RemoteMediaPath.FilterQuery(low, (k, v) => FederationRemoteTranscodeFilter.RewriteQueryValue(k, v, remote, 20, low)), StringComparison.Ordinal);
    }

    [Fact]
    public void Playlist_AllUrisBecomeAbsoluteGatewayUrls_WithoutCredentials()
    {
        const string master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\nmain.m3u8?DeviceId=d&MediaSourceId=0123456789abcdef0123456789abcdef&ApiKey=SECRET&PlaySessionId=p\n";
        const string variant = "#EXTM3U\n#EXT-X-MAP:URI=\"hls1/main/-1.mp4?ApiKey=SECRET&runtimeTicks=0\"\n#EXTINF:3,\nhls1/main/0.mp4?ApiKey=SECRET&runtimeTicks=0\n#EXT-X-ENDLIST\n";

        static string Map(RemoteMediaPath p, string q) => "https://owner.example/Plugins/Federation/Peer/Play/TOK/" + p.ToNativePath(p.ItemId, p.MediaSourceId) + RemoteMediaPath.FilterQuery(RemoteMediaPath.ParseQuery(q));

        var rewrittenMaster = HlsPlaylistRewriter.Rewrite(master, $"/videos/{Item:N}/master.m3u8", Map);
        var rewrittenVariant = HlsPlaylistRewriter.Rewrite(variant, $"/videos/{Item:N}/main.m3u8", Map);

        Assert.DoesNotContain("SECRET", rewrittenMaster, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", rewrittenVariant, StringComparison.Ordinal);
        Assert.Contains($"https://owner.example/Plugins/Federation/Peer/Play/TOK/videos/{Item:N}/main.m3u8?DeviceId=d", rewrittenMaster, StringComparison.Ordinal);
        Assert.Contains($"URI=\"https://owner.example/Plugins/Federation/Peer/Play/TOK/videos/{Item:N}/hls1/main/-1.mp4?runtimeTicks=0\"", rewrittenVariant, StringComparison.Ordinal);
        Assert.Contains($"\nhttps://owner.example/Plugins/Federation/Peer/Play/TOK/videos/{Item:N}/hls1/main/0.mp4?runtimeTicks=0\n", rewrittenVariant, StringComparison.Ordinal);
        Assert.StartsWith("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\n", rewrittenMaster, StringComparison.Ordinal);
    }

    [Fact]
    public void Playlist_UrisOutsideTheAllowList_AreDropped()
    {
        const string hostile = "#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,URI=\"../../System/Configuration\"\nhttps://evil.example/x.ts\n../../Users\n";

        var rewritten = HlsPlaylistRewriter.Rewrite(hostile, $"/videos/{Item:N}/master.m3u8", (p, q) => "MAPPED");

        Assert.DoesNotContain("MAPPED", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("evil", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("System", rewritten, StringComparison.Ordinal);
        Assert.Contains("URI=\"\"", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void OwnerRegistry_LimitsNewSessionsPerFriend_AndOnlyControlsItsOwn()
    {
        var now = new DateTime(2026, 10, 19, 12, 0, 0, DateTimeKind.Utc);
        var registry = new RemoteTranscodeSessionRegistry { UtcNow = () => now };

        Assert.True(registry.TryTouch("friend-a", "s1", "dev", limit: 2));
        Assert.True(registry.TryTouch("friend-a", "S1", "dev", limit: 2));
        Assert.True(registry.TryTouch("friend-a", "s2", "dev", limit: 2));
        Assert.False(registry.TryTouch("friend-a", "s3", "dev", limit: 2));
        Assert.True(registry.TryTouch("friend-b", "s3", "dev", limit: 2));
        Assert.True(registry.TryTouch("friend-a", "s1", "dev", limit: 2));

        Assert.False(registry.TryPing("friend-b", "s1"));
        Assert.False(registry.TryEnd("friend-b", "s1", out _));
        Assert.True(registry.TryEnd("friend-a", "s1", out var device));
        Assert.Equal("dev", device);

        // A stopped session frees its slot at once, can't be ended or pinged
        // again, but stays known for fetching its conversion log.
        Assert.False(registry.TryEnd("friend-a", "s1", out _));
        Assert.False(registry.TryPing("friend-a", "s1"));
        Assert.False(registry.TryTouch("friend-a", "s1", "dev", limit: 2));
        Assert.True(registry.TryTouch("friend-a", "s3", "dev", limit: 2));
        registry.TryEnd("friend-a", "s3", out _);

        now += RemoteTranscodeSessionRegistry.ActiveWindow + TimeSpan.FromSeconds(1);
        Assert.True(registry.TryTouch("friend-a", "s4", "dev", limit: 2));
        Assert.True(registry.TryTouch("friend-a", "s5", "dev", limit: 2));
    }

    [Fact]
    public void OwnerRegistry_ConcurrentAdmissionNeverExceedsTheLimit()
    {
        var registry = new RemoteTranscodeSessionRegistry();
        var admitted = 0;
        Parallel.For(0, 500, i =>
        {
            if (registry.TryTouch("friend", "session-" + i, "device", limit: 3))
            {
                Interlocked.Increment(ref admitted);
            }
        });

        Assert.Equal(3, admitted);
        Assert.Equal(3, registry.ActiveCount("friend"));
    }

    [Fact]
    public void OwnerRegistry_KnowsTitleAndStartForLogs_OnlyForTheFriendThatStartedIt()
    {
        var now = new DateTime(2026, 10, 20, 15, 42, 0, DateTimeKind.Utc);
        var registry = new RemoteTranscodeSessionRegistry { UtcNow = () => now };
        registry.TryTouch("friend-a", "play", "dev", 0, Item);

        now = now.AddMinutes(2);
        registry.TryTouch("friend-a", "play", "dev", 0, Guid.NewGuid());
        Assert.True(registry.TryGetForLog("friend-a", "PLAY", out var item, out var started));
        Assert.Equal(Item, item);
        Assert.Equal(now.AddMinutes(-2), started);
        Assert.False(registry.TryGetForLog("friend-b", "play", out _, out _));

        registry.TryEnd("friend-a", "play", out _);
        now += RemoteTranscodeSessionRegistry.EndedWindow - TimeSpan.FromMinutes(1);
        registry.TryTouch("friend-a", "other", "dev", 0, Item);
        Assert.True(registry.TryGetForLog("friend-a", "play", out _, out _));
        now += TimeSpan.FromMinutes(2);
        registry.TryTouch("friend-a", "other", "dev", 0, Item);
        Assert.False(registry.TryGetForLog("friend-a", "play", out _, out _));
    }

    [Fact]
    public void ReceiverHandoffs_PingSpacing_PauseChangeAlwaysRelayed_StopOnce()
    {
        var now = new DateTime(2026, 10, 19, 12, 0, 0, DateTimeKind.Utc);
        var handoffs = new RemoteTranscodeHandoffs { UtcNow = () => now };
        handoffs.Record("p1", "friend");

        Assert.Equal("friend", handoffs.TakePing("p1", false));
        Assert.Null(handoffs.TakePing("p1", false));
        Assert.Equal("friend", handoffs.TakePing("p1", true));
        now += RemoteTranscodeHandoffs.PingSpacing;
        Assert.Equal("friend", handoffs.TakePing("p1", true));
        Assert.Null(handoffs.TakePing("unknown", false));

        Assert.Equal("friend", handoffs.TakeStop("P1"));
        Assert.Null(handoffs.TakeStop("p1"));
    }

    [Fact]
    public void Capability_LearnedFromTokens_BacksOffAfterRefusal()
    {
        PeerTranscodeCapability.Reset();
        var now = new DateTime(2026, 10, 19, 12, 0, 0, DateTimeKind.Utc);
        PeerTranscodeCapability.UtcNow = () => now;
        try
        {
            Assert.False(PeerTranscodeCapability.IsAvailable("cap-test"));
            PeerTranscodeCapability.Record("cap-test", true);
            Assert.True(PeerTranscodeCapability.IsAvailable("cap-test"));
            PeerTranscodeCapability.RecordRefusal("cap-test");
            Assert.False(PeerTranscodeCapability.IsAvailable("cap-test"));
            now += PeerTranscodeCapability.RefusalBackoff;
            Assert.True(PeerTranscodeCapability.IsAvailable("cap-test"));
            PeerTranscodeCapability.Record("cap-test", false);
            Assert.False(PeerTranscodeCapability.IsAvailable("cap-test"));
        }
        finally
        {
            PeerTranscodeCapability.UtcNow = () => DateTime.UtcNow;
            PeerTranscodeCapability.Reset();
        }
    }

    [Fact]
    public void Grants_ArePerViewer_AndTokenParsesFromDirectPath()
    {
        var viewer = Guid.NewGuid();
        var other = Guid.NewGuid();
        var item = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var token = PeerPlaybackGrants.TokenFromDirectPath($"https://owner.example/Plugins/Federation/DirectStream/{remote:N}?token=ABC123&capMbps=20");
        Assert.Equal("ABC123", token);
        Assert.Null(PeerPlaybackGrants.TokenFromDirectPath("http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=x"));

        using var plugin = new RealPluginInstance();
        PeerPlaybackGrants.Record(viewer, item, item.ToString("N"), RegisterOwner(plugin), remote, token!);

        Assert.Equal("ABC123", PeerPlaybackGrants.Find(viewer, item, null)!.Token);
        Assert.Equal("ABC123", PeerPlaybackGrants.Find(viewer, item, item.ToString("D"))!.Token);
        Assert.Null(PeerPlaybackGrants.Find(other, item, null));
        PeerPlaybackGrants.Forget(viewer, item, null);
        Assert.Null(PeerPlaybackGrants.Find(viewer, item, null));
    }

    [Fact]
    public void RedactedStreams_KeepFfmpegInputIndexes_WithAnExternalSubtitle()
    {
        // Jellyfin numbers a sidecar subtitle first (0) and the file's own streams
        // after it (1, 2), then maps to ffmpeg input indexes by counting streams
        // that share a Path. Nulling every Path made the sidecar count as part of
        // the file: ffmpeg was asked for 0:1/0:2 of a two-stream file.
        var streams = new List<MediaBrowser.Model.Entities.MediaStream>
        {
            new() { Index = 0, Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, IsExternal = true, Path = "/owner/movies/x.en.srt" },
            new() { Index = 1, Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Path = "/owner/movies/x.mkv" },
            new() { Index = 2, Type = MediaBrowser.Model.Entities.MediaStreamType.Audio, Path = "/owner/movies/x.mkv" },
        };

        streams.ForEach(FederationLibraryManager.RedactStreamPath);

        Assert.All(streams, s => Assert.DoesNotContain("/owner", s.Path ?? string.Empty, StringComparison.Ordinal));
        Assert.Equal(0, MediaBrowser.Controller.MediaEncoding.EncodingHelper.FindIndex(streams, streams[1]));
        Assert.Equal(1, MediaBrowser.Controller.MediaEncoding.EncodingHelper.FindIndex(streams, streams[2]));
    }

    [Fact]
    public async Task DirectLinkBodyFailure_FallsBackToTheFriendWithACompletePlaylist()
    {
        var filter = new FederationRemoteTranscodeFilter(
            null!, null!, null!, null!, null!, null!, new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance)
        {
            LinkClientOverride = _ => new System.Net.Http.HttpClient(new FailingLinkHandler()),
            Send = (_, _) =>
            {
                var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent("#EXTM3U\n#EXT-X-ENDLIST\n", System.Text.Encoding.UTF8, "application/vnd.apple.mpegurl")
                };
                return Task.FromResult(response);
            }
        };
        using var plugin = new RealPluginInstance();
        var handoff = new FederationRemoteTranscodeFilter.Handoff(
            "https://owner.example/Plugins/Federation/Peer/Play/token/videos/0123456789abcdef0123456789abcdef/main.m3u8",
            "owner", "Owner", Guid.NewGuid(), Source.ToString("N"), "https://owner.example",
            RemoteMediaKind.HlsVariant, "https://receiver.example", false) { Origin = RegisterOwner(plugin) };

        var (result, status) = await filter.FetchAsync(handoff, true, "/relay", CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, status);
        var file = Assert.IsType<Microsoft.AspNetCore.Mvc.FileContentResult>(result);
        Assert.Equal("#EXTM3U\n#EXT-X-ENDLIST\n", System.Text.Encoding.UTF8.GetString(file.FileContents));
    }

    [Fact]
    public async Task PeerConnectionFailure_RetriesOnAFreshConnection()
    {
        var connectionClose = new List<bool>();
        var filter = new FederationRemoteTranscodeFilter(
            null!, null!, null!, null!, null!, null!, new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance)
        {
            Send = (request, _) =>
            {
                connectionClose.Add(request.Headers.ConnectionClose == true);
                if (connectionClose.Count == 1)
                {
                    throw new System.Net.Http.HttpRequestException("connection reset");
                }

                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent("#EXTM3U\n#EXT-X-ENDLIST\n", System.Text.Encoding.UTF8, "application/vnd.apple.mpegurl")
                });
            }
        };
        using var plugin = new RealPluginInstance();
        var handoff = new FederationRemoteTranscodeFilter.Handoff(
            "https://owner.example/Plugins/Federation/Peer/Play/token/videos/0123456789abcdef0123456789abcdef/main.m3u8",
            "owner", "Owner", Guid.NewGuid(), Source.ToString("N"), "https://owner.example",
            RemoteMediaKind.HlsVariant, "https://receiver.example", false) { Origin = RegisterOwner(plugin) };

        var (result, status) = await filter.FetchAsync(handoff, true, "/relay", CancellationToken.None);

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.Equal(new[] { false, true }, connectionClose);
        var file = Assert.IsType<Microsoft.AspNetCore.Mvc.FileContentResult>(result);
        Assert.Equal("#EXTM3U\n#EXT-X-ENDLIST\n", System.Text.Encoding.UTF8.GetString(file.FileContents));
    }

    [Fact]
    public async Task PeerPersistentConnectionFailure_Returns502AfterOneRetry()
    {
        var attempts = 0;
        var filter = new FederationRemoteTranscodeFilter(
            null!, null!, null!, null!, null!, null!, new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance)
        {
            Send = (_, _) =>
            {
                attempts++;
                throw new System.Net.Http.HttpRequestException("connection reset");
            }
        };
        using var plugin = new RealPluginInstance();
        var handoff = new FederationRemoteTranscodeFilter.Handoff(
            "https://owner.example/Plugins/Federation/Peer/Play/token/videos/0123456789abcdef0123456789abcdef/main.m3u8",
            "owner", "Owner", Guid.NewGuid(), Source.ToString("N"), "https://owner.example",
            RemoteMediaKind.HlsVariant, "https://receiver.example", false) { Origin = RegisterOwner(plugin) };

        var (result, status) = await filter.FetchAsync(handoff, true, "/relay", CancellationToken.None);

        Assert.Equal(StatusCodes.Status502BadGateway, status);
        Assert.Null(result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task PeerHttpError_IsNotRetried()
    {
        var attempts = 0;
        var filter = new FederationRemoteTranscodeFilter(
            null!, null!, null!, null!, null!, null!, new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance)
        {
            Send = (_, _) =>
            {
                attempts++;
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.BadGateway));
            }
        };
        using var plugin = new RealPluginInstance();
        var handoff = new FederationRemoteTranscodeFilter.Handoff(
            "https://owner.example/Plugins/Federation/Peer/Play/token/videos/0123456789abcdef0123456789abcdef/main.m3u8",
            "owner", "Owner", Guid.NewGuid(), Source.ToString("N"), "https://owner.example",
            RemoteMediaKind.HlsVariant, "https://receiver.example", false) { Origin = RegisterOwner(plugin) };

        var (result, status) = await filter.FetchAsync(handoff, true, "/relay", CancellationToken.None);

        Assert.Equal(StatusCodes.Status502BadGateway, status);
        Assert.Null(result);
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PlaylistLinkSharesOneDeadlineWithAddressAndHonoursRefusal(bool refuse, bool cancel)
    {
        using var plugin = new RealPluginInstance();
        using var stop = new CancellationTokenSource();
        using var link = new System.Net.Http.HttpClient(new SilentPlaylistLink(refuse, cancel ? stop : null));
        var calls = 0;
        var filter = new FederationRemoteTranscodeFilter(null!, null!, null!, null!, null!, null!, new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance)
        {
            LinkClientOverride = _ => link,
            PlaylistLinkWait = TimeSpan.FromMilliseconds(35),
            Send = (request, token) =>
            {
                calls++;
                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent("#EXTM3U\n#EXT-X-ENDLIST\n")
                });
            }
        };
        var handoff = new FederationRemoteTranscodeFilter.Handoff(
            "https://owner.example/Plugins/Federation/Peer/Play/token/videos/0123456789abcdef0123456789abcdef/main.m3u8",
            "owner", "Owner", Guid.NewGuid(), Source.ToString("N"), "https://owner.example",
            RemoteMediaKind.HlsVariant, "https://receiver.example", false) { Origin = RegisterOwner(plugin) };
        var fetch = filter.FetchAsync(handoff, true, "/relay", stop.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        else Assert.Equal(refuse ? 403 : 200, (await fetch.WaitAsync(TimeSpan.FromSeconds(2))).Status);
        Assert.Equal(cancel || refuse ? 0 : 1, calls);
    }

    [Theory]
    [InlineData("starting", 200, 2)]
    [InlineData("busy", 503, 3)]
    [InlineData("retry-after", 503, 1)]
    [InlineData("refused", 503, 1)]
    [InlineData("denied", 403, 1)]
    [InlineData("limit", 429, 1)]
    [InlineData("cancelled", 0, 1)]
    [InlineData("removed", 409, 1)]
    public async Task OnlyTransientMasterStartupRetriesWithinTheOriginalSession(string scenario, int expected, int attempts)
    {
        using var plugin = new RealPluginInstance();
        using var stop = new CancellationTokenSource();
        var calls = new List<Uri>();
        var filter = new FederationRemoteTranscodeFilter(null!, null!, null!, null!, null!, null!, new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance)
        {
            Send = (request, _) =>
            {
                calls.Add(request.RequestUri!);
                var status = scenario switch
                {
                    "denied" => 403, "limit" => 429, "starting" when calls.Count > 1 => 200, _ => 503
                };
                var reply = new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)status)
                    { Content = new System.Net.Http.StringContent("#EXTM3U\n#EXT-X-ENDLIST\n") };
                if (scenario == "retry-after") reply.Headers.RetryAfter = new(TimeSpan.FromSeconds(60));
                if (scenario == "refused") reply.Headers.TryAddWithoutValidation(FriendDataLimits.RefusalHeader, "data");
                if (scenario == "cancelled") stop.Cancel();
                if (scenario == "removed") plugin.Configuration.RemoteServers.Clear();
                return Task.FromResult(reply);
            }
        };
        var handoff = new FederationRemoteTranscodeFilter.Handoff(
            "https://owner.example/Plugins/Federation/Peer/Play/token/videos/0123456789abcdef0123456789abcdef/master.m3u8?PlaySessionId=test",
            "owner", "Owner", Guid.NewGuid(), Source.ToString("N"), "https://owner.example",
            RemoteMediaKind.HlsMaster, "https://receiver.example", false) { Origin = RegisterOwner(plugin) };
        var result = filter.FetchAsync(handoff, true, "/relay", stop.Token);
        if (scenario == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
        else Assert.Equal(expected, (await result).Status);
        Assert.Equal(attempts, calls.Count);
        Assert.Single(calls.Distinct());
    }

    [Fact]
    public void ReturningToHigherQualityUsesFreshEncoderFilesAndRetriesReuseThem()
    {
        var gateway = new FederationRemoteTranscodeGateway(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeGateway>.Instance);
        var item = Guid.NewGuid();
        Assert.Null(gateway.SegmentAgent(item, null, "play", null));
        var low = gateway.SegmentAgent(item, null, "play", 2);
        Assert.Equal(low, gateway.SegmentAgent(item, null, "play", 2));
        var high = gateway.SegmentAgent(item, null, "play", null);
        Assert.NotNull(high);
        Assert.NotEqual(low, high);
        Assert.Equal(high, gateway.SegmentAgent(item, null, "play", null));
        Assert.NotEqual(low, gateway.SegmentAgent(item, null, "play", 2));
        Assert.Null(gateway.SegmentAgent(item, null, "another", null));
        Assert.Null(gateway.SegmentAgent(item, Guid.NewGuid(), "play", null));
    }

    private sealed class SilentPlaylistLink(bool refuse, CancellationTokenSource? stop) : System.Net.Http.HttpMessageHandler
    {
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
        {
            stop?.Cancel();
            if (!refuse) await Task.Delay(Timeout.Infinite, token);
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden);
        }
    }

    private sealed class FailingLinkHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new FailingBodyContent() });
    }

    private sealed class FailingBodyContent : System.Net.Http.HttpContent
    {
        protected override Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context)
            => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 100;
            return true;
        }

        protected override Task<System.IO.Stream> CreateContentReadStreamAsync()
            => Task.FromResult<System.IO.Stream>(new FailingBodyStream());
    }

    private sealed class FailingBodyStream : System.IO.MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new System.IO.IOException("link body dropped"));
    }

    [Fact]
    public async Task SharedSegment_SlowCompletion_IsReusedImmediately_AndExpiresAfterDeliveryKeep()
    {
        var now = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
        FederationRemoteTranscodeGateway.SharedSegmentUtcNow = () => now;
        try
        {
            var gateway = new FederationRemoteTranscodeGateway(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeGateway>.Instance);
            var delivered = new FederationRemoteTranscodeGateway.SharedSegment(200, "video/mp2t", new byte[] { 1, 2, 3 });
            var slowFetch = new TaskCompletionSource<FederationRemoteTranscodeGateway.SharedSegment?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            Task<FederationRemoteTranscodeGateway.SharedSegment?> Fetch()
            {
                calls++;
                return calls == 1
                    ? slowFetch.Task
                    : Task.FromResult<FederationRemoteTranscodeGateway.SharedSegment?>(null);
            }

            var url = "http://loopback.invalid/slow-" + Guid.NewGuid().ToString("N");
            var first = gateway.GetSharedSegmentAsync(url, Fetch);

            // Older than the one-minute delivery retention, but still converting:
            // the in-flight entry must not be evicted or restarted.
            now += TimeSpan.FromMinutes(2);
            Assert.Same(first, gateway.GetSharedSegmentAsync(url, Fetch));
            Assert.Equal(1, calls);

            slowFetch.SetResult(delivered);
            Assert.Same(delivered, await first);

            // Completion, not the two-minutes-earlier fetch start, begins the
            // retry-retention window. The immediate retry joins the same result.
            Assert.Same(first, gateway.GetSharedSegmentAsync(url, Fetch));
            Assert.Equal(1, calls);

            now += TimeSpan.FromMinutes(1);
            Assert.Same(first, gateway.GetSharedSegmentAsync(url, Fetch));
            now += TimeSpan.FromTicks(1);
            Assert.NotSame(first, gateway.GetSharedSegmentAsync(url, Fetch));
            Assert.Equal(2, calls);
        }
        finally
        {
            FederationRemoteTranscodeGateway.SharedSegmentUtcNow = () => DateTime.UtcNow;
        }
    }

    [Fact]
    public async Task SharedSegment_InProgressEntry_IsPreservedPastDeliveryKeep()
    {
        var now = new DateTime(2026, 10, 24, 13, 0, 0, DateTimeKind.Utc);
        FederationRemoteTranscodeGateway.SharedSegmentUtcNow = () => now;
        try
        {
            var gateway = new FederationRemoteTranscodeGateway(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeGateway>.Instance);
            var pending = new TaskCompletionSource<FederationRemoteTranscodeGateway.SharedSegment?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            Task<FederationRemoteTranscodeGateway.SharedSegment?> Fetch()
            {
                calls++;
                return pending.Task;
            }

            var url = "http://loopback.invalid/pending-" + Guid.NewGuid().ToString("N");
            var first = gateway.GetSharedSegmentAsync(url, Fetch);
            now += TimeSpan.FromHours(1);

            Assert.Same(first, gateway.GetSharedSegmentAsync(url, Fetch));
            Assert.Equal(1, calls);
            pending.SetResult(null);
            Assert.Null(await first);
        }
        finally
        {
            FederationRemoteTranscodeGateway.SharedSegmentUtcNow = () => DateTime.UtcNow;
        }
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(256, 4)]
    [InlineData(1024, 16)]
    [InlineData(4096, 64)]
    [InlineData(32768, 96)]
    public void SegmentBudgetTracksRuntimeLimitAndCapsLargeServers(int availableMiB, int expectedMiB)
        => Assert.Equal(expectedMiB * 1024 * 1024, FederationRemoteTranscodeGateway.SegmentBudget(availableMiB * 1024L * 1024));

    [Fact]
    public async Task SharedSegments_FullCacheAdmitsSeekAndKeepsBothActiveFetches()
    {
        var gateway = new FederationRemoteTranscodeGateway(Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeGateway>.Instance);
        var prefix = "http://loopback.invalid/" + Guid.NewGuid().ToString("N");
        var delivered = new FederationRemoteTranscodeGateway.SharedSegment(200, "video/mp2t", [1]);
        Task<FederationRemoteTranscodeGateway.SharedSegment?> Ready() => Task.FromResult<FederationRemoteTranscodeGateway.SharedSegment?>(delivered);
        await gateway.GetSharedSegmentAsync(prefix + "/1", Ready);
        await gateway.GetSharedSegmentAsync(prefix + "/2", Ready);
        var pending = new TaskCompletionSource<FederationRemoteTranscodeGateway.SharedSegment?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<FederationRemoteTranscodeGateway.SharedSegment?> Start()
        {
            calls++;
            return pending.Task;
        }

        var seek = gateway.GetSharedSegmentAsync(prefix + "/50", Start);
        var next = gateway.GetSharedSegmentAsync(prefix + "/51", Start);
        try
        {
            await gateway.GetSharedSegmentAsync(prefix + "/52", Ready);
            Assert.Same(seek, gateway.GetSharedSegmentAsync(prefix + "/50", Start));
            Assert.Same(next, gateway.GetSharedSegmentAsync(prefix + "/51", Start));
            Assert.Equal(2, calls);
        }
        finally
        {
            pending.SetResult(delivered);
            await Task.WhenAll(seek, next);
        }
    }

    [Fact]
    public async Task SharedSegments_UniqueUrls_AreCountBounded()
    {
        var gateway = new FederationRemoteTranscodeGateway(Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeGateway>.Instance);
        for (var i = 0; i < 40; i++)
        {
            var segment = new FederationRemoteTranscodeGateway.SharedSegment(200, "video/mp2t", new byte[1024]);
            await gateway.GetSharedSegmentAsync("http://loopback.invalid/bounded-" + Guid.NewGuid().ToString("N"), () => Task.FromResult<FederationRemoteTranscodeGateway.SharedSegment?>(segment));
        }

        var field = typeof(FederationRemoteTranscodeGateway).GetField("SharedSegments", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var cache = (System.Collections.IDictionary)field!.GetValue(null)!;
        Assert.True(cache.Count <= 2, "Shared segment cache grew to " + cache.Count + " entries");
    }
}

public class RemoteTranscodeFilterOrderTests
{
    [Fact]
    public async Task SegmentOfLocalPlay_SkipsTheFriendLookup()
    {
        // Strict mocks: any ResolveAsync work (library or auth lookup) would throw and be swallowed,
        // so assert on the verifiable calls instead.
        var library = new Moq.Mock<MediaBrowser.Controller.Library.ILibraryManager>(Moq.MockBehavior.Strict);
        var auth = new Moq.Mock<MediaBrowser.Controller.Net.IAuthorizationContext>(Moq.MockBehavior.Strict);
        var filter = new FederationRemoteTranscodeFilter(
            auth.Object,
            Moq.Mock.Of<MediaBrowser.Controller.Library.IUserManager>(),
            library.Object,
            Moq.Mock.Of<MediaBrowser.Controller.Library.IMediaSourceManager>(),
            null!,
            null!,
            new RemoteTranscodeHandoffs(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeFilter>.Instance);

        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = $"/videos/{Guid.NewGuid()}/hls1/main/0.ts";
        http.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString("?PlaySessionId=local1");
        var descriptor = new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor
        {
            RouteValues = new Dictionary<string, string?> { ["controller"] = "DynamicHls", ["action"] = "GetHlsVideoSegment" }
        };
        var context = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            new Microsoft.AspNetCore.Mvc.ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), descriptor),
            new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
            new Dictionary<string, object?>(),
            new object());

        var nextCalled = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            nextCalled = true;
            return Task.FromResult(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(context, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new object()));
        });

        Assert.True(nextCalled);
        Assert.Null(context.Result);
        library.VerifyNoOtherCalls();
        auth.VerifyNoOtherCalls();
    }
}

public class RemoteTranscodeLimitKeyTests
{
    [Fact]
    public void MissingPlaySessionId_IsStillCountedWhenALimitIsSet()
    {
        var item = Guid.NewGuid();
        var registry = new RemoteTranscodeSessionRegistry();
        var k1 = RemoteMediaPath.SessionKeyForLimit(null, "dev1", item, 1);
        Assert.NotNull(k1);
        Assert.True(registry.TryTouch("friend", k1!, "dev1", 1, item));

        // Same play's next request joins it; a different play is over the limit of 1.
        Assert.True(registry.TryTouch("friend", RemoteMediaPath.SessionKeyForLimit(null, "dev1", item, 1)!, "dev1", 1, item));
        Assert.False(registry.TryTouch("friend", RemoteMediaPath.SessionKeyForLimit(null, "dev2", item, 1)!, "dev2", 1, item));
    }

    [Fact]
    public void NoLimit_MissingPlaySessionId_IsNotTracked()
        => Assert.Null(RemoteMediaPath.SessionKeyForLimit(null, "d", Guid.NewGuid(), 0));

    [Fact]
    public void PlaySessionId_IsUsedAsIs()
        => Assert.Equal("abc", RemoteMediaPath.SessionKeyForLimit("abc", "d", Guid.NewGuid(), 3));
}
