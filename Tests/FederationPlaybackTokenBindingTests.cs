using System;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Pins the friendship binding on item-scoped playback tokens (0.0.78): a token
/// minted through a friend's <c>PlaybackToken</c> request carries that friend's
/// federation id, so stream-time validation can reject tokens whose minting
/// friendship no longer exists. Before this, an item token minted just before an
/// unfriend kept authorizing streams for up to 24 hours after the relationship
/// was removed.
/// </summary>
public class FederationPlaybackTokenBindingTests
{
    [Fact]
    public void Tokens_SurviveARestart_AndTheFileHoldsNoUsableToken()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "fed-tokens-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var before = new FederationPlaybackTokenService(path);
            var token = before.Issue("item-1", "friend-a", FederationTokenPurpose.Playback, "viewer-1");
            before.Save();

            Assert.DoesNotContain(token, System.IO.File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);

            var after = new FederationPlaybackTokenService(path);
            Assert.True(after.TryValidate(token, "item-1", out var federationId, out var purpose, out var viewer));
            Assert.Equal("friend-a", federationId);
            Assert.Equal(FederationTokenPurpose.Playback, purpose);
            Assert.Equal("viewer-1", viewer);
            Assert.False(after.TryValidate(token, "item-2", out _));

            System.IO.File.WriteAllText(path, "not json");
            Assert.False(new FederationPlaybackTokenService(path).TryValidate(token, "item-1", out _));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void LinkedGrants_AreNotNativeAndCannotBeReusedForAnotherLinkAfterRestart()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var before = new FederationPlaybackTokenService(path);
            Assert.True(before.TryIssue("item", "peer", FederationTokenPurpose.Playback, "viewer", out var first, out _, "first"));
            Assert.True(before.TryIssue("item", "peer", FederationTokenPurpose.Playback, "viewer", out var second, out _, "second"));
            Assert.NotEqual(first, second);
            Assert.NotEqual(first, before.Issue("item", "peer", FederationTokenPurpose.Playback, "viewer"));
            before.Save();
            using var after = new FederationPlaybackTokenService(path);
            Assert.False(after.TryValidate(first, "item", out _));
            Assert.True(after.TryReadScope(first, "item", out var friend, out var purpose, out var viewer, out var scope));
            Assert.Equal(("peer", FederationTokenPurpose.Playback, "viewer", "first"), (friend, purpose, viewer, scope));
            Assert.False(after.TryReadScope(first, "different", out _, out _, out _, out _));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void Issue_BindsTokenToMintingFriend_TryValidateReturnsIt()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a");

