using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Jellyfin.Plugin.Federation.Services.Pairing;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PlaybackStallTests
{
    [Fact]
    public void HighRateReservesShareOneBudgetAndAvoidShortOrLowMemoryReads()
    {
        const int mib = OriginalMediaReadAhead.MinimumBytes;
        var pool = new OriginalMediaReadAhead.ReservePool(32 * mib);
        Assert.Equal(0, pool.Rent(80_000_000, 128 * mib, 100 * mib));
        Assert.Equal(0, pool.Rent(80_000_000, mib, 512 * mib));
        Assert.Equal(0, pool.Rent(10_000_000, 128 * mib, 512 * mib));
        int first = pool.Rent(80_000_000, 128 * mib, 512 * mib);
        Assert.Equal(30_000_000 - 8 * mib, first);
        int second = pool.Rent(80_000_000, 128 * mib, 512 * mib);
        Assert.Equal(32 * mib, first + second);
        Assert.Equal(0, pool.Rent(80_000_000, 128 * mib, 512 * mib));
        pool.Return(first);
        Assert.Equal(first, pool.Rent(80_000_000, 128 * mib, 512 * mib));
    }

    [Fact]
    public async Task ReconnectWakesAllPlaysWithoutKeepingCancelledWaitersOrReusingAnOldWakeup()
    {
        var signal = new PairingService.ReconnectSignal();
        var limit = TimeSpan.FromSeconds(2);
        var first = signal.WaitAsync(() => false, limit, default);
        using var stop = new CancellationTokenSource();
        var second = signal.WaitAsync(() => false, limit, stop.Token);
        var third = signal.WaitAsync(() => false, limit, default);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        signal.Notify(true);
        Assert.True(await first);
        Assert.True(await third);
        Assert.False(await signal.WaitAsync(() => false, TimeSpan.Zero, default));
        Assert.True(await signal.WaitAsync(() => true, TimeSpan.Zero, default));
        Assert.True(await signal.WaitAsync(() => { signal.Notify(true); return false; }, limit, default));
        var removed = signal.WaitAsync(() => false, limit, default);
        signal.Notify(false);
        Assert.False(await removed);
    }
}
