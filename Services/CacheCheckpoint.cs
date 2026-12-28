using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationItemCache
{
    // Only intermediate saves are compressed. A previous plugin can always
    // open the last ordinary JSON file. Bind progress to that exact generation.
    private string ProgressPath => _cacheFilePath + ".progress";
    private static ReadOnlySpan<byte> ProgressMagic => "JFCP1"u8;
    private byte[]? _baseFingerprint;
    private bool _hasProgress;
    private bool _bloodFailed;

    internal bool BloodCheckpointUsed { get; private set; }

    internal bool SaveCheckpoint()
    {
        lock (_saveGate) return WriteSnapshot(recovered: false, checkpoint: true);
    }

    private byte[] CompressSnapshot(CachePayload payload, FileStream file)
    {
        file.Write(ProgressMagic);
        file.Write(_baseFingerprint!);
        long digestAt = file.Position;
        file.Position += SHA256.HashSizeInBytes;
        long dataAt = file.Position;
        byte[] digest;
        if (!_bloodFailed && OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            && Environment.GetEnvironmentVariable("FEDERATION_BLOOD_CHECKPOINTS") == "1")
        {
            try
            {
                digest = PackWithBlood(payload, file);
                // Never promote a native result until managed decoding matches
                // the bytes the serializer actually emitted.
                file.Position = dataAt;
                using var decoded = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
                if (!SHA256.HashData(decoded).AsSpan().SequenceEqual(digest))
                    throw new InvalidDataException("Checkpoint round trip failed");
                file.Position = digestAt;
                file.Write(digest);
                BloodCheckpointUsed = true;
                return digest;
            }
            catch (Exception ex)
            {
                _bloodFailed = true;
                _logger.LogWarning(ex, "[Federation] Blood checkpoint unavailable. Using built-in compression for this session");
                file.SetLength(dataAt);
                file.Position = dataAt;
            }
        }

        using (var gzip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
            digest = SerializeSnapshot(payload, gzip);
        file.Position = digestAt;
        file.Write(digest);
        return digest;
    }

    // Keep the experimental runtime outside Jellyfin. No shell, arguments,
    // network calls or configuration are needed. Drain stdout while writing.
    private static byte[] PackWithBlood(CachePayload payload, Stream file)
    {
        var directory = Path.GetDirectoryName(typeof(FederationItemCache).Assembly.Location)!;
        var executable = Path.Combine(directory, "native", "linux-x64", "federation-pack");
        if (!Path.IsPathFullyQualified(executable)) throw new FileNotFoundException();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        start.Environment.Clear();
        using var process = Process.Start(start) ?? throw new IOException("Could not start checkpoint helper");
        void Stop()
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var registration = timeout.Token.Register(Stop);
        async Task Drain()
        {
            try { await process.StandardOutput.BaseStream.CopyToAsync(file, timeout.Token).ConfigureAwait(false); }
            catch { Stop(); throw; }
        }

        var drain = Drain();
        byte[] digest;
        try
        {
            digest = SerializeSnapshot(payload, process.StandardInput.BaseStream);
            process.StandardInput.Close();
        }
        catch { Stop(); throw; }
        finally { drain.GetAwaiter().GetResult(); }
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException("Checkpoint helper exited unsuccessfully");
        return digest;
    }

    private CachePayload? ReadProgress(FileStream file)
    {
        if (!File.Exists(ProgressPath)) return null;
        try
        {
            using var progress = File.OpenRead(ProgressPath);
            Span<byte> magic = stackalloc byte[ProgressMagic.Length];
            progress.ReadExactly(magic);
            if (!magic.SequenceEqual(ProgressMagic)
                || File.GetLastWriteTimeUtc(ProgressPath) < File.GetLastWriteTimeUtc(_cacheFilePath)) return null;
            var parent = new byte[SHA256.HashSizeInBytes];
            var digest = new byte[SHA256.HashSizeInBytes];
            progress.ReadExactly(parent);
            progress.ReadExactly(digest);
            if (!SHA256.HashData(file).AsSpan().SequenceEqual(parent)) return null;
            using var gzip = new GZipStream(progress, CompressionMode.Decompress);
            using var sha = SHA256.Create();
            using var reader = new CryptoStream(gzip, sha, CryptoStreamMode.Read);
            var snapshot = JsonSerializer.Deserialize<CachePayload>(reader, CacheJsonOptions);
            if (snapshot?.Entries == null || !digest.AsSpan().SequenceEqual(sha.Hash))
                throw new InvalidDataException("Incomplete cache checkpoint");
            _baseFingerprint = parent;
            _savedFingerprint = digest;
            _hasProgress = true;
            _logger.LogInformation("[Federation] Resuming from saved library progress");
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            _logger.LogWarning(ex, "[Federation] Ignoring unreadable progress. Loading the previous library");
            return null;
        }
        finally { file.Position = 0; }
    }
}
