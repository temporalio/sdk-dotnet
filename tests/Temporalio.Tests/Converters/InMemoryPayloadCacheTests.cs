namespace Temporalio.Tests.Converters;

using System;
using System.Linq;
using System.Threading.Tasks;
using Google.Protobuf;
using Temporalio.Api.Common.V1;
using Temporalio.Converters;
using Xunit;
using Xunit.Abstractions;

public class InMemoryPayloadCacheTests : TestBase
{
    public InMemoryPayloadCacheTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public async Task GetAsync_AfterSet_ReturnsPayload()
    {
        var cache = new InMemoryPayloadCache();
        var payload = Sized(10);

        Assert.True(await cache.SetAsync("k", payload, default));

        Assert.Equal(payload, await cache.GetAsync("k", default));
        Assert.Null(await cache.GetAsync("missing", default));
    }

    [Fact]
    public async Task SetAsync_AtEntryLimit_EvictsLeastRecentlyUsed()
    {
        var cache = new InMemoryPayloadCache { MaxEntries = 2 };
        await cache.SetAsync("a", Sized(1), default);
        await cache.SetAsync("b", Sized(1), default);
        await cache.GetAsync("a", default);

        await cache.SetAsync("c", Sized(1), default);

        Assert.NotNull(await cache.GetAsync("a", default));
        Assert.Null(await cache.GetAsync("b", default));
        Assert.NotNull(await cache.GetAsync("c", default));
    }

    [Fact]
    public async Task SetAsync_OverByteLimit_EvictsLeastRecentlyUsedUntilItFits()
    {
        var size = Sized(10).CalculateSize();
        var cache = new InMemoryPayloadCache { MaxTotalBytes = size * 2 };
        await cache.SetAsync("a", Sized(10), default);
        await cache.SetAsync("b", Sized(10), default);

        await cache.SetAsync("c", Sized(10), default);

        Assert.Null(await cache.GetAsync("a", default));
        Assert.NotNull(await cache.GetAsync("b", default));
        Assert.NotNull(await cache.GetAsync("c", default));
    }

    [Fact]
    public async Task SetAsync_SameKey_ReplacesWithoutCountingTwice()
    {
        var size = Sized(10).CalculateSize();
        var cache = new InMemoryPayloadCache { MaxTotalBytes = size * 2 };
        await cache.SetAsync("a", Sized(10), default);
        await cache.SetAsync("a", Sized(10), default);

        await cache.SetAsync("b", Sized(10), default);

        Assert.NotNull(await cache.GetAsync("a", default));
        Assert.NotNull(await cache.GetAsync("b", default));
    }

    [Fact]
    public async Task SetAsync_LargerThanByteLimit_IsDeclined()
    {
        var payload = Sized(100);
        var cache = new InMemoryPayloadCache { MaxTotalBytes = payload.CalculateSize() - 1 };
        await cache.SetAsync("small", Sized(1), default);

        Assert.False(await cache.SetAsync("big", payload, default));

        Assert.Null(await cache.GetAsync("big", default));
        Assert.NotNull(await cache.GetAsync("small", default));
    }

    [Fact]
    public async Task SetAsync_ZeroMaxEntries_IsDeclined()
    {
        var cache = new InMemoryPayloadCache { MaxEntries = 0 };

        Assert.False(await cache.SetAsync("k", Sized(1), default));
        Assert.Null(await cache.GetAsync("k", default));
    }

    [Fact]
    public void Constructor_NegativeLimits_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemoryPayloadCache { MaxTotalBytes = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemoryPayloadCache { MaxEntries = -1 });
    }

    [Fact]
    public void Constructor_Defaults_Are64MiBAnd10000Entries()
    {
        var cache = new InMemoryPayloadCache();

        Assert.Equal(64L * 1024 * 1024, cache.MaxTotalBytes);
        Assert.Equal(10_000, cache.MaxEntries);
    }

    private static Payload Sized(int bytes) => new()
    {
        Data = ByteString.CopyFrom(Enumerable.Repeat((byte)'x', bytes).ToArray()),
    };
}
