using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>One outbound policy for account sign-in, imports, posters and media, never for regular friends.</summary>
internal static class FlexTransport
{
    private static readonly Lazy<HttpClient> Shared = new(() => Create(Setting()));
    internal static HttpClient Client => Shared.Value;

    private static string? Setting()
    {
        var configured = Environment.GetEnvironmentVariable("FEDERATION_FLEX_PROXY");
        if (configured != null) return configured;
        var data = Plugin.Instance?.DataFolderPath;
        if (string.IsNullOrEmpty(data)) return null;
        try { return File.ReadAllText(Path.Combine(data, "flex-proxy.url")).Trim(); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return string.Empty; }
    }

    internal static HttpClient Create(string? proxy)
    {
        HttpMessageHandler handler;
        if (proxy == null)
        {
            // A large library can legitimately take minutes to send headers.
            // An unreachable TCP destination must not consume that same budget
            // on every page retry and every mapping during an outage.
            var sockets = FederationHttp.Sockets(useCookies: false);
            sockets.ConnectTimeout = TimeSpan.FromSeconds(8);
            handler = FederationHttp.Stamp(sockets);
        }
        else
        {
            var valid = Uri.TryCreate(proxy, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
            handler = new TunnelOnly(valid, new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = true,
                Proxy = valid ? new WebProxy(uri!, false) : null,
                ConnectTimeout = TimeSpan.FromSeconds(12), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        }

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class TunnelOnly(bool configured, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!configured || request.RequestUri?.Scheme != Uri.UriSchemeHttps || request.RequestUri.UserInfo.Length != 0)
                throw new HttpRequestException("Flex requires HTTPS and a valid outbound proxy.");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
