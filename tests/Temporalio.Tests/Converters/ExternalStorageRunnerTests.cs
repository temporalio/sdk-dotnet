namespace Temporalio.Tests.Converters;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Temporalio.Api.Common.V1;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Worker;
using Xunit;
using Xunit.Abstractions;

public class ExternalStorageRunnerTests : TestBase
{
    public ExternalStorageRunnerTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public async Task StoreAsync_AtTheThreshold_OffloadsAndLeavesSmallerInline()
    {
        var small = Sized(8);
        var atThreshold = Sized(64);
        var threshold = atThreshold.CalculateSize();
        Assert.True(small.CalculateSize() < threshold);
        var driver = new MapDriver("mem");
        var runner = Runner(Storage(driver, threshold));

        var result = (await runner.StoreAsync(
            new[] { small, atThreshold }, null, metrics: null, default)).ToList();

        Assert.Same(small, result[0]);
        Assert.True(ExternalStorageReferences.IsPlainReference(result[1]));
        // What the driver was handed is byte-equal to what history would have held inline.
        Assert.Equal(atThreshold, driver.Stored.Single().Value);
    }

    [Fact]
    public async Task StoreAsync_Reference_RecordsThePreOffloadSize()
    {
        var payload = Sized(100);
        var size = payload.CalculateSize();
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1));

        var result = (await runner.StoreAsync(new[] { payload }, null, metrics: null, default)).Single();

        Assert.Equal(size, result.ExternalPayloads[0].SizeBytes);
    }

    [Fact]
    public async Task StoreAsync_NoTarget_ContextsCarryTheNamespace()
    {
        var driver = new MapDriver("mem");
        StorageDriverSelectContext? selectContext = null;
        var storage = new ExternalStorage(
            new IStorageDriver[] { driver },
            (context, payload) =>
            {
                selectContext = context;
                return driver;
            })
        {
            PayloadSizeThreshold = 1,
        };
        var runner = Runner(storage, "my-namespace");

        await runner.StoreAsync(new[] { Sized(10) }, null, metrics: null, default);

        Assert.Null(selectContext!.Target);
        Assert.Equal("my-namespace", selectContext.Namespace);
        var storeContext = Assert.Single(driver.StoreContexts);
        Assert.Null(storeContext.Target);
        Assert.Equal("my-namespace", storeContext.Namespace);
    }

    [Fact]
    public async Task StoreAsync_SelectorDeclines_LeavesPayloadInline()
    {
        var routed = Filled((byte)'a', 50);
        var declined = Filled((byte)'z', 50);
        var driver = new MapDriver("a");
        // Routes a payload beginning with 'a', declines one beginning with 'z'.
        var storage = new ExternalStorage(
            new IStorageDriver[] { driver },
            (context, payload) => payload.Data[0] == (byte)'a' ? driver : null)
        {
            PayloadSizeThreshold = 1,
        };
        var runner = Runner(storage);

        var result = (await runner.StoreAsync(new[] { routed, declined }, null, metrics: null, default)).ToList();

        Assert.True(ExternalStorageReferences.IsPlainReference(result[0]));
        Assert.Same(declined, result[1]);
    }

    [Fact]
    public async Task StoreAsync_ThresholdOfZero_OffloadsEveryPayload()
    {
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 0));

        var result = (await runner.StoreAsync(
            new[] { Sized(1), Sized(8) }, null, metrics: null, default)).ToList();

        Assert.All(result, p => Assert.True(ExternalStorageReferences.IsPlainReference(p)));
    }

    [Fact]
    public async Task StoreAsync_TwoDrivers_GroupsAndRestoresInOrder()
    {
        var a = new MapDriver("a");
        var b = new MapDriver("b");
        var storage = new ExternalStorage(
            new IStorageDriver[] { a, b },
            (context, payload) => payload.Data[0] == (byte)'a' ? a : b)
        {
            PayloadSizeThreshold = 1,
        };
        var runner = Runner(storage);
        var payloads = new[]
        {
            Filled((byte)'a', 50), Filled((byte)'b', 50),
            Filled((byte)'a', 50), Filled((byte)'b', 50),
        };

        var result = (await runner.StoreAsync(payloads, null, metrics: null, default)).ToList();

        Assert.All(result, p => Assert.True(ExternalStorageReferences.IsPlainReference(p)));
        // Each driver was called once with its two payloads.
        Assert.Equal(new[] { 2 }, a.Batches);
        Assert.Equal(new[] { 2 }, b.Batches);
        // References landed back on the positions they came from.
        Assert.Equal("a", ExternalStorageReferences.ParseReference(result[0]).DriverName);
        Assert.Equal("b", ExternalStorageReferences.ParseReference(result[1]).DriverName);
        Assert.Equal("a", ExternalStorageReferences.ParseReference(result[2]).DriverName);
        Assert.Equal("b", ExternalStorageReferences.ParseReference(result[3]).DriverName);
    }

    [Fact]
    public async Task StoreAsync_SelectorReturnsUnregisteredDriver_Throws()
    {
        var registered = new MapDriver("mem");
        var impostor = new MapDriver("mem");
        var storage = new ExternalStorage(
            new IStorageDriver[] { registered }, (context, payload) => impostor)
        {
            PayloadSizeThreshold = 1,
        };
        var runner = Runner(storage);

        var err = await Assert.ThrowsAsync<ExternalStorageException>(
            () => runner.StoreAsync(new[] { Sized(50) }, null, metrics: null, default));
        Assert.Contains("not registered", err.Message);
    }

    [Fact]
    public async Task StoreAsync_SelectorThrows_ThrowsAStorageFailureWithTheCause()
    {
        var cause = new InvalidOperationException("no bucket for this payload");
        var storage = new ExternalStorage(
            new IStorageDriver[] { new MapDriver("mem") }, (context, payload) => throw cause)
        {
            PayloadSizeThreshold = 1,
        };
        var runner = Runner(storage);

        var err = await Assert.ThrowsAsync<ExternalStorageException>(
            () => runner.StoreAsync(new[] { Sized(50) }, null, metrics: null, default));
        Assert.Same(cause, err.InnerException);
    }

    [Fact]
    public async Task StoreAsync_DriverReturnsWrongNumberOfClaims_Throws()
    {
        var runner = Runner(Storage(new MiscountDriver("mem"), threshold: 1));

        var err = await Assert.ThrowsAsync<ExternalStorageException>(
            () => runner.StoreAsync(new[] { Sized(50) }, null, metrics: null, default));
        Assert.Contains("1 payloads", err.Message);
    }

    [Fact]
    public async Task RetrieveAsync_ReplacesReferencesAndLeavesInlineUntouched()
    {
        var driver = new MapDriver("mem");
        var runner = Runner(Storage(driver, threshold: 1));
        var original = Sized(50);
        var reference = (await runner.StoreAsync(new[] { original }, null, metrics: null, default)).Single();
        var inline = Sized(8);

        var result = (await runner.RetrieveAsync(new[] { inline, reference }, metrics: null, default)).ToList();

        Assert.Same(inline, result[0]);
        Assert.Equal(original, result[1]);
    }

    [Fact]
    public async Task RetrieveAsync_UnregisteredDriver_Throws()
    {
        var driver = new MapDriver("mem");
        var runner = Runner(Storage(driver, threshold: 1));
        var known = ExternalStorageReferences.CreateReferencePayload(
            "mem", new Dictionary<string, string> { ["key"] = "k0" }, 10);
        var unknown = ExternalStorageReferences.CreateReferencePayload(
            "nope", new Dictionary<string, string> { ["key"] = "k0" }, 10);

        await Assert.ThrowsAsync<InvalidExternalStorageReferenceException>(
            () => runner.RetrieveAsync(new[] { known, unknown }, metrics: null, default));
        // Drivers are resolved before any request, so the registered one was never called.
        Assert.Empty(driver.Batches);
    }

    [Fact]
    public async Task RetrieveAsync_TwoDrivers_RunConcurrently()
    {
        // Both drivers share a two-party barrier: each retrieve blocks until the other is also
        // running, which only happens if they overlap. Serial execution would block the first
        // forever, so the timeout fails such a regression instead of hanging on it.
        var barrier = new AsyncBarrier(2);
        var a = new BarrierDriver("a", barrier);
        var b = new BarrierDriver("b", barrier);
        var storage = new ExternalStorage(new IStorageDriver[] { a, b }, (context, payload) => a);
        var runner = Runner(storage);
        var refA = ExternalStorageReferences.CreateReferencePayload(
            "a", new Dictionary<string, string> { ["key"] = "one" }, 1);
        var refB = ExternalStorageReferences.CreateReferencePayload(
            "b", new Dictionary<string, string> { ["key"] = "two" }, 1);

        var result = (await runner.RetrieveAsync(new[] { refA, refB }, metrics: null, default)
            .WaitAsync(TimeSpan.FromSeconds(5))).ToList();

        Assert.Equal("one", result[0].Data.ToStringUtf8());
        Assert.Equal("two", result[1].Data.ToStringUtf8());
    }

    [Fact]
    public async Task RetrieveAsync_DriverFails_CancelsOthersAndThrowsTheCause()
    {
        // "waits" fails inline from the cancellation, so it finishes failing before "fails" does
        // and is also first in task order. The exception surfaced must still be the cause. Run
        // off the test's synchronization context, which would stop the continuations inlining.
        var abandoned = new TaskCompletionSource<IReadOnlyCollection<Payload>>();
        var waits = new RetrieveFuncDriver("waits", token =>
        {
            token.Register(() => abandoned.TrySetException(
                new InvalidOperationException("Retrieve abandoned")));
            return abandoned.Task;
        });
        var fails = new RetrieveFuncDriver(
            "fails", token => throw new InvalidOperationException("Driver broke"));
        var storage = new ExternalStorage(
            new IStorageDriver[] { waits, fails }, (context, payload) => waits);
        var runner = Runner(storage);
        var refWaits = ExternalStorageReferences.CreateReferencePayload(
            "waits", new Dictionary<string, string> { ["key"] = "one" }, 1);
        var refFails = ExternalStorageReferences.CreateReferencePayload(
            "fails", new Dictionary<string, string> { ["key"] = "two" }, 1);

        var err = await Assert.ThrowsAsync<ExternalStorageException>(
            () => Task.Run(() => runner.RetrieveAsync(new[] { refWaits, refFails }, metrics: null, default))
                .WaitAsync(TimeSpan.FromSeconds(5)));

        // The first driver's failure is wrapped and surfaced, not the sibling's cancellation.
        Assert.Equal("Driver broke", err.InnerException?.Message);
        Assert.True(abandoned.Task.IsFaulted);
    }

    [Fact]
    public async Task RetrieveAsync_LeavesTheDriversPayloadIntact()
    {
        var driver = new MapDriver("mem");
        var runner = Runner(Storage(driver, threshold: 1));
        var payload = Sized(50);
        var before = payload.Clone();

        var stored = await runner.StoreAsync(new[] { payload }, null, metrics: null, default);
        var back = (await runner.RetrieveAsync(stored, metrics: null, default)).Single();
        back.Metadata["changed"] = ByteString.CopyFromUtf8("after retrieve");

        Assert.Equal(before, driver.Stored.Single().Value);
    }

    [Fact]
    public async Task RetrieveAsync_DriverReturnsWrongNumberOfPayloads_Throws()
    {
        var runner = Runner(Storage(new MiscountDriver("mem"), threshold: 1));
        var reference = ExternalStorageReferences.CreateReferencePayload(
            "mem", new Dictionary<string, string> { ["key"] = "k0" }, 10);

        var err = await Assert.ThrowsAsync<ExternalStorageException>(
            () => runner.RetrieveAsync(new[] { reference }, metrics: null, default));
        Assert.Contains("1 claims", err.Message);
    }

    [Fact]
    public async Task StoreThenRetrieve_RoundTrips()
    {
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1));
        var payloads = new[] { Sized(50), Sized(80) };
        var before = payloads.Select(p => p.Clone()).ToArray();

        var stored = await runner.StoreAsync(payloads, null, metrics: null, default);
        Assert.All(stored, p => Assert.True(ExternalStorageReferences.IsPlainReference(p)));
        var back = (await runner.RetrieveAsync(stored, metrics: null, default)).ToList();

        Assert.Equal(before[0], back[0]);
        Assert.Equal(before[1], back[1]);
    }

    [Fact]
    public async Task Create_NoStorage_RejectsReferenceWithTmprl1105()
    {
        var runner = ExternalStorageRunner.Create(null, @namespace: null, payloadCache: null);
        var reference = ExternalStorageReferences.CreateReferencePayload(
            "my-driver",
            new Dictionary<string, string> { ["key"] = "k" },
            originalSizeBytes: 1024);
        var payloads = new Payloads { Payloads_ = { reference } };

        var error = await Assert.ThrowsAsync<ExternalStorageNotConfiguredException>(
            () => runner.RetrieveAsync(PayloadVisitors.Walk, payloads, metrics: null, CancellationToken.None));
        Assert.Contains("[TMPRL1105]", error.Message);
    }

    [Fact]
    public async Task Create_NoStorage_LeavesNonReferenceAlone()
    {
        var runner = ExternalStorageRunner.Create(null, @namespace: null, payloadCache: null);
        var plain = new Payload { Data = ByteString.CopyFromUtf8("not a reference") };
        var payloads = new Payloads { Payloads_ = { plain } };

        // Must not throw.
        await runner.RetrieveAsync(PayloadVisitors.Walk, payloads, metrics: null, CancellationToken.None);
    }

    [Fact]
    public async Task Create_NoStorage_PreservesNormalPayloadCollection()
    {
        var runner = ExternalStorageRunner.Create(null, @namespace: null, payloadCache: null);
        var payloads = new Payloads
        {
            Payloads_ =
            {
                new Payload { Data = ByteString.CopyFromUtf8("a") },
                new Payload { Data = ByteString.CopyFromUtf8("b") },
            },
        };

        await runner.RetrieveAsync(PayloadVisitors.Walk, payloads, metrics: null, CancellationToken.None);

        Assert.Equal(2, payloads.Payloads_.Count);
        Assert.Equal("a", payloads.Payloads_[0].Data.ToStringUtf8());
        Assert.Equal("b", payloads.Payloads_[1].Data.ToStringUtf8());
    }

    [Fact]
    public async Task Create_WithStorage_RetrievesReference()
    {
        var driver = new RetrieveFuncDriver("my-driver", _ =>
            Task.FromResult<IReadOnlyCollection<Payload>>(
                new[] { new Payload { Data = ByteString.CopyFromUtf8("retrieved") } }));
        var runner = ExternalStorageRunner.Create(
            new ExternalStorage(driver), @namespace: null, payloadCache: null);
        var reference = ExternalStorageReferences.CreateReferencePayload(
            "my-driver",
            new Dictionary<string, string> { ["key"] = "k" },
            originalSizeBytes: 1024);
        var payloads = new Payloads { Payloads_ = { reference } };

        await runner.RetrieveAsync(PayloadVisitors.Walk, payloads, metrics: null, CancellationToken.None);

        // Configured storage retrieves the reference from the driver.
        Assert.Equal("retrieved", payloads.Payloads_[0].Data.ToStringUtf8());
    }

    [Fact]
    public async Task StoreAsync_RecordsWhatWasOffloaded()
    {
        var size = Sized(100).CalculateSize();
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1));
        var metrics = new StorageOperationMetricsBuilder();

        await runner.StoreAsync(
            new[] { Sized(100), Sized(100) }, null, metrics, default);

        var proto = metrics.ToProto();
        Assert.NotNull(proto);
        Assert.Equal(2ul, proto!.PayloadCount);
        Assert.Equal((ulong)(2 * size), proto.TotalSizeBytes);
        Assert.Equal(new[] { "mem" }, proto.DriverNames);
    }

    [Fact]
    public async Task StoreAsync_TwoDrivers_RecordsBothSortedDriverNames()
    {
        var a = new MapDriver("a");
        var b = new MapDriver("b");
        var storage = new ExternalStorage(
            new IStorageDriver[] { a, b },
            (context, payload) => payload.Data[0] == (byte)'a' ? a : b)
        {
            PayloadSizeThreshold = 1,
        };
        var metrics = new StorageOperationMetricsBuilder();

        await Runner(storage).StoreAsync(
            new[] { Filled((byte)'a', 50), Filled((byte)'b', 50) }, null, metrics, default);

        var proto = metrics.ToProto();
        Assert.NotNull(proto);
        Assert.Equal(2ul, proto!.PayloadCount);
        Assert.Equal(new[] { "a", "b" }, proto.DriverNames);
    }

    [Fact]
    public async Task StoreAsync_NothingOffloaded_RecordsNothing()
    {
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1_000_000));
        var metrics = new StorageOperationMetricsBuilder();

        await runner.StoreAsync(new[] { Sized(8) }, null, metrics, default);

        // A pass that moved no payloads leaves the completion field unset.
        Assert.Null(metrics.ToProto());
    }

    [Fact]
    public async Task RetrieveAsync_RecordsWhatWasRetrieved()
    {
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1));
        var references = await runner.StoreAsync(
            new[] { Sized(100), Sized(100) }, null, metrics: null, default);
        var retrievedSize = Sized(100).CalculateSize();
        var metrics = new StorageOperationMetricsBuilder();

        await runner.RetrieveAsync(references, metrics, default);

        var proto = metrics.ToProto();
        Assert.NotNull(proto);
        Assert.Equal(2ul, proto!.PayloadCount);
        Assert.Equal((ulong)(2 * retrievedSize), proto.TotalSizeBytes);
        Assert.Equal(new[] { "mem" }, proto.DriverNames);
    }

    [Fact]
    public async Task StoreAsync_Message_RecordsThroughTheVisitor()
    {
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1));
        var message = new Payloads { Payloads_ = { Sized(100), Sized(100) } };
        var metrics = new StorageOperationMetricsBuilder();

        await runner.StoreAsync(PayloadVisitors.Walk, message, null, null, metrics, default);

        var proto = metrics.ToProto();
        Assert.NotNull(proto);
        Assert.Equal(2ul, proto!.PayloadCount);
        Assert.Equal(new[] { "mem" }, proto.DriverNames);
    }

    [Fact]
    public async Task RetrieveAsync_Message_RecordsThroughTheVisitor()
    {
        var runner = Runner(Storage(new MapDriver("mem"), threshold: 1));
        var message = new Payloads { Payloads_ = { Sized(100) } };
        await runner.StoreAsync(PayloadVisitors.Walk, message, null, null, metrics: null, default);
        var metrics = new StorageOperationMetricsBuilder();

        await runner.RetrieveAsync(PayloadVisitors.Walk, message, metrics, default);

        var proto = metrics.ToProto();
        Assert.NotNull(proto);
        Assert.Equal(1ul, proto!.PayloadCount);
        Assert.Equal(new[] { "mem" }, proto.DriverNames);
    }

    [Fact]
    public void StorageOperationMetricsBuilder_Empty_ProducesNull()
    {
        Assert.Null(new StorageOperationMetricsBuilder().ToProto());
    }

    [Fact]
    public void StorageOperationMetricsBuilder_Record_AggregatesAndSpansConcurrentOperations()
    {
        var metrics = new StorageOperationMetricsBuilder();
        // Timestamps in whole seconds of stopwatch ticks, so the span is an exact number of
        // seconds on any platform rather than a sub-microsecond value that rounds to zero. Two
        // overlapping operations run from the earliest start (0s) to the latest end (2s).
        var second = System.Diagnostics.Stopwatch.Frequency;
        metrics.Record("b", payloadCount: 1, totalSizeBytes: 10, startTimestamp: second, endTimestamp: 2 * second);
        metrics.Record("a", payloadCount: 2, totalSizeBytes: 20, startTimestamp: 0, endTimestamp: second);

        var proto = metrics.ToProto();
        Assert.NotNull(proto);
        Assert.Equal(3ul, proto!.PayloadCount);
        Assert.Equal(30ul, proto.TotalSizeBytes);
        Assert.Equal(new[] { "a", "b" }, proto.DriverNames);
        // The span is the latest end (2s) minus the earliest start (0s), not either operation alone.
        Assert.Equal(2.0, proto.TotalDuration.ToTimeSpan().TotalSeconds, 6);
    }

    private static ExternalStorageRunner Runner(ExternalStorage storage, string? ns = null) =>
        new ExternalStorageRunner(
            storage,
            ns,
            UnboundedStorageDriverLimiter<Payload>.Instance,
            UnboundedStorageDriverLimiter<StorageDriverClaim>.Instance,
            payloadCache: null);

    private static ExternalStorage Storage(IStorageDriver driver, int threshold) =>
        new ExternalStorage(driver) { PayloadSizeThreshold = threshold };

    private static Payload Filled(byte b, int bytes) => new Payload()
    {
        Data = ByteString.CopyFrom(Enumerable.Repeat(b, bytes).ToArray()),
    };

    private static Payload Sized(int bytes) => Filled((byte)'x', bytes);

    private sealed class MapDriver : IStorageDriver
    {
        public MapDriver(string name) => Name = name;

        public string Name { get; }

        public string Type => "test.mapdriver";

        public Dictionary<string, Payload> Stored { get; } = new();

        public List<int> Batches { get; } = new();

        public List<StorageDriverStoreContext> StoreContexts { get; } = new();

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken)
        {
            Batches.Add(payloads.Count);
            StoreContexts.Add(context);
            var claims = new List<StorageDriverClaim>();
            foreach (var payload in payloads)
            {
                var key = $"k{Stored.Count}";
                // Kept as handed over rather than copied, as an in-memory or deferred-upload driver
                // would, so a runner that mutates a payload after giving it away is caught.
                Stored[key] = payload;
                claims.Add(new StorageDriverClaim(new Dictionary<string, string> { ["key"] = key }));
            }
            return Task.FromResult<IReadOnlyCollection<StorageDriverClaim>>(claims);
        }

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken)
        {
            Batches.Add(claims.Count);
            var payloads = claims.Select(c => Stored[c.ClaimData["key"]]).ToList();
            return Task.FromResult<IReadOnlyCollection<Payload>>(payloads);
        }
    }

    private sealed class AsyncBarrier
    {
        private readonly int count;
        private readonly TaskCompletionSource<bool> released = new();
        private int arrived;

        public AsyncBarrier(int count) => this.count = count;

        public Task<bool> SignalAndWaitAsync()
        {
            if (Interlocked.Increment(ref arrived) == count)
            {
                released.TrySetResult(true);
            }
            return released.Task;
        }
    }

    private sealed class BarrierDriver : IStorageDriver
    {
        private readonly AsyncBarrier barrier;

        public BarrierDriver(string name, AsyncBarrier barrier)
        {
            Name = name;
            this.barrier = barrier;
        }

        public string Name { get; }

        public string Type => "test.barrierdriver";

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public async Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken)
        {
            await barrier.SignalAndWaitAsync();
            return claims
                .Select(c => new Payload() { Data = ByteString.CopyFromUtf8(c.ClaimData["key"]) })
                .ToList();
        }
    }

    private sealed class RetrieveFuncDriver : IStorageDriver
    {
        private readonly Func<CancellationToken, Task<IReadOnlyCollection<Payload>>> retrieve;

        public RetrieveFuncDriver(
            string name, Func<CancellationToken, Task<IReadOnlyCollection<Payload>>> retrieve)
        {
            Name = name;
            this.retrieve = retrieve;
        }

        public string Name { get; }

        public string Type => "test.retrievefuncdriver";

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken) =>
            retrieve(cancellationToken);
    }

    private sealed class MiscountDriver : IStorageDriver
    {
        public MiscountDriver(string name) => Name = name;

        public string Name { get; }

        public string Type => "test.miscountdriver";

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<StorageDriverClaim>>(Array.Empty<StorageDriverClaim>());

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyCollection<Payload>>(Array.Empty<Payload>());
    }
}
