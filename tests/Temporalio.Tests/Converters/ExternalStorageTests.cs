namespace Temporalio.Tests.Converters;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Temporalio.Api.Common.V1;
using Temporalio.Converters;
using Xunit;
using Xunit.Abstractions;

public class ExternalStorageTests : TestBase
{
    public ExternalStorageTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public void NewExternalStorage_Defaults_AreApplied()
    {
        var driver = new StubStorageDriver();
        var storage = new ExternalStorage(driver);

        Assert.Equal(256 * 1024, storage.PayloadSizeThreshold);
        Assert.Equal(64, storage.Concurrency.MaxDriverOperations);
        Assert.Equal(8, storage.Concurrency.MaxOperationsPerMessage);
        Assert.Same(driver, Assert.Single(storage.Drivers));
        Assert.Same(driver, storage.DriverSelector(new StorageDriverSelectContext(), new Payload()));
    }

    [Fact]
    public void NewExternalStorage_InitProperties_AreApplied()
    {
        var storage = new ExternalStorage(new StubStorageDriver())
        {
            PayloadSizeThreshold = 0,
            Concurrency = ExternalStorageConcurrency.Default with
            {
                MaxDriverOperations = 5,
                MaxOperationsPerMessage = 2,
            },
        };

        // Zero means offload everything rather than disabling offload.
        Assert.Equal(0, storage.PayloadSizeThreshold);
        Assert.Equal(5, storage.Concurrency.MaxDriverOperations);
        Assert.Equal(2, storage.Concurrency.MaxOperationsPerMessage);
    }

    [Fact]
    public void Concurrency_DefaultWith_CopiesUnsetLimitsAndStillValidates()
    {
        var custom = ExternalStorageConcurrency.Default with { MaxOperationsPerMessage = 5 };

        Assert.Equal(5, custom.MaxOperationsPerMessage);
        Assert.Equal(64, custom.MaxDriverOperations);
        Assert.Equal(8, ExternalStorageConcurrency.Default.MaxOperationsPerMessage);

        // A "with" expression assigns through the init accessor, so the range check still runs.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ExternalStorageConcurrency.Default with { MaxOperationsPerMessage = 0 });
    }

