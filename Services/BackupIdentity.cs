using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

// Friendship credentials can be delegated. This signing key is local to the
// backup worker and is never a member of a server row, export or admin DTO.
internal static class BackupIdentity
{
    internal const string SignatureHeader = "X-Federation-Backup-Signature";
    internal const string KeyHeader = "X-Federation-Backup-Public-Key";
    internal const string ServerHeader = "X-Federation-Backup-Server";
    internal const string KeyRoute = BackupProof.Route + "/Identity";
    private const string Purpose = "receiver-backup-v3:";
    private static readonly object Gate = new();

    internal static ECDsa Open()
    {
        lock (Gate)
        {
            var folder = Plugin.Instance!.DataFolderPath;
            Directory.CreateDirectory(folder);
            var file = new FileInfo(Path.Combine(folder, "replica-signing.dat"));
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                if (!BackupTitle.Plain(file)) throw new IOException();
                if (file.Exists)
                {
                    if (file.Length is <= 0 or > 4096) throw new InvalidDataException();
                    var wrapped = File.ReadAllText(file.FullName);
                    if (!wrapped.StartsWith("fedenc:v1:", StringComparison.Ordinal)) throw new InvalidDataException();
                    var plain = ApiKeyProtector.Unprotect(wrapped);
                    if (!plain.StartsWith(Purpose, StringComparison.Ordinal)) throw new InvalidDataException();
                    var bytes = Convert.FromBase64String(plain[Purpose.Length..]);
                    try
                    {
                        key.ImportPkcs8PrivateKey(bytes, out var read);
                        if (read != bytes.Length || key.KeySize != 256) throw new InvalidDataException();
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                else
                {
                    var temp = file.FullName + "." + Guid.NewGuid().ToString("N");
                    var bytes = key.ExportPkcs8PrivateKey();
                    try
                    {
                        var payload = ApiKeyProtector.Protect(Purpose + Convert.ToBase64String(bytes));
                        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                        using (var stream = new FileStream(temp, options))
                        {
                            stream.Write(Encoding.UTF8.GetBytes(payload));
                            stream.Flush(true);
                        }
                        File.Move(temp, file.FullName, overwrite: false);
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); File.Delete(temp); }
                }
                return key;
            }
            catch { key.Dispose(); throw; }
        }
    }

    internal static string PublicKey()
    {
        using var key = Open();
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    internal static string Sign(ECDsa key, string proof)
        => Convert.ToBase64String(key.SignData(Encoding.ASCII.GetBytes(Purpose + proof), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    private static bool Import(ECDsa key, string? encoded)
    {
        if (encoded is not { Length: 124 }) return false;
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            return read == bytes.Length && key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value
                && Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) == encoded;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException) { return false; }
    }

    internal static bool Valid(string? encoded)
    {
        using var key = ECDsa.Create();
        return Import(key, encoded);
    }

    internal static bool Verify(string? pinned, string proof, string signature)
    {
        if (signature.Length != 88 || !BackupPolicies.IsHash(proof)) return false;
        Span<byte> bytes = stackalloc byte[64];
        if (!Convert.TryFromBase64String(signature, bytes, out var count) || count != bytes.Length) return false;
        using var key = ECDsa.Create();
        return Import(key, pinned) && key.VerifyData(Encoding.ASCII.GetBytes(Purpose + proof), bytes,
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    // Only the elevated owner's explicit grant can enroll a receiver. Never
    // accept a key, a host or a redirect from an incoming backup request.
    internal static async Task<string?> FetchAsync(RemoteServer peer, CancellationToken token, HttpMessageHandler? transport = null)
    {
        if (!BackupPolicies.Direct(peer)) return null;
        var binding = BackupPolicies.Binding(peer);
        var endpoint = new Uri(BackupProof.BaseAddress(peer), KeyRoute);
        using var client = new HttpClient(transport ?? FederationHttp.Handler(allowAutoRedirect: false, useCookies: false))
            { Timeout = TimeSpan.FromSeconds(8) };
        using var request = new HttpRequestMessage(HttpMethod.Head, endpoint);
        request.Headers.Add(FederationTokenAuth.Header, peer.ApiKey);
        request.Headers.CacheControl = new() { NoStore = true, NoCache = true };
        if (binding != BackupPolicies.Binding(peer) || !ReferenceEquals(BackupPolicies.Peer(peer.Id), peer)) return null;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NoContent || response.RequestMessage?.RequestUri != endpoint
            || !response.Headers.TryGetValues(KeyHeader, out var keys) || keys.Take(2).ToArray() is not [var key]
            || !response.Headers.TryGetValues(ServerHeader, out var ids) || ids.Take(2).ToArray() is not [var id]
            || !BackupGuidConverter.TryParse(id, out var remote) || !BackupGuidConverter.TryParse(peer.FederationId, out var expected)
            || remote != expected || !Valid(key) || binding != BackupPolicies.Binding(peer)
            || !ReferenceEquals(BackupPolicies.Peer(peer.Id), peer)) return null;
        return key;
    }
}
