using System;
using System.IO;
using System.Text.Json;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Replace small state files without leaving partially written or publicly readable copies.</summary>
internal static class PrivateState
{
    internal static void Save<T>(string path, T value, JsonSerializerOptions? options = null)
        => Replace(path, output => JsonSerializer.Serialize(output, value, options));

    internal static void Replace(string path, Action<Stream> write)
    {
        string? created = null;
        try
        {
            using (var output = FederationItemCache.CreateCacheTemp(path, FileAccess.Write, 16384, out created))
                write(output);
            File.Move(created, path, overwrite: true);
            created = null;
        }
        finally
        {
            if (created != null)
            {
                try { File.Delete(created); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
