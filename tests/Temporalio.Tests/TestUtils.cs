using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Temporalio.Client;
using Temporalio.Common;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Runtime;
using Xunit;

namespace Temporalio.Tests;

public static class TestUtils
{
    public static string ReadAllFileText(
        string relativePath, [CallerFilePath] string sourceFilePath = "") =>
        File.ReadAllText(Path.Join(sourceFilePath, "..", relativePath));

    public static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public record LogEntry(
        LogLevel Level,
        EventId EventId,
        object? State,
        Exception? Exception,
        string Formatted,
        Dictionary<string, object?> ScopeValues);

    public sealed class LogCaptureFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<LogEntry> logs = new();
        private readonly ILoggerFactory underlying;
        private readonly IExternalScopeProvider scopeProvider = new LoggerExternalScopeProvider();

        public LogCaptureFactory(ILoggerFactory underlying) => this.underlying = underlying;

        public IReadOnlyCollection<LogEntry> Logs => logs;

        public void ClearLogs() => logs.Clear();

        public void AddProvider(ILoggerProvider provider) => underlying.AddProvider(provider);

        public ILogger CreateLogger(string categoryName) =>
            new LogCaptureLogger(underlying.CreateLogger(categoryName), logs, scopeProvider);

        public void Dispose()
        {
            // Do not dispose underlying log factory, it was created externally
        }
    }

    public class LogCaptureLogger : ILogger
    {
        private readonly ILogger underlying;
        private readonly ConcurrentQueue<LogEntry> logs;
        private readonly IExternalScopeProvider scopeProvider;

        internal LogCaptureLogger(
            ILogger underlying,
            ConcurrentQueue<LogEntry> logs,
            IExternalScopeProvider scopeProvider)
        {
            this.underlying = underlying;
            this.logs = logs;
            this.scopeProvider = scopeProvider;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            new CompositeDisposable(scopeProvider.Push(state), underlying.BeginScope(state)!);

        public bool IsEnabled(LogLevel logLevel) => underlying.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Collect scopes
            var allScopeValues = new Dictionary<string, object?>();
            scopeProvider.ForEachScope(
                (state, allScopeValues) =>
                {
                    if (state is IEnumerable<KeyValuePair<string, object?>> scopeValues)
                    {
                        foreach (var kv in scopeValues)
                        {
                            allScopeValues[kv.Key] = kv.Value;
                        }
                    }
                },
                allScopeValues);
            logs.Enqueue(new(
                logLevel,
                eventId,
                state,
                exception,
                formatter.Invoke(state, exception),
                allScopeValues));
            underlying.Log(logLevel, eventId, state, exception, formatter);
        }
    }

    private record CompositeDisposable(params IDisposable[] Disposables) : IDisposable
    {
        public void Dispose()
        {
            foreach (var d in Disposables)
            {
                d.Dispose();
            }
        }
    }

    public class CaptureMetricMeter : ICustomMetricMeter
    {
        public ConcurrentQueue<CaptureMetric> Metrics { get; } = new();

        public ICustomMetricCounter<T> CreateCounter<T>(
            string name, string? unit, string? description)
            where T : struct =>
            CreateMetric<T, ICustomMetricCounter<T>>(name, unit, description);

        public ICustomMetricHistogram<T> CreateHistogram<T>(
            string name, string? unit, string? description)
            where T : struct =>
            CreateMetric<T, ICustomMetricHistogram<T>>(name, unit, description);

        public ICustomMetricGauge<T> CreateGauge<T>(
            string name, string? unit, string? description)
            where T : struct =>
            CreateMetric<T, ICustomMetricGauge<T>>(name, unit, description);

        public object CreateTags(
            object? appendFrom, IReadOnlyCollection<KeyValuePair<string, object>> tags)
        {
            var dict = appendFrom == null ?
                new Dictionary<string, object>(tags.Count) :
                new Dictionary<string, object>((Dictionary<string, object>)appendFrom);
            foreach (var kv in tags)
            {
                dict[kv.Key] = kv.Value;
            }
            return dict;
        }

        private TMetric CreateMetric<TValue, TMetric>(string name, string? unit, string? description)
            where TValue : struct
        {
            var metric = new CaptureMetric<TValue>(name, unit, description);
            Metrics.Enqueue(metric);
            return (TMetric)(object)metric;
        }
    }

    public abstract record CaptureMetric(string Name, string? Unit, string? Description)
    {
        public ConcurrentQueue<(object Value, Dictionary<string, object> Tags)> Values { get; } = new();
    }

    public record CaptureMetric<T>(string Name, string? Unit, string? Description)
        : CaptureMetric(Name, Unit, Description), ICustomMetricCounter<T>, ICustomMetricHistogram<T>, ICustomMetricGauge<T>
        where T : struct
    {
        public void Add(T value, object tags) => Values.Enqueue((value, (Dictionary<string, object>)tags));

        public void Record(T value, object tags) => Values.Enqueue((value, (Dictionary<string, object>)tags));

        public void Set(T value, object tags) => Values.Enqueue((value, (Dictionary<string, object>)tags));
    }

    public static async Task<Temporalio.Api.WorkflowService.V1.SetWorkerDeploymentRampingVersionResponse>
    SetRampingVersionAsync(
        ITemporalClient client,
        Google.Protobuf.ByteString conflictToken,
        WorkerDeploymentVersion version,
        int rampPercentage)
    {
        return await client.WorkflowService.SetWorkerDeploymentRampingVersionAsync(
            new()
            {
                Namespace = client.Options.Namespace,
                DeploymentName = version.DeploymentName,
#pragma warning disable CS0612
                Version = version.ToCanonicalString(),
#pragma warning restore CS0612
                ConflictToken = conflictToken,
                Percentage = rampPercentage,
            });
    }

    public static async Task<Temporalio.Api.WorkflowService.V1.DescribeWorkerDeploymentResponse>
    WaitUntilWorkerDeploymentVisibleAsync(ITemporalClient client, WorkerDeploymentVersion version) =>
        await AssertMore.EventuallyAsync(async () =>
        {
            try
            {
                var response = await client.WorkflowService.DescribeWorkerDeploymentAsync(
                    new()
                    {
                        Namespace = client.Options.Namespace,
                        DeploymentName = version.DeploymentName,
                    });

                Assert.Contains(
                    response.WorkerDeploymentInfo.VersionSummaries,
#pragma warning disable CS0612
                    vs => vs.Version == version.ToCanonicalString());
#pragma warning restore CS0612
                return response;
            }
            catch (RpcException)
            {
                throw new Xunit.Sdk.XunitException("Failed to describe worker deployment");
            }
        });

    public static async Task<Temporalio.Api.WorkflowService.V1.SetWorkerDeploymentCurrentVersionResponse>
    SetCurrentDeploymentVersionAsync(
        ITemporalClient client, Google.Protobuf.ByteString conflictToken, WorkerDeploymentVersion version)
    {
        return await client.WorkflowService.SetWorkerDeploymentCurrentVersionAsync(
            new()
            {
                Namespace = client.Options.Namespace,
                DeploymentName = version.DeploymentName,
#pragma warning disable CS0612
                Version = version.ToCanonicalString(),
#pragma warning restore CS0612
                ConflictToken = conflictToken,
            });
    }

    public static async Task WaitForRoutingConfigPropagationAsync(
        ITemporalClient client,
        string deploymentName,
        string expectedCurrentBuildId,
        string? expectedRampingBuildId = null)
    {
        await AssertMore.EventuallyAsync(async () =>
        {
            var response = await client.WorkflowService.DescribeWorkerDeploymentAsync(
                new()
                {
                    Namespace = client.Options.Namespace,
                    DeploymentName = deploymentName,
                });

            var info = response.WorkerDeploymentInfo;
            Assert.NotNull(info.RoutingConfig);
            Assert.NotNull(info.RoutingConfig.CurrentDeploymentVersion);
            Assert.Equal(expectedCurrentBuildId, info.RoutingConfig.CurrentDeploymentVersion.BuildId);
            if (expectedRampingBuildId != null)
            {
                Assert.NotNull(info.RoutingConfig.RampingDeploymentVersion);
                Assert.Equal(expectedRampingBuildId, info.RoutingConfig.RampingDeploymentVersion.BuildId);
            }
            Assert.NotEqual(
                Temporalio.Api.Enums.V1.RoutingConfigUpdateState.InProgress,
                info.RoutingConfigUpdateState);
        });
    }

    public static async Task WaitForWorkflowRunningOnVersionAsync(
        ITemporalClient client,
        string workflowId,
        string expectedBuildId)
    {
        await AssertMore.EventuallyAsync(async () =>
        {
            var response = await client.WorkflowService.DescribeWorkflowExecutionAsync(
                new()
                {
                    Namespace = client.Options.Namespace,
                    Execution = new Temporalio.Api.Common.V1.WorkflowExecution
                    {
                        WorkflowId = workflowId,
                    },
                });

            var execInfo = response.WorkflowExecutionInfo;
            Assert.Equal(
                Temporalio.Api.Enums.V1.WorkflowExecutionStatus.Running,
                execInfo.Status);
            Assert.NotNull(execInfo.VersioningInfo);
            Assert.NotNull(execInfo.VersioningInfo.DeploymentVersion);
            Assert.Equal(expectedBuildId, execInfo.VersioningInfo.DeploymentVersion.BuildId);
        });
    }

    /// <summary>
    /// Cancel a workflow with details by completing its first workflow task over raw gRPC, encoding
    /// the details as a worker would. The .NET SDK has no way to cancel with details.
    /// </summary>
    /// <param name="client">Client whose converter encodes the details.</param>
    /// <param name="handle">Workflow to cancel. Nothing else may poll its task queue.</param>
    /// <param name="taskQueue">Task queue the workflow was started on.</param>
    /// <param name="details">Cancellation details.</param>
    /// <returns>Task for completion.</returns>
    public static async Task CancelWithDetailsAsync(
        ITemporalClient client, WorkflowHandle handle, string taskQueue, params object?[] details)
    {
        var ns = client.Options.Namespace;
        var converter = client.Options.DataConverter.WithSerializationContext(
            new ISerializationContext.Workflow(Namespace: ns, WorkflowId: handle.Id));
        var storage = ExternalStorageContext.For(
            converter,
            ns,
            new IStorageDriverTargetInfo.Workflow(
                ns, handle.Id, RunId: handle.ResultRunId, WorkflowType: null));
        var payloads = new Temporalio.Api.Common.V1.Payloads();
        payloads.Payloads_.AddRange(await converter.ToPayloadsAsync(details, storage));

        var task = await client.WorkflowService.PollWorkflowTaskQueueAsync(new()
        {
            Namespace = ns,
            TaskQueue = new() { Name = taskQueue },
            Identity = client.Connection.Options.Identity,
        });
        await client.WorkflowService.RespondWorkflowTaskCompletedAsync(new()
        {
            Namespace = ns,
            TaskToken = task.TaskToken,
            Identity = client.Connection.Options.Identity,
            Commands =
            {
                new Temporalio.Api.Command.V1.Command
                {
                    CommandType = Temporalio.Api.Enums.V1.CommandType.CancelWorkflowExecution,
                    CancelWorkflowExecutionCommandAttributes = new() { Details = payloads },
                },
            },
        });
    }
}
