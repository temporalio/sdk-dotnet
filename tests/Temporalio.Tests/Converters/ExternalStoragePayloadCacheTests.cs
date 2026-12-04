namespace Temporalio.Tests.Converters;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Temporalio.Api.Common.V1;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Xunit;
using Xunit.Abstractions;

public class ExternalStoragePayloadCacheTests : TestBase
{
    public ExternalStoragePayloadCacheTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public async Task RetrieveAsync_StoredThroughCache_SkipsDriver()
    {
        var driver = new CountingDriver("mem");
        var runner = Runner(driver, new InMemoryPayloadCache());
        var payload = Text("stored");

        var reference = (await runner.StoreAsync(new[] { payload }, null, null, default)).Single();
        var result = (await runner.RetrieveAsync(new[] { reference }, null, default)).Single();

        Assert.Equal(payload, result);
        Assert.Empty(driver.RetrievedClaimCounts);
    }

    [Fact]
    public async Task RetrieveAsync_Miss_DownloadsThenFillsCache()
    {
        var driver = new CountingDriver("mem");
        var reference = await StoreWithoutCacheAsync(driver, Text("stored"));
        var runner = Runner(driver, new InMemoryPayloadCache());

        var first = (await runner.RetrieveAsync(new[] { reference }, null, default)).Single();
        var second = (await runner.RetrieveAsync(new[] { reference }, null, default)).Single();

        Assert.Equal("stored", first.Data.ToStringUtf8());
        Assert.Equal("stored", second.Data.ToStringUtf8());
        Assert.Equal(new[] { 1 }, driver.RetrievedClaimCounts);
    }

    [Fact]
    public async Task RetrieveAsync_PartialHit_DownloadsOnlyMisses()
    {
        var driver = new CountingDriver("mem");
        var cache = new InMemoryPayloadCache();
        var runner = Runner(driver, cache);
        var cachedReference = (await runner.StoreAsync(new[] { Text("cached") }, null, null, default)).Single();
        var uncachedReference = await StoreWithoutCacheAsync(driver, Text("uncached"));

        var result = (await runner.RetrieveAsync(
            new[] { cachedReference, uncachedReference }, null, default)).ToList();

        Assert.Equal("cached", result[0].Data.ToStringUtf8());
        Assert.Equal("uncached", result[1].Data.ToStringUtf8());
        Assert.Equal(new[] { 1 }, driver.RetrievedClaimCounts);
    }

    [Fact]
    public async Task StoreAsync_FillsCacheUnderClaimKey()
    {
        var driver = new CountingDriver("mem");
        var cache = new InMemoryPayloadCache();
        var payload = Text("stored");

        await Runner(driver, cache).StoreAsync(new[] { payload }, null, null, default);

        var key = PayloadCacheKey.Create(
            "ns", "mem", new Dictionary<string, string> { ["key"] = "k0" });
        Assert.Equal(payload, await cache.GetAsync(key, default));
    }

    [Fact]
    public async Task RetrieveAsync_StoredInOtherNamespace_DownloadsFromDriver()
    {
        var driver = new CountingDriver("mem");
        var cache = new InMemoryPayloadCache();
        var reference = (await Runner(driver, cache, "ns-a")
            .StoreAsync(new[] { Text("stored") }, null, null, default)).Single();

        var result = (await Runner(driver, cache, "ns-b")
            .RetrieveAsync(new[] { reference }, null, default)).Single();

        Assert.Equal("stored", result.Data.ToStringUtf8());
        Assert.Equal(new[] { 1 }, driver.RetrievedClaimCounts);
    }

    [Fact]
    public async Task Operations_FailingCache_NeverFail()
    {
        foreach (var cache in new IPayloadCache[] { new ThrowingCache(), new NullTaskCache() })
        {
            var driver = new CountingDriver("mem");
            var runner = Runner(driver, cache);

            var reference = (await runner.StoreAsync(new[] { Text("stored") }, null, null, default)).Single();
            var result = (await runner.RetrieveAsync(new[] { reference }, null, default)).Single();

            Assert.Equal("stored", result.Data.ToStringUtf8());
            Assert.Equal(new[] { 1 }, driver.RetrievedClaimCounts);
        }
    }

    [Fact]
    public async Task RetrieveAsync_Lookups_RunConcurrently()
    {
        var driver = new CountingDriver("mem");
        var first = await StoreWithoutCacheAsync(driver, Text("one"));
        var second = await StoreWithoutCacheAsync(driver, Text("two"));
        var runner = Runner(driver, new BarrierCache(2));

        var result = (await runner.RetrieveAsync(new[] { first, second }, null, default)
            .WaitAsync(TimeSpan.FromSeconds(5))).ToList();

        Assert.Equal("one", result[0].Data.ToStringUtf8());
        Assert.Equal("two", result[1].Data.ToStringUtf8());
    }

