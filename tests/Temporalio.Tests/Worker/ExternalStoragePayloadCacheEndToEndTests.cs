namespace Temporalio.Tests.Worker;

using System.Collections.Concurrent;
using Temporalio.Activities;
using Temporalio.Api.Common.V1;
using Temporalio.Client;
using Temporalio.Converters;
using Temporalio.Runtime;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;
using Xunit.Abstractions;

public class ExternalStoragePayloadCacheEndToEndTests : WorkflowEnvironmentTestBase
{
    public ExternalStoragePayloadCacheEndToEndTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [Workflow]
    public class ResultWorkflow
    {
        [WorkflowRun]
        public async Task<string> RunAsync(string input) => $"result: {input}";
    }

    [Workflow]
    public class StartWorkflowFromActivityWorkflow
    {
        [WorkflowRun]
        public Task<string> RunAsync(string otherTaskQueue) =>
            Workflow.ExecuteActivityAsync(
                (StartWorkflowActivities act) => act.StartWorkflowAsync(otherTaskQueue),
                new() { StartToCloseTimeout = TimeSpan.FromSeconds(30) });
    }

    public class StartWorkflowActivities
    {
        [Activity]
        public async Task<string> StartWorkflowAsync(string otherTaskQueue)
        {
            var handle = await ActivityExecutionContext.Current.TemporalClient.StartWorkflowAsync(
                (ResultWorkflow wf) => wf.RunAsync("from activity"),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: otherTaskQueue));
            return handle.Id;
        }
    }

    [Workflow]
    public class EncodeMarkerWorkflow
    {
        [WorkflowRun]
        public Task<string> RunAsync() =>
            Workflow.ExecuteActivityAsync(
                (EncodeMarkerActivities act) => act.EncodeMarkerAsync(),
                new() { StartToCloseTimeout = TimeSpan.FromSeconds(30) });
    }

    public class EncodeMarkerActivities
    {
        [Activity]
        public async Task<string> EncodeMarkerAsync()
        {
            await ActivityExecutionContext.Current.Info.DataConverter.ToPayloadAsync("marker");
            return "done";
        }
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_InputStoredByClient_WorkerReadsItFromCache()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var driver = new CountingStorageDriver("mem");
        var client = await ClientAsync(driver, new InMemoryPayloadCache(), meter);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        var result = await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        Assert.Equal("result: hello", result);
        Assert.Equal(0, driver.RetrieveCount);
        var workerHit = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_hit"),
            value => value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, workerHit.Value);
        Assert.Equal(client.Options.Namespace, workerHit.Tags["namespace"]);
        Assert.Equal(taskQueue, workerHit.Tags["task_queue"]);
        var clientHit = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_hit"),
            value => !value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, clientHit.Value);
        Assert.Equal(client.Options.Namespace, clientHit.Tags["namespace"]);
        Assert.All(
            meter.Metrics.Where(m => m.Name == "temporal_payload_cache_lookup_hit_bytes"),
            metric => Assert.Equal("By", metric.Unit));
        var hitBytes = MetricValues(meter, "temporal_payload_cache_lookup_hit_bytes").ToList();
        Assert.Equal(2, hitBytes.Count);
        Assert.All(hitBytes, value => Assert.True((long)value.Value > 0));
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WorkerOnCustomClient_UsesClientOptionsCache()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var driver = new CountingStorageDriver("mem");
        var client = await ClientAsync(driver, new InMemoryPayloadCache(), meter);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            new ForwardingWorkerClient(client),
            new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        var result = await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        Assert.Equal("result: hello", result);
        Assert.Equal(0, driver.RetrieveCount);
        var workerHit = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_hit"),
            value => value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, workerHit.Value);
        Assert.Equal(taskQueue, workerHit.Tags["task_queue"]);
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_PayloadNotInCache_RecordsMiss()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var client = await ClientAsync(
            new CountingStorageDriver("mem"), new InMemoryPayloadCache { MaxEntries = 0 }, meter);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        var workerMiss = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_miss"),
            value => value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, workerMiss.Value);
        Assert.Equal(taskQueue, workerMiss.Tags["task_queue"]);
        var clientMiss = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_miss"),
            value => !value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, clientMiss.Value);
        Assert.Equal(client.Options.Namespace, clientMiss.Tags["namespace"]);
        Assert.Empty(MetricValues(meter, "temporal_payload_cache_lookup_hit"));
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_CacheLookupThrows_RecordsMiss()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var driver = new CountingStorageDriver("mem");
        var client = await ClientAsync(driver, new ThrowingGetCache(), meter);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        var result = await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        Assert.Equal("result: hello", result);
        Assert.Equal(2, driver.RetrieveCount);
        var workerMiss = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_miss"),
            value => value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, workerMiss.Value);
        var clientMiss = Assert.Single(
            MetricValues(meter, "temporal_payload_cache_lookup_miss"),
            value => !value.Tags.ContainsKey("task_queue"));
        Assert.Equal(1L, clientMiss.Value);
        Assert.Empty(MetricValues(meter, "temporal_payload_cache_lookup_hit"));
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_WorkerClientReplaced_ActivityConverterUsesNewClientCache()
    {
        var driver = new CountingStorageDriver("mem");
        var originalCache = new CountingCache();
        var replacementCache = new CountingCache();
        var originalClient = await ClientAsync(driver, originalCache, meter: null);
        var replacementClient = await ClientAsync(driver, replacementCache, meter: null);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            originalClient,
            new TemporalWorkerOptions(taskQueue)
                .AddWorkflow<EncodeMarkerWorkflow>()
                .AddAllActivities(new EncodeMarkerActivities()));
        worker.Client = replacementClient;
        var result = await worker.ExecuteAsync(() => replacementClient.ExecuteWorkflowAsync(
            (EncodeMarkerWorkflow wf) => wf.RunAsync(),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        Assert.Equal("done", result);
        Assert.Contains("\"marker\"", replacementCache.SetData);
        Assert.DoesNotContain("\"marker\"", originalCache.SetData);
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_CacheDeclines_RecordsRejection()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var client = await ClientAsync(
            new CountingStorageDriver("mem"), new InMemoryPayloadCache { MaxEntries = 0 }, meter);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        var rejections = MetricValues(meter, "temporal_payload_cache_rejection").ToList();
        Assert.All(rejections, value =>
        {
            Assert.Equal("declined", value.Tags["reason"]);
            Assert.Equal(client.Options.Namespace, value.Tags["namespace"]);
        });
        Assert.Equal(
            2,
            rejections.Count(value =>
                value.Tags.TryGetValue("task_queue", out var tag) && Equals(tag, taskQueue)));
        Assert.Equal(2, rejections.Count(value => !value.Tags.ContainsKey("task_queue")));
    }

    [Fact]
    public async Task StartWorkflowAsync_ClientOnly_RecordsNamespaceTaggedRejection()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var client = await ClientAsync(
            new CountingStorageDriver("mem"), new InMemoryPayloadCache { MaxEntries = 0 }, meter);

        var handle = await client.StartWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}"));
        await handle.TerminateAsync();

        var rejection = Assert.Single(MetricValues(meter, "temporal_payload_cache_rejection"));
        Assert.Equal(1L, rejection.Value);
        Assert.Equal("declined", rejection.Tags["reason"]);
        Assert.Equal(client.Options.Namespace, rejection.Tags["namespace"]);
        Assert.False(rejection.Tags.ContainsKey("task_queue"));
    }

    [Fact]
    public async Task StartWorkflowAsync_LazyClient_RecordsMetrics()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var connectionOptions = (TemporalConnectionOptions)Client.Connection.Options.Clone();
        connectionOptions.Runtime = new TemporalRuntime(new()
        {
            Telemetry = new() { Metrics = new() { CustomMetricMeter = meter } },
        });
        var client = new TemporalClient(
            TemporalConnection.CreateLazy(connectionOptions),
            CachingClientOptions(
                new CountingStorageDriver("mem"), new InMemoryPayloadCache { MaxEntries = 0 }));

        var handle = await client.StartWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}"));
        await handle.TerminateAsync();

        var rejection = Assert.Single(MetricValues(meter, "temporal_payload_cache_rejection"));
        Assert.Equal(client.Options.Namespace, rejection.Tags["namespace"]);
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_NoMetricsConfigured_UsesCache()
    {
        var driver = new CountingStorageDriver("mem");
        var connection = (await ConnectClientWithRuntimeAsync(new TemporalRuntime(new()))).Connection;
        var client = new TemporalClient(
            connection, CachingClientOptions(driver, new InMemoryPayloadCache()));
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        var result = await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        Assert.Equal("result: hello", result);
        Assert.Equal(0, driver.RetrieveCount);
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_ActivityUsesClient_RecordsNamespaceTaggedMetrics()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var client = await ClientAsync(
            new CountingStorageDriver("mem"), new InMemoryPayloadCache { MaxEntries = 0 }, meter);
        var taskQueue = $"tq-{Guid.NewGuid()}";
        var activities = new StartWorkflowActivities();

        using var worker = new TemporalWorker(
            client,
            new TemporalWorkerOptions(taskQueue)
                .AddWorkflow<StartWorkflowFromActivityWorkflow>()
                .AddAllActivities(activities));
        var startedWorkflowId = await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (StartWorkflowFromActivityWorkflow wf) => wf.RunAsync($"tq-{Guid.NewGuid()}"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));
        await client.GetWorkflowHandle(startedWorkflowId).TerminateAsync();

        var clientRejections = MetricValues(meter, "temporal_payload_cache_rejection")
            .Where(value => !value.Tags.ContainsKey("task_queue"))
            .ToList();
        Assert.Equal(3, clientRejections.Count);
        Assert.All(clientRejections, value =>
            Assert.Equal(client.Options.Namespace, value.Tags["namespace"]));
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_CustomMetricPrefix_PrefixesCacheMetrics()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var client = await ClientAsync(
            new CountingStorageDriver("mem"), new InMemoryPayloadCache(), meter, "custom_");
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        var names = meter.Metrics.Select(m => m.Name).ToList();
        Assert.Contains("custom_payload_cache_lookup_hit", names);
        Assert.Contains("custom_payload_cache_lookup_hit_bytes", names);
        Assert.Contains("custom_payload_cache_lookup_miss", names);
        Assert.Contains("custom_payload_cache_rejection", names);
        Assert.DoesNotContain(names, name => name.StartsWith("temporal_payload_cache_"));
        Assert.Equal(2, MetricValues(meter, "custom_payload_cache_lookup_hit").Count());
    }

    [Fact]
    public async Task ExecuteWorkflowAsync_EmptyMetricPrefix_UsesSamePrefixAsCoreMetrics()
    {
        var meter = new TestUtils.CaptureMetricMeter();
        var client = await ClientAsync(
            new CountingStorageDriver("mem"), new InMemoryPayloadCache(), meter, string.Empty);
        var taskQueue = $"tq-{Guid.NewGuid()}";

        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        await worker.ExecuteAsync(() => client.ExecuteWorkflowAsync(
            (ResultWorkflow wf) => wf.RunAsync("hello"),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue)));

        var coreMetric = meter.Metrics
            .Select(m => m.Name)
            .First(name => name.EndsWith("workflow_completed"));
        var corePrefix = coreMetric.Substring(0, coreMetric.Length - "workflow_completed".Length);
        Assert.Equal("temporal_", corePrefix);
        Assert.Contains(meter.Metrics, m => m.Name == corePrefix + "payload_cache_lookup_hit");
    }

    [Fact]
    public async Task ReplayWorkflowAsync_DataConverterFromCachingClient_DoesNotUseCache()
    {
        var cache = new CountingCache();
        var client = await ClientAsync(new CountingStorageDriver("mem"), cache, meter: null);
        var taskQueue = $"tq-{Guid.NewGuid()}";
        using var worker = new TemporalWorker(
            client, new TemporalWorkerOptions(taskQueue).AddWorkflow<ResultWorkflow>());
        var history = await worker.ExecuteAsync(async () =>
        {
            var handle = await client.StartWorkflowAsync(
                (ResultWorkflow wf) => wf.RunAsync("hello"),
                new(id: $"workflow-{Guid.NewGuid()}", taskQueue: taskQueue));
            await handle.GetResultAsync();
            return await handle.FetchHistoryAsync();
        });
        var lookupsBeforeReplay = cache.GetCount;

        var replay = await new WorkflowReplayer(new WorkflowReplayerOptions
        {
            DataConverter = client.Options.DataConverter,
        }.AddWorkflow<ResultWorkflow>()).ReplayWorkflowAsync(history);

        Assert.Null(replay.ReplayFailure);
        Assert.Equal(lookupsBeforeReplay, cache.GetCount);
    }

    private static IEnumerable<(object Value, Dictionary<string, object> Tags)> MetricValues(
        TestUtils.CaptureMetricMeter meter, string name) =>
        meter.Metrics.Where(m => m.Name == name).SelectMany(m => m.Values);

    private async Task<TemporalClient> ClientAsync(
        IStorageDriver driver,
        IPayloadCache cache,
        TestUtils.CaptureMetricMeter? meter,
        string? metricPrefix = null)
    {
        var connection = meter == null
            ? Client.Connection
            : (await ConnectClientWithRuntimeAsync(new TemporalRuntime(new()
            {
                Telemetry = new()
                {
                    Metrics = new() { CustomMetricMeter = meter, MetricPrefix = metricPrefix },
                },
            }))).Connection;
        return new TemporalClient(connection, CachingClientOptions(driver, cache));
    }

    private TemporalClientOptions CachingClientOptions(IStorageDriver driver, IPayloadCache cache)
    {
        var options = (TemporalClientOptions)Client.Options.Clone();
        options.DataConverter = DataConverter.Default with
        {
            ExternalStorage = new ExternalStorage(driver) { PayloadSizeThreshold = 1 },
        };
        options.PayloadCache = cache;
        return options;
    }

    private sealed class ForwardingWorkerClient : IWorkerClient
    {
        private readonly TemporalClient inner;

        public ForwardingWorkerClient(TemporalClient inner) => this.inner = inner;

        public TemporalClientOptions Options => inner.Options;

        public IBridgeClientProvider BridgeClientProvider => inner.BridgeClientProvider;
    }

    private sealed class CountingStorageDriver : IStorageDriver
    {
        private readonly ConcurrentDictionary<string, Payload> stored = new();
        private int retrieveCount;

        public CountingStorageDriver(string name) => Name = name;

        public string Name { get; }

        public string Type => "test.counting";

        public int RetrieveCount => retrieveCount;

        public Task<IReadOnlyCollection<StorageDriverClaim>> StoreAsync(
            StorageDriverStoreContext context,
            IReadOnlyCollection<Payload> payloads,
            CancellationToken cancellationToken)
        {
            var claims = new List<StorageDriverClaim>();
            foreach (var payload in payloads)
            {
                var key = Guid.NewGuid().ToString();
                stored[key] = payload;
                claims.Add(new StorageDriverClaim(new Dictionary<string, string> { ["key"] = key }));
            }

            return Task.FromResult<IReadOnlyCollection<StorageDriverClaim>>(claims);
        }

        public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            StorageDriverRetrieveContext context,
            IReadOnlyCollection<StorageDriverClaim> claims,
            CancellationToken cancellationToken)
        {
            Interlocked.Add(ref retrieveCount, claims.Count);
            return Task.FromResult<IReadOnlyCollection<Payload>>(
                claims.Select(c => stored[c.ClaimData["key"]]).ToList());
        }
    }

    private sealed class ThrowingGetCache : IPayloadCache
    {
        public Task<Payload?> GetAsync(string key, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("lookup failed");

        public Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class CountingCache : IPayloadCache
    {
        private readonly InMemoryPayloadCache inner = new();
        private readonly ConcurrentQueue<string> setData = new();
        private int getCount;

        public int GetCount => getCount;

        public IEnumerable<string> SetData => setData;

        public Task<Payload?> GetAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref getCount);
            return inner.GetAsync(key, cancellationToken);
        }

        public Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken)
        {
            setData.Enqueue(payload.Data.ToStringUtf8());
            return inner.SetAsync(key, payload, cancellationToken);
        }
    }
}
