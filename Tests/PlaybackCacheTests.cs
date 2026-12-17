using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackCacheTests
{
    [Fact]
    public void OnlyElevatedSettingsCanOptInAndSetABoundedBudget()
    {
        using var plugin = new RealPluginInstance();
        var controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
        var get = typeof(FederationController).GetMethod("GetPlaybackCacheSettings");
        var set = typeof(FederationController).GetMethod("SetPlaybackCacheSettings");
        Assert.NotNull(get);
        Assert.NotNull(set);
        Assert.Equal("RequiresElevation", get.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal("RequiresElevation", set.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(0, plugin.Configuration.PlaybackCacheMiB);
        Assert.False(plugin.Configuration.PlaybackCacheNextEpisode);
        Assert.IsType<BadRequestResult>(controller.SetPlaybackCacheSettings(new(0, true)));
        Assert.IsType<BadRequestResult>(controller.SetPlaybackCacheSettings(new(999)));
        Assert.IsType<BadRequestResult>(controller.SetPlaybackCacheSettings(new(null)));
        Assert.IsType<OkObjectResult>(controller.SetPlaybackCacheSettings(new(8)));
        Assert.Equal(8, plugin.Configuration.PlaybackCacheMiB);
        Assert.False(plugin.Configuration.PlaybackCacheNextEpisode);
        Assert.IsType<OkObjectResult>(controller.SetPlaybackCacheSettings(new(8, true)));
        Assert.True(plugin.Configuration.PlaybackCacheNextEpisode);
        var stale = ConfigurationUpdate.Merge(new JsonObject { ["playbackCacheMiB"] = 64, ["playbackCacheNextEpisode"] = false }, plugin.Configuration);
        Plugin.Instance!.UpdateConfigurationPreservingHiddenItems(stale);
        Assert.Equal(8, plugin.Configuration.PlaybackCacheMiB);
        Assert.True(plugin.Configuration.PlaybackCacheNextEpisode);
        Assert.IsType<OkObjectResult>(controller.SetPlaybackCacheSettings(new(0)));
        Assert.Equal(0, plugin.Configuration.PlaybackCacheMiB);
        Assert.False(plugin.Configuration.PlaybackCacheNextEpisode);
    }
}
