using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>A bounded reserve between the owner's file read and its HTTP upload.</summary>
internal sealed class OriginalVideoReadAhead : IAsyncDisposable
{
    internal const int MinimumBytes = 1024 * 1024;
    internal const int MaximumBytes = 32 * MinimumBytes;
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
    private int _target = MinimumBytes;

    private OriginalVideoReadAhead(Stream source, CancellationToken token)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Reader = _pipe.Reader.AsStream(leaveOpen: true);
        _producer = Task.Run(() => FillAsync(source, _stop.Token));
    }

    internal Stream Reader { get; }

    internal static OriginalVideoReadAhead? TryStart(Stream source, long? remainingBytes, CancellationToken token)
        => remainingBytes >= MinimumBytes && Slots.Wait(0) ? new OriginalVideoReadAhead(source, token) : null;

    // Estimate four seconds at the rate the response actually accepts bytes.
    // Smooth changes so a socket-buffer burst or a single late write has less influence.
    internal static int NextTarget(int previous, long delivered, TimeSpan elapsed)
    {
        var desired = Math.Clamp(4d * delivered / elapsed.TotalSeconds, MinimumBytes, MaximumBytes);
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
            Volatile.Write(ref _target, NextTarget(_target, total - _sampleBytes, elapsed));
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
