using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PrivateStateTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private string PathFor(string name) => Path.Combine(_folder.FullName, name);
    public void Dispose() => _folder.Delete(true);

    [Fact]
    public void FailedReplacementPreservesOldContentsAndOnlyRemovesItsOwnTemporaryFile()
    {
        string path = PathFor("queue.json");
        File.WriteAllText(path + ".tmp", "leftover");
        PrivateState.Save(path, new[] { 5, 6 });
        Assert.Throws<IOException>(() => PrivateState.Replace(path, stream =>
        {
            stream.WriteByte(9);
            throw new IOException();
        }));
        Assert.Equal("[5,6]", File.ReadAllText(path));
        Assert.Equal("leftover", File.ReadAllText(path + ".tmp"));
        Assert.Equal(2, _folder.GetFiles().Length);
    }

    [Fact]
    public void TokenStoresAndSyncHistoryArePrivateFromFirstWriteAndReloadNormally()
    {
        var sessions = PathFor("sessions.json");
        var grants = PathFor("grants.json");
        var media = Guid.NewGuid().ToString("N");
        string session, token;
        using (var service = new FederationUserSessionTokenService(sessions))
            session = service.Issue("friend", "viewer");
        using (var service = new FederationPlaybackTokenService(grants))
            token = service.Issue(media, "friend");
        var status = new FederationSyncStatus();
        status.Initialize(PathFor("cache"));
        status.BeginRun([new LibrarySyncState { Key = "one" }], true);
        status.Update("one", s => s.State = FederationSyncStatus.Saving);
        Assert.True(status.IsSaving("ONE"));
        Assert.False(status.IsSaving("two"));
        status.Succeed("one");
        Assert.False(status.IsSaving("one"));
        status.EndRun();
        Assert.Equal(3, _folder.GetFiles().Length);
        if (!OperatingSystem.IsWindows())
            foreach (var file in _folder.GetFiles())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file.FullName));
        using var restored = new FederationUserSessionTokenService(sessions);
        using var playback = new FederationPlaybackTokenService(grants);
        Assert.True(restored.TryValidate(session, out _, out _));
        Assert.True(playback.TryValidate(token, media, out _));
        var saved = new FederationSyncStatus();
        saved.Initialize(PathFor("cache"));
        Assert.Equal(FederationSyncStatus.Done, saved.Snapshot().Single().State);
    }
}