        Assert.True(service.TryValidate(token, "ITEM-1", out var federationId));
        Assert.Equal("friend-a", federationId);
    }

    [Fact]
    public void TryValidate_WrongItem_Fails_EvenForMintingFriend()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a");

        Assert.False(service.TryValidate(token, "item-2", out _));
    }

    [Fact]
    public void TryValidate_UnknownToken_Fails()
    {
        var service = new FederationPlaybackTokenService();

        Assert.False(service.TryValidate("no-such-token", "item-1", out var federationId));
        Assert.Null(federationId);
    }

    [Fact]
    public void Issue_WithBulkDownloadPurpose_PreservesPurpose()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a", FederationTokenPurpose.BulkDownload);

        Assert.True(service.TryValidate(token, "item-1", out var federationId, out var purpose));
        Assert.Equal("friend-a", federationId);
        Assert.Equal(FederationTokenPurpose.BulkDownload, purpose);
    }

    [Fact]
    public void Issue_DefaultPurpose_RemainsPlaybackForOlderCallers()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a");

        Assert.True(service.TryValidate(token, "item-1", out _, out var purpose));
        Assert.Equal(FederationTokenPurpose.Playback, purpose);
    }

    [Fact]
    public void Issue_UserScopedPlayback_PreservesUserForStreamTimeRecheck()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a", FederationTokenPurpose.Playback, "viewer-7");

        Assert.True(service.TryValidate(token, "item-1", out _, out _, out var remoteUserId));
        Assert.Equal("viewer-7", remoteUserId);
    }

    [Fact]
    public void OrdinaryDownloads_AreLimitedByDistinctItemEvenWhenCallerSplitsRequests()
    {
        var service = new FederationPlaybackTokenService();

        Assert.True(service.TryReserveOrdinaryDownload("friend-a", "item-1", out _));
        Assert.True(service.TryReserveOrdinaryDownload("friend-a", "item-2", out _));
        Assert.True(service.TryReserveOrdinaryDownload("friend-a", "item-3", out _));
        Assert.True(service.TryReserveOrdinaryDownload("friend-a", "item-1", out _));
        Assert.False(service.TryReserveOrdinaryDownload("friend-a", "item-4", out var retryAfter));
        Assert.True(retryAfter > TimeSpan.Zero);

        // Limits belong to the source-side friendship, not the entire server.
        Assert.True(service.TryReserveOrdinaryDownload("friend-b", "item-4", out _));
    }

    [Fact]
    public void DownloadTokens_AreShorterLivedThanPlaybackTokens()
    {
        Assert.True(
            FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Download)
            < FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Playback));
        Assert.Equal(
            FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Download),
            FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.BulkDownload));
        Assert.Equal(
            FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Playback),
            FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Image));
    }

    [Fact]
    public void ImageToken_DoesNotAuthorizeDirectStream()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a", FederationTokenPurpose.Image);

        Assert.True(service.TryValidate(token, "item-1", out _, out var purpose));
        Assert.Equal(FederationTokenPurpose.Image, purpose);
        Assert.False(FederationPlaybackTokenService.AllowsDirectStream(purpose, download: false));
        Assert.False(FederationPlaybackTokenService.AllowsDirectStream(purpose, download: true));
        Assert.True(FederationPlaybackTokenService.AllowsDirectImage(purpose));
    }

    [Fact]
    public void PlaybackToken_DoesNotAuthorizeImages()
    {
        var service = new FederationPlaybackTokenService();
        var token = service.Issue("item-1", "friend-a");

        Assert.True(service.TryValidate(token, "item-1", out _, out var purpose));
        Assert.True(FederationPlaybackTokenService.AllowsDirectStream(purpose, download: false));
        Assert.False(FederationPlaybackTokenService.AllowsDirectImage(purpose));
    }

    [Fact]
    public void Issue_SameScope_ReusesTokenWithoutConsumingMintBudget()
    {
        var service = new FederationPlaybackTokenService();
        var first = service.Issue("item-1", "friend-a", FederationTokenPurpose.Image);
        for (var i = 0; i < 2000; i++)
        {
            Assert.Equal(first, service.Issue("item-1", "friend-a", FederationTokenPurpose.Image));
        }

        Assert.True(service.TryValidate(first, "item-1", out _, out var purpose));
        Assert.Equal(FederationTokenPurpose.Image, purpose);
    }

    [Fact]
    public void TryIssue_DistinctScopes_RateLimitsFriend()
    {
        var service = new FederationPlaybackTokenService();
        for (var i = 0; i < 600; i++)
        {
            Assert.True(service.TryIssue("item-" + i, "friend-a", FederationTokenPurpose.Image, null, out _, out _));
        }

        Assert.False(service.TryIssue("item-overflow", "friend-a", FederationTokenPurpose.Image, null, out var token, out var retryAfter));
        Assert.Null(token);
        Assert.True(retryAfter > TimeSpan.Zero);
    }

    [Fact]
    public void SessionToken_IsNotItemScoped_SoClientDirectPathsMustNotUseIt()
    {
        // A session token validates for any item the user can currently see.
        // Direct-mode client Path therefore must mint an item-scoped playback
        // token instead; swapping itemId on that Path is rejected below.
        var sessions = new FederationUserSessionTokenService();
        var playback = new FederationPlaybackTokenService();
        var sessionToken = sessions.Issue("friend-a", "viewer-7");
        var playbackToken = playback.Issue("item-1", "friend-a");

        Assert.True(sessions.TryValidate(sessionToken, out _, out _));
        Assert.False(playback.TryValidate(sessionToken, "item-1", out _));
        Assert.False(playback.TryValidate(sessionToken, "item-2", out _));
        Assert.False(playback.TryValidate(playbackToken, "item-2", out _));
        Assert.True(playback.TryValidate(playbackToken, "item-1", out _, out var purpose));
        Assert.True(FederationPlaybackTokenService.AllowsDirectStream(purpose, download: false));
    }
}
