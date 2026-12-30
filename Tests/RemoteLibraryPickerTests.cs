using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public class RemoteLibraryPickerTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<IRemoteServerClientFactory> _clients = new();
    private readonly FederationController _controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
    private readonly System.Collections.Generic.List<HttpClient> _http = new();

    public RemoteLibraryPickerTests()
    {
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        void Set(string field, object value) => typeof(FederationController)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_controller, value);
        Set("_clientFactory", _clients.Object);
        Set("_externalCatalogs", new ExternalCatalogRegistry([]));
    }

    public void Dispose()
    {
        foreach (var client in _http) client.Dispose();
        _plugin.Dispose();
    }

    private sealed class Reply(Func<CancellationToken, Task<string>> read) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => new(HttpStatusCode.OK) { Content = new StringContent(await read(token)) };
    }

    private RemoteServer Add(string id, Func<CancellationToken, Task<string>> read)
    {
        var server = new RemoteServer { Id = id, Name = id, Enabled = true, Url = "https://friend.invalid" };
        _plugin.Configuration.RemoteServers.Add(server);
        var http = new HttpClient(new Reply(read)) { BaseAddress = new Uri(server.Url) };
        _http.Add(http);
        _clients.Setup(c => c.GetClient(server)).Returns(new RemoteServerClient(server, NullLogger.Instance, http));
        return server;
    }

    private async Task<JsonElement[]> Read(string? id = null)
    {
        var ok = Assert.IsType<OkObjectResult>(await _controller.GetRemoteLibraries(default, id));
        return JsonSerializer.SerializeToElement(ok.Value).GetProperty("servers").EnumerateArray().ToArray();
    }

    [Fact]
    public async Task RetryContactsOnlyOneEnabledFriendAndRequiresElevation()
    {
        var method = typeof(FederationController).GetMethod(nameof(FederationController.GetRemoteLibraries))!;
        Assert.Equal("RequiresElevation", method.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        var chosen = Add("north", _ => Task.FromResult("""{"Items":[{"Id":"b386d280-e8ad-4027-a462-9393b63155a6","Name":"Films"}]}"""));
        var other = Add("west", _ => Task.FromResult("""{"Items":[]}"""));
        var row = Assert.Single(await Read(chosen.Id));
        Assert.Equal("north", row.GetProperty("serverId").GetString());
        var film = Assert.Single(row.GetProperty("libraries").EnumerateArray());
        Assert.Equal("Films", film.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, film.GetProperty("itemCount").ValueKind);
        other.Enabled = false;
        Assert.IsType<NotFoundObjectResult>(await _controller.GetRemoteLibraries(default, other.Id));
        Assert.IsType<NotFoundObjectResult>(await _controller.GetRemoteLibraries(default, "gone"));
        _controller.Request.QueryString = new QueryString("?serverId=");
        Assert.IsType<BadRequestObjectResult>(await _controller.GetRemoteLibraries(default));
        _clients.Verify(c => c.GetClient(chosen), Times.Once);
        _clients.Verify(c => c.GetClient(other), Times.Never);
    }

    [Fact]
    public async Task MissingAndPartialResponsesDoNotRepresentAnEmptyLibrary()
    {
        Add("empty", _ => Task.FromResult("""{"Items":[],"TotalRecordCount":0}"""));
        Add("unavailable", _ => throw new HttpRequestException("private detail"));
        Add("partial", _ => Task.FromResult("""{"Items":[],"TotalRecordCount":2}"""));
        Add("missing", _ => Task.FromResult("{}"));
        var rows = await Read();
        Assert.Equal(4, rows.Length);
        Assert.False(rows[0].TryGetProperty("error", out _));
        Assert.Empty(rows[0].GetProperty("libraries").EnumerateArray());
        foreach (var failure in rows.Skip(1))
        {
            Assert.False(string.IsNullOrWhiteSpace(failure.GetProperty("error").GetString()));
            Assert.DoesNotContain("private detail", failure.GetRawText());
        }
    }

    [Fact]
    public async Task ARemovedFriendCannotBeRestoredByALatePickerReply()
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var friend = Add("gone", _ => reply.Task);
        var task = Read();
        _plugin.Configuration.RemoteServers.Remove(friend);
        reply.SetResult("""{"Items":[{"Id":"b386d280-e8ad-4027-a462-9393b63155a6","Name":"Retired"}]}""");
        var row = Assert.Single(await task);
        Assert.True(row.TryGetProperty("error", out _));
        Assert.DoesNotContain("Retired", row.GetRawText());
    }

    [Fact]
    public async Task CallerCancellationStopsTheRequest()
    {
        using var stop = new CancellationTokenSource();
        Add("slow", async ct => { await Task.Delay(TimeSpan.FromSeconds(15), ct); return "{}"; });
        var response = _controller.GetRemoteLibraries(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
    }
}
