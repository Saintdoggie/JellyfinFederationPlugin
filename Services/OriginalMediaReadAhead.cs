using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

internal enum OriginalMediaKind { Video, Audio }

/// <summary>A bounded reserve between the owner's file read and its HTTP upload.</summary>
internal sealed class OriginalMediaReadAhead : IAsyncDisposable
{
    internal const int MinimumBytes = 1024 * 1024;
    internal const int MaximumBytes = 64 * MinimumBytes;
    private const int AudioMinimumBytes = 64 * 1024;
    private const int AudioMaximumBytes = 2 * MinimumBytes;
    private const int ChunkBytes = 64 * 1024;

    // Busy servers keep serving additional plays with the ordinary streaming relay.
    private static readonly SemaphoreSlim Slots = new(4, 4);
    private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: MaximumBytes + ChunkBytes,
        resumeWriterThreshold: MaximumBytes / 2, minimumSegmentSize: ChunkBytes, useSynchronizationContext: false));
    private readonly Channel<bool> _room = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource _stop;
    private readonly Task _producer;
    private long _uploaded;
    private long _sampleBytes;
    private long _sampleStart;
    private readonly OriginalMediaKind _kind;
    private readonly int _mediaReserve;
    private int _target;

    private OriginalMediaReadAhead(Stream source, CancellationToken token, int? mediaBitrate, OriginalMediaKind kind)
    {
        _kind = kind;
        _mediaReserve = MediaReserve(mediaBitrate, kind);
        _target = Math.Max(MinimumFor(kind), _mediaReserve);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Reader = _pipe.Reader.AsStream(leaveOpen: true);
        _producer = Task.Run(() => FillAsync(source, _stop.Token));
    }

    internal Stream Reader { get; }

    internal static OriginalMediaReadAhead? TryStart(Stream source, long? remainingBytes, CancellationToken token, int? mediaBitrate = null, OriginalMediaKind kind = OriginalMediaKind.Video)
        => remainingBytes >= (kind == OriginalMediaKind.Audio ? 256 * 1024 : MinimumBytes) && Slots.Wait(0)
            ? new OriginalMediaReadAhead(source, token, mediaBitrate, kind)
            : null;

    private static int MinimumFor(OriginalMediaKind kind) => kind == OriginalMediaKind.Audio ? AudioMinimumBytes : MinimumBytes;
    private static int MaximumFor(OriginalMediaKind kind) => kind == OriginalMediaKind.Audio ? AudioMaximumBytes : MaximumBytes;

    // Two seconds of the selected file, using its total bitrate in bits per second.
    internal static int MediaReserve(int? mediaBitrate, OriginalMediaKind kind = OriginalMediaKind.Video)
        => mediaBitrate is > 0 ? Math.Min(MaximumFor(kind), mediaBitrate.Value / 4) : 0;

    // Keep the media reserve and add two seconds of observed upload. Without a
    // known bitrate, keep the previous four-second upload-only estimate.
    internal static int NextTarget(int previous, long delivered, TimeSpan elapsed, int mediaReserve = 0, OriginalMediaKind kind = OriginalMediaKind.Video)
    {
        var uploadBytesPerSecond = delivered / elapsed.TotalSeconds;
        var wanted = mediaReserve > 0 ? mediaReserve + 2 * uploadBytesPerSecond : 4 * uploadBytesPerSecond;
        var desired = Math.Clamp(wanted, MinimumFor(kind), MaximumFor(kind));
        return (previous + (int)desired) / 2;
    }

    internal void Uploaded(int count)
    {
        var total = Interlocked.Add(ref _uploaded, count);
        var now = Stopwatch.GetTimestamp();
        if (_sampleStart == 0)
        {
            _sampleStart = now;
            _sampleBytes = total;
        }

        var elapsed = Stopwatch.GetElapsedTime(_sampleStart, now);
        if (elapsed >= TimeSpan.FromSeconds(1))
        {
            Volatile.Write(ref _target, NextTarget(_target, total - _sampleBytes, elapsed, _mediaReserve, _kind));
            _sampleBytes = total;
            _sampleStart = now;
        }

        _room.Writer.TryWrite(true);
    }

    private async Task FillAsync(Stream source, CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            long fetched = 0;
            while (true)
            {
                var room = Volatile.Read(ref _target) - (fetched - Volatile.Read(ref _uploaded));
                if (room <= 0)
                {
                    await _room.Reader.ReadAsync(token).ConfigureAwait(false);
                    continue;
                }

                var length = (int)Math.Min(room, ChunkBytes);
                // Reuse the tail of a pipe segment even when the socket returns tiny reads.
                var memory = _pipe.Writer.GetMemory();
                var count = await source.ReadAsync(memory[..Math.Min(length, memory.Length)], token).ConfigureAwait(false);
                if (count == 0) break;

                fetched += count;
                _pipe.Writer.Advance(count);
                // Publish even a short first read immediately. Never wait for the reserve to fill.
                var flushed = await _pipe.Writer.FlushAsync(token).ConfigureAwait(false);
                if (flushed.IsCompleted || flushed.IsCanceled) break;
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            await _pipe.Writer.CompleteAsync(failure).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _stop.Cancel();
            await _pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await _producer.ConfigureAwait(false);
        }
        finally
        {
            _stop.Dispose();
            Slots.Release();
        }
    }
}