    [Fact]
    public void NewConcurrency_MaxDriverOperationsBelowOne_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExternalStorageConcurrency { MaxDriverOperations = 0 });

    [Fact]
    public void NewConcurrency_MaxOperationsPerMessageBelowOne_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExternalStorageConcurrency { MaxOperationsPerMessage = 0 });

    [Fact]
    public void NewExternalStorage_NullConcurrency_Throws() =>
        Assert.Throws<ArgumentNullException>(() =>
            new ExternalStorage(new StubStorageDriver()) { Concurrency = null! });

    [Fact]
    public void NewExternalStorage_NullSingleDriver_NamesTheParameterTheCallerUsed()
    {
        var err = Assert.Throws<ArgumentNullException>(() => new ExternalStorage(null!));

        Assert.Equal("driver", err.ParamName);
    }

    [Fact]
    public void NewExternalStorage_NoDrivers_Throws()
    {
        var err = Assert.Throws<ArgumentException>(
            () => new ExternalStorage(
                Array.Empty<IStorageDriver>(), (context, payload) => null));
        Assert.Contains("At least one driver", err.Message);
    }

    [Fact]
    public void NewExternalStorage_EmptyDriverName_Throws()
    {
        // The name is the routing key in history, so an unnamed driver is unresolvable on read.
        var err = Assert.Throws<ArgumentException>(
            () => new ExternalStorage(new StubStorageDriver(name: string.Empty)));
        Assert.Contains("cannot be null or empty", err.Message);
    }

    [Fact]
    public void NewExternalStorage_DuplicateDriverNames_Throws()
    {
        var err = Assert.Throws<ArgumentException>(() => new ExternalStorage(
            new[] { new StubStorageDriver(name: "dup"), new StubStorageDriver(name: "dup") },
            (context, payload) => null));
        Assert.Contains("Multiple drivers given with name 'dup'", err.Message);
    }

    [Fact]
    public void NewExternalStorage_MultipleDriversWithSelector_IsAllowed()
    {
        var first = new StubStorageDriver(name: "a");
        var storage = new ExternalStorage(
            new[] { first, new StubStorageDriver(name: "b") },
            (context, payload) => first);

        Assert.Equal(2, storage.Drivers.Count);
        Assert.Same(
            first, storage.DriverSelector(new StorageDriverSelectContext(), new Payload()));
    }

    [Fact]
    public void NewExternalStorage_NullSelector_Throws() =>
        Assert.Throws<ArgumentNullException>(() => new ExternalStorage(
            new[] { new StubStorageDriver(name: "a"), new StubStorageDriver(name: "b") }, null!));

    [Fact]
    public void NewExternalStorage_NegativeThreshold_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ExternalStorage(new StubStorageDriver())
            {
                PayloadSizeThreshold = -1,
            });

    [Fact]
    public void NewExternalStorage_MutatedDriverList_DoesNotAffectStorage()
    {
        var driver = new StubStorageDriver();
        var drivers = new List<IStorageDriver> { driver };
        var storage = new ExternalStorage(drivers, (context, payload) => driver);

        drivers.Add(new StubStorageDriver(name: "added"));

        Assert.Single(storage.Drivers);
        Assert.Null(storage.GetDriver("added"));
    }

    [Fact]
    public void GetDriver_ByName_ResolvesRegisteredDriver()
    {
        var driver = new StubStorageDriver(name: "known");
        var storage = new ExternalStorage(driver);

        Assert.Same(driver, storage.GetDriver("known"));
        Assert.Null(storage.GetDriver("unknown"));
    }

    [Fact]
    public void StoreContext_NoTarget_IsAllowed()
    {
        // Some payloads, such as a schedule's memo, belong to no execution the SDK can name.
        var context = new StorageDriverStoreContext();

        Assert.Null(context.Target);
        // The limiter defaults rather than being left null.
        Assert.NotNull(context.Limiter);
    }

    [Fact]
    public void Target_ActivityAndWorkflow_AreDistinctTypes()
    {
        IStorageDriverTargetInfo workflow =
            new IStorageDriverTargetInfo.Workflow("ns", "wf-id", "run-id", "wf-type");
        IStorageDriverTargetInfo activity =
            new IStorageDriverTargetInfo.Activity("ns", "act-id", "run-id", "act-type");

        Assert.IsType<IStorageDriverTargetInfo.Workflow>(workflow);
        Assert.IsType<IStorageDriverTargetInfo.Activity>(activity);
        Assert.NotEqual<object>(workflow, activity);
    }

    [Fact]
    public void NexusTarget_FromSerializationContext_TreatsAnEmptyEndpointAsUnknown()
    {
        Assert.Equal(
            new IStorageDriverTargetInfo.Nexus("endpoint", "service", "operation"),
            IStorageDriverTargetInfo.Nexus.FromSerializationContext(
                new("endpoint", "service", "operation")));
        Assert.Equal(
            new IStorageDriverTargetInfo.Nexus(null, "service", "operation"),
            IStorageDriverTargetInfo.Nexus.FromSerializationContext(
                new(string.Empty, "service", "operation")));
    }

    [Fact]
    public void Claim_EqualContentInSeparateDictionaries_IsEqual()
    {
        // Separate dictionary instances: the generated record equality would compare these by
        // reference and report them unequal.
        var first = new StorageDriverClaim(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var second = new StorageDriverClaim(new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void Claim_SameKeysAndValuesPairedDifferently_DoNotShareAHashCode()
    {
        // Folding key and value hashes in separately would make these collide, since both claims
        // hold the same keys and the same values and differ only in how they are paired.
        var first = new StorageDriverClaim(new Dictionary<string, string> { ["a"] = "b", ["c"] = "d" });
        var second = new StorageDriverClaim(new Dictionary<string, string> { ["a"] = "d", ["c"] = "b" });

        Assert.NotEqual(first, second);
        Assert.NotEqual(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void Claim_DifferentClaimData_IsNotEqual()
    {
        var claim = new StorageDriverClaim(new Dictionary<string, string> { ["key"] = "k" });

        Assert.NotEqual(claim, new StorageDriverClaim(new Dictionary<string, string> { ["key"] = "other" }));
        Assert.NotEqual(claim, new StorageDriverClaim(new Dictionary<string, string> { ["another"] = "k" }));
        Assert.NotEqual(
            claim,
            new StorageDriverClaim(new Dictionary<string, string> { ["key"] = "k", ["extra"] = "e" }));
    }

    [Fact]
    public void DriverTypes_ReportsDistinctTypes()
    {
        var s3 = new StubStorageDriver("s3", "aws.s3driver");
        var gcsA = new StubStorageDriver("gcs-a", "gcp.gcsdriver");
        var gcsB = new StubStorageDriver("gcs-b", "gcp.gcsdriver");
        var storage = new ExternalStorage(
            new IStorageDriver[] { s3, gcsA, gcsB }, (context, payload) => s3);

        // Two drivers share the gcs type, so it is reported once.
        Assert.Equal(new[] { "aws.s3driver", "gcp.gcsdriver" }, storage.GetDistinctDriverTypes());
    }

    private class StubStorageDriver : IStorageDriver
    {
        private readonly string name;
        private readonly string type;

        public StubStorageDriver(string name = "stub", string type = "test.stubdriver")
        {
            this.name = name;
            this.type = type;
        }

        public string Name => name;

        public string Type => type;

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }
}