    [Fact]
    public async Task StoreAsync_WaitsForCacheWrite()
    {
        var cache = new BlockingSetCache();
        var runner = Runner(new CountingDriver("mem"), cache);

        var store = runner.StoreAsync(new[] { Text("stored") }, null, null, default);
        await cache.SetStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(store.IsCompleted);
        cache.ReleaseSet.SetResult(true);
        await store;
    }

    [Fact]
    public async Task RetrieveAsync_MutatingResult_DoesNotChangeCachedEntry()
    {
        var driver = new CountingDriver("mem");
        var runner = Runner(driver, new InMemoryPayloadCache());
        var payload = Text("stored");
        var reference = (await runner.StoreAsync(new[] { payload }, null, null, default)).Single();
        payload.Data = ByteString.CopyFromUtf8("changed by caller");

        var first = (await runner.RetrieveAsync(new[] { reference }, null, default)).Single();
        first.Data = ByteString.CopyFromUtf8("changed by codec");
        var second = (await runner.RetrieveAsync(new[] { reference }, null, default)).Single();

        Assert.Equal("stored", second.Data.ToStringUtf8());
        Assert.NotSame(first, second);
        Assert.Empty(driver.RetrievedClaimCounts);
    }

    [Fact]
    public async Task StoreAsync_CancelledDuringCacheWrite_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var cache = new BlockingSetCache();
        var runner = Runner(new CountingDriver("mem"), cache);

        var store = runner.StoreAsync(new[] { Text("stored") }, null, null, cancellation.Token);
        await cache.SetStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store);
    }

    [Fact]
    public async Task RetrieveAsync_UnregisteredDriverWithWarmCache_StillFails()
    {
        var cache = new InMemoryPayloadCache();
        var reference = (await Runner(new CountingDriver("old"), cache)
            .StoreAsync(new[] { Text("stored") }, null, null, default)).Single();

        await Assert.ThrowsAsync<InvalidExternalStorageReferenceException>(() =>
            Runner(new CountingDriver("new"), cache).RetrieveAsync(new[] { reference }, null, default));
    }

    private static ExternalStorageRunner Runner(
        IStorageDriver driver, IPayloadCache? cache, string cacheNamespace = "ns") =>
        new(
            new ExternalStorage(driver) { PayloadSizeThreshold = 1 },
            null,
            UnboundedStorageDriverLimiter<Payload>.Instance,
            UnboundedStorageDriverLimiter<StorageDriverClaim>.Instance,
            cache == null ? null : new NamespacedPayloadCache(cache, cacheNamespace));

    private static async Task<Payload> StoreWithoutCacheAsync(IStorageDriver driver, Payload payload) =>
        (await Runner(driver, null).StoreAsync(new[] { payload }, null, null, default)).Single();

    private static Payload Text(string text) => new() { Data = ByteString.CopyFromUtf8(text) };

    private sealed class CountingDriver : IStorageDriver
    {
        private readonly ConcurrentDictionary<string, Payload> stored = new();

        public CountingDriver(string name) => Name = name;

        public string Name { get; }

        public string Type => "test.counting";

        public ConcurrentQueue<int> RetrievedClaimCounts { get; } = new();

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken)
        {
            var claims = new List<StorageDriverClaim>();
            foreach (var payload in payloads)
            {
                var key = $"k{stored.Count}";
                stored[key] = payload.Clone();
                claims.Add(new StorageDriverClaim(new Dictionary<string, string> { ["key"] = key }));
            }
            return Task.FromResult<IReadOnlyCollection<StorageDriverClaim>>(claims);
        }

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken)
        {
            RetrievedClaimCounts.Enqueue(claims.Count);
            return Task.FromResult<IReadOnlyCollection<Payload>>(
                claims.Select(claim => stored[claim.ClaimData["key"]]).ToList());
        }
    }

    private sealed class ThrowingCache : IPayloadCache
    {
        public Task<Payload?> GetAsync(string key, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("get failed");

        public Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken) =>
            Task.FromException<bool>(new InvalidOperationException("set failed"));
    }

#pragma warning disable VSTHRD114
    private sealed class NullTaskCache : IPayloadCache
    {
        public Task<Payload?> GetAsync(string key, CancellationToken cancellationToken) => null!;

        public Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken) =>
            null!;
    }
#pragma warning restore VSTHRD114

    private sealed class BarrierCache : IPayloadCache
    {
        private readonly int count;
        private readonly TaskCompletionSource<bool> released = new();
        private int arrived;

        public BarrierCache(int count) => this.count = count;

        public async Task<Payload?> GetAsync(string key, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref arrived) == count)
            {
                released.TrySetResult(true);
            }
            await released.Task;
            return null;
        }

        public Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class BlockingSetCache : IPayloadCache
    {
        public TaskCompletionSource<bool> SetStarted { get; } = new();

        public TaskCompletionSource<bool> ReleaseSet { get; } = new();

        public Task<Payload?> GetAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult<Payload?>(null);

        public async Task<bool> SetAsync(
            string key, Payload payload, CancellationToken cancellationToken)
        {
            SetStarted.TrySetResult(true);
            return await ReleaseSet.Task.WaitAsync(cancellationToken);
        }
    }
}
