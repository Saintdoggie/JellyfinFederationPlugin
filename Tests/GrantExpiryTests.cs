using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class GrantExpiryTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(FederationTokenPurpose.Image)]
    [InlineData(FederationTokenPurpose.Playback)]
    [InlineData(FederationTokenPurpose.Download)]
    public void ReusedGrantReportsItsOriginalDeadline(FederationTokenPurpose purpose)
    {
        var clock = new Clock();
        using var owner = new FederationPlaybackTokenService(null) { GrantClock = clock };
        Assert.True(owner.TryIssueWithExpiry("movie", "peer", purpose, "user", out var first, out _, out var deadline));
        clock.Now = new DateTimeOffset(deadline).AddMinutes(-6);
        Assert.True(owner.TryIssueWithExpiry("movie", "peer", purpose, "user", out var reused, out _, out var reported));
        Assert.Equal(first, reused);
        Assert.Equal(deadline, reported);
        clock.Now = new DateTimeOffset(deadline);
        Assert.False(owner.TryValidate(first, "movie", out _));
        Assert.True(owner.TryIssueWithExpiry("movie", "peer", purpose, "user", out var next, out _, out var renewed));
        Assert.NotEqual(first, next);
        Assert.True(renewed > deadline);
    }

    [Fact]
    public void NewPlayNearExpiryRotatesTheGrantWithoutBreakingAnActivePlay()
    {
        var clock = new Clock();
        using var owner = new FederationPlaybackTokenService(null) { GrantClock = clock };
        string Mint() => owner.Issue("item", "friend", FederationTokenPurpose.Playback, "viewer");
        var earlier = Mint();
        clock.Now = clock.Now.AddHours(24).AddSeconds(-15);
        var fresh = Mint();
        Assert.NotEqual(earlier, fresh);
        Assert.True(owner.TryValidate(earlier, "item", out _));
        Assert.True(owner.TryValidate(fresh, "item", out _));
        Assert.Equal(fresh, Mint());
        clock.Now = clock.Now.AddSeconds(16);
        Assert.False(owner.TryValidate(earlier, "item", out _));
        Assert.Equal(fresh, Mint());
    }

    [Fact]
    public void ShortNewGrantWorksAtCapacityAndOldestIsRetiredAcrossRestart()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "grants.json");
            var item = Guid.NewGuid().ToString("N");
            string first;
            using (var initial = new FederationPlaybackTokenService(path))
                first = initial.Issue(item, "one");
            var saved = JsonSerializer.Deserialize<JsonElement[]>(File.ReadAllBytes(path))!.Single();
            using (var output = File.Create(path))
            using (var json = new Utf8JsonWriter(output))
            {
                json.WriteStartArray();
                saved.WriteTo(json);
                for (int i = 1; i < 20000; i++)
                    JsonSerializer.Serialize(json, new { Key = i.ToString("X64"), RemoteItemId = item,
                        FederationId = "other", ExpiresUtc = DateTime.UtcNow.AddHours(25) });
                json.WriteEndArray();
            }

            string fresh;
            using (var service = new FederationPlaybackTokenService(path))
            {
                Assert.True(service.TryValidate(first, item, out _));
                fresh = service.Issue(item, "one", FederationTokenPurpose.Download);
                Assert.True(service.TryValidate(fresh, item, out _, out var purpose));
                Assert.Equal(FederationTokenPurpose.Download, purpose);
                Assert.False(service.TryValidate(first, item, out _));
            }
            Assert.DoesNotContain(fresh, File.ReadAllText(path));
            using var reopened = new FederationPlaybackTokenService(path);
            Assert.True(reopened.TryValidate(fresh, item, out _));
            Assert.False(reopened.TryValidate(first, item, out _));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task ConcurrentIssuanceSharesOnlyTheExactScope()
    {
        using var service = new FederationPlaybackTokenService(null);
        var item = Guid.NewGuid().ToString("N");
        var issued = await Task.WhenAll(Enumerable.Range(0, 128).Select(i => Task.Run(() =>
            service.Issue(item, "friend", FederationTokenPurpose.Playback, (i % 4).ToString()))));
        Assert.Equal(4, issued.Distinct().Count());
        foreach (var (value, i) in issued.Select((x, n) => (x, n)))
        {
            Assert.True(service.TryValidate(value, item, out _, out _, out var viewer));
            Assert.Equal((i % 4).ToString(), viewer);
        }
    }
}
