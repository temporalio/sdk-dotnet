namespace Temporalio.Tests.History;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Interceptors;
using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Worker;

public sealed class HistoryCapture : IDisposable
{
    public static readonly AsyncLocal<HistoryCapture?> Current = new();

    private static readonly Lazy<string> CommittedSource = new(ValidateSource);
    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { WriteIndented = true };
    private static readonly ConcurrentDictionary<string, byte> LocalTargets = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<Execution, ITemporalClient> executions = new();
    private readonly Dictionary<Execution, WorkflowHistory> histories = new();
    private readonly HashSet<Execution> frozen = new();
    private readonly SemaphoreSlim captureLock = new(1);
    private readonly string directory;
    private readonly string testId;
    private readonly string displayName;
    private readonly string sourceRevision;
    private readonly MethodInfo factory;

    public HistoryInMemoryStorage Storage { get; } = new();

    public HistoryCapture(
        string directory, string testId, string displayName, Type testClass, string factory)
    {
        this.directory = Path.GetFullPath(directory);
        this.testId = testId;
        this.displayName = displayName;
        var parts = factory.Split(':');
        var factoryClass = parts.Length == 2 ? testClass.Assembly.GetType(parts[0], throwOnError: true)! : testClass;
        var methodName = parts.Length == 2 ? parts[1] : factory;
        this.factory = factoryClass.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static) ??
            throw new ArgumentException($"Missing public static replay factory {testClass.FullName}.{factory}");
        if (this.factory.GetParameters().Length != 0 ||
            this.factory.ReturnType != typeof(WorkflowReplayer))
        {
            throw new ArgumentException("History factories must return WorkflowReplayer and take no arguments");
        }
        sourceRevision = CommittedSource.Value;
        var version = testClass.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (version == null || !version.EndsWith(sourceRevision, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Test assembly source identity {version} does not match committed source {sourceRevision}; rebuild tests");
        }
    }

    public static ITemporalClient Attach(Temporalio.Testing.WorkflowEnvironment environment)
    {
        var client = environment.Client;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEMPORAL_TEST_HISTORY_DIR")))
        {
            return client;
        }
        var connection = client.Connection.Options;
        if (environment.SupportsTimeSkipping ||
            !Uri.TryCreate($"http://{connection.TargetHost}", UriKind.Absolute, out var target) ||
            !target.IsLoopback || connection.Tls != null || connection.ApiKey != null)
        {
            throw new InvalidOperationException("History capture requires a real local server without time skipping or credentials");
        }
        LocalTargets.TryAdd(connection.TargetHost!, 0);
        return Attach(client);
    }

    public static ITemporalClient Attach(ITemporalClient client)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEMPORAL_TEST_HISTORY_DIR")))
        {
            return client;
        }
        if (!LocalTargets.ContainsKey(client.Connection.Options.TargetHost!))
        {
            throw new InvalidOperationException("Register the real local workflow environment before attaching its clients");
        }
        var options = (TemporalClientOptions)client.Options.Clone();
        options.Interceptors = (options.Interceptors ?? Array.Empty<IClientInterceptor>()).
            Append(new CaptureInterceptor(client)).ToArray();
        return new TemporalClient(client.Connection, options);
    }

    public void Dispose() => captureLock.Dispose();

    public void Record(ITemporalClient client, string workflowId, string runId)
    {
        if (!LocalTargets.ContainsKey(client.Connection.Options.TargetHost!))
        {
            throw new InvalidOperationException("Cannot capture a run from an unregistered local environment");
        }
        if (string.IsNullOrEmpty(runId))
        {
            throw new InvalidOperationException($"History capture needs a concrete run ID for {workflowId}");
        }
        executions.TryAdd(new(client.Options.Namespace, workflowId, runId), client);
    }

    public static bool HasReplayableWorkflowTask(WorkflowHistory history) =>
        history.Events.Any(evt => evt.EventType == EventType.WorkflowTaskCompleted);

    public async Task CaptureAsync(bool freeze = false)
    {
        await captureLock.WaitAsync();
        try
        {
            var visited = new HashSet<Execution>();
            while (executions.Keys.FirstOrDefault(execution => !visited.Contains(execution)) is { } execution)
            {
                visited.Add(execution);
                if (frozen.Contains(execution))
                {
                    continue;
                }
                var client = executions[execution];
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var history = await client.GetWorkflowHandle(execution.WorkflowId, execution.RunId).
                    FetchHistoryAsync(new() { Rpc = new() { CancellationToken = timeout.Token } });
                histories[execution] = history;
                foreach (var evt in history.Events)
                {
                    if (evt.ChildWorkflowExecutionStartedEventAttributes is { } child)
                    {
                        var childClient = client;
                        if (!string.IsNullOrEmpty(child.Namespace) && child.Namespace != execution.Namespace)
                        {
                            var options = (TemporalClientOptions)client.Options.Clone();
                            options.Namespace = child.Namespace;
                            childClient = new TemporalClient(client.Connection, options);
                        }
                        Record(childClient, child.WorkflowExecution.WorkflowId, child.WorkflowExecution.RunId);
                    }
                    var successor = evt.WorkflowExecutionContinuedAsNewEventAttributes?.NewExecutionRunId ??
                        evt.WorkflowExecutionCompletedEventAttributes?.NewExecutionRunId ??
                        evt.WorkflowExecutionFailedEventAttributes?.NewExecutionRunId ??
                        evt.WorkflowExecutionTimedOutEventAttributes?.NewExecutionRunId;
                    if (!string.IsNullOrEmpty(successor))
                    {
                        Record(client, execution.WorkflowId, successor);
                    }
                }
            }
            if (freeze)
            {
                frozen.UnionWith(histories.Keys);
            }
        }
        finally
        {
            captureLock.Release();
        }
    }

    public Task FreezeAsync() => CaptureAsync(freeze: true);

    public async Task PublishAsync()
    {
        await CaptureAsync();
        var sdk = typeof(TemporalClient).Assembly;
        var sdkVersion = sdk.GetName().Version!.ToString();
        var expectedVersion = Environment.GetEnvironmentVariable("TEMPORAL_HISTORY_EXPECT_SDK_VERSION");
        if (expectedVersion != null && sdk.GetName().Version!.ToString(3) != expectedVersion)
        {
            throw new InvalidOperationException($"Producing SDK {sdkVersion} != expected {expectedVersion}");
        }
        var candidates = 0;
        var retained = 0;
        var omitted = 0;
        var storage = Storage.Snapshot();
        foreach (var (execution, history) in histories)
        {
            candidates++;
            if (!HasReplayableWorkflowTask(history))
            {
                omitted++;
                continue;
            }
            var bytes = Encoding.UTF8.GetBytes(history.ToJson());
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var recipe = new
            {
                sdk_version = sdkVersion,
                source_revision = sourceRevision,
                test_id = testId,
                test_name = displayName,
                replay_factory = $"{factory.DeclaringType!.FullName}:{factory.Name}",
                workflow_environment = "local",
            };
            var recipeHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(recipe)));
            var destination = Path.Combine(directory, sdkVersion, recipeHash, hash);
            var manifest = new
            {
                schema_version = 1,
                recipe.sdk_version,
                recipe.source_revision,
                recipe.test_id,
                recipe.test_name,
                recipe.replay_factory,
                recipe.workflow_environment,
                history = "history.json",
                history_sha256 = hash,
                workflow_id = execution.WorkflowId,
                run_id = execution.RunId,
                @namespace = execution.Namespace,
                workflow_type = history.Events.First().WorkflowExecutionStartedEventAttributes.WorkflowType.Name,
                closed = history.Events.Last().EventType is
                    EventType.WorkflowExecutionCompleted or EventType.WorkflowExecutionFailed or
                    EventType.WorkflowExecutionTimedOut or EventType.WorkflowExecutionCanceled or
                    EventType.WorkflowExecutionTerminated or EventType.WorkflowExecutionContinuedAsNew,
                test_assembly = AssemblyIdentity(factory.DeclaringType.Assembly),
                sdk_assembly = AssemblyIdentity(sdk),
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                equivalence = new
                {
                    policy_version = 1,
                    status = "unresolved",
                    reason = "Managed workflow/configuration dependency closure not established; retained without structural deduplication",
                },
                in_memory_storage = storage?.Descriptor,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var staging = Path.Combine(Path.GetDirectoryName(destination)!, $".staging-{Guid.NewGuid()}");
            Directory.CreateDirectory(staging);
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(staging, "history.json"), bytes);
                if (storage != null)
                {
                    foreach (var file in storage.Files)
                    {
                        var target = Path.Combine(staging, file.Key);
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        await File.WriteAllBytesAsync(target, file.Value);
                    }
                }
                await File.WriteAllBytesAsync(
                    Path.Combine(staging, "manifest.json"),
                    JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJsonOptions));
                if (!Directory.Exists(destination))
                {
                    try
                    {
                        Directory.Move(staging, destination);
                        retained++;
                    }
                    catch (IOException) when (Directory.Exists(destination))
                    {
                        // Another test process can publish the same immutable case concurrently.
                    }
                }
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
        }
        var reports = Path.Combine(directory, "reports");
        Directory.CreateDirectory(reports);
        await File.WriteAllTextAsync(
            Path.Combine(reports, $"{testId}-{Guid.NewGuid()}.json"),
            JsonSerializer.Serialize(new
            {
                test_id = testId,
                test_name = displayName,
                source_revision = sourceRevision,
                sdk_version = sdkVersion,
                candidates,
                retained,
                exact_duplicates = candidates - omitted - retained,
                no_completed_workflow_task = omitted,
                unresolved = candidates - omitted,
                executions = histories.Select(pair => new
                {
                    @namespace = pair.Key.Namespace,
                    workflow_id = pair.Key.WorkflowId,
                    run_id = pair.Key.RunId,
                    replayable = HasReplayableWorkflowTask(pair.Value),
                    exclusion = HasReplayableWorkflowTask(pair.Value) ? null : "no-completed-workflow-task",
                }).ToArray(),
            }));
    }

    public static object AssemblyIdentity(Assembly assembly) => new
    {
        full_name = assembly.FullName,
        informational_version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        mvid = assembly.ManifestModule.ModuleVersionId,
        sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location))),
    };

    private static string FindRepository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null &&
            !(File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")) &&
              Directory.Exists(Path.Combine(directory.FullName, "tests", "Temporalio.Tests"))))
        {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("Cannot locate SDK repository");
    }

    private static string ValidateSource()
    {
        var source = FindRepository();
        var repository = Environment.GetEnvironmentVariable("TEMPORAL_HISTORY_REPOSITORY") ?? source;
        var requested = Environment.GetEnvironmentVariable("TEMPORAL_HISTORY_SOURCE_REVISION") ?? "HEAD";
        var revision = Git(repository, "rev-parse", "--verify", $"{requested}^{{commit}}");
        if (requested != "HEAD" && requested != revision)
        {
            throw new InvalidOperationException("Historical source revision must be a full SDK commit ID");
        }
        var paths = new[]
        {
            "tests", "scripts", "Directory.Build.props", "Directory.Packages.props", ".editorconfig", "global.json",
        };
        if (requested == "HEAD")
        {
            var changes = Git(
                repository, new[] { "status", "--porcelain", "--untracked-files=all", "--" }.Concat(paths).ToArray());
            if (changes.Length != 0)
            {
                throw new InvalidOperationException($"Commit test sources/configuration before capture:\n{changes}");
            }
        }
        // Archives lack Git metadata. Verify every committed test/build input against the SDK
        // object store instead of accidentally attributing the enclosing checkout's HEAD.
        var tree = Git(repository, new[] { "ls-tree", "-r", revision, "--" }.Concat(paths).ToArray());
        foreach (var entry in tree.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = entry.Split('\t');
            var metadata = fields[0].Split(' ');
            var file = Path.Combine(source, fields[1]);
            if (metadata[0] != "100644" && metadata[0] != "100755")
            {
                throw new InvalidOperationException($"Unsupported source entry: {fields[1]}");
            }
            if (!File.Exists(file) || Git(repository, "hash-object", "--", file) != metadata[2])
            {
                throw new InvalidOperationException($"Source differs from {revision}: {fields[1]}");
            }
        }
        return revision;
    }

    private static string Git(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = root, RedirectStandardOutput = true };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Git failed: {string.Join(" ", args)}");
        }
        return result.Trim();
    }

    private sealed record Execution(string Namespace, string WorkflowId, string RunId);

    private sealed class CaptureInterceptor(ITemporalClient client) : IClientInterceptor
    {
        public ClientOutboundInterceptor InterceptClient(ClientOutboundInterceptor nextInterceptor) =>
            new Outbound(nextInterceptor, client);
    }

    private sealed class Outbound(ClientOutboundInterceptor next, ITemporalClient client)
        : ClientOutboundInterceptor(next)
    {
        public override async Task<WorkflowHandle<TWorkflow, TResult>> StartWorkflowAsync<TWorkflow, TResult>(
            StartWorkflowInput input)
        {
            var handle = await base.StartWorkflowAsync<TWorkflow, TResult>(input);
            Current.Value?.Record(client, handle.Id, handle.ResultRunId!);
            return handle;
        }

        public override async Task<WorkflowUpdateHandle<TUpdateResult>> StartUpdateWithStartWorkflowAsync<TUpdateResult>(
            StartUpdateWithStartWorkflowInput input)
        {
            var handle = await base.StartUpdateWithStartWorkflowAsync<TUpdateResult>(input);
            Current.Value?.Record(client, handle.WorkflowId, handle.WorkflowRunId!);
            return handle;
        }

        public override async Task<ScheduleDescription> DescribeScheduleAsync(DescribeScheduleInput input)
        {
            var description = await base.DescribeScheduleAsync(input);
            if (Current.Value is { } capture)
            {
                foreach (var action in description.Info.RecentActions)
                {
                    if (action.Action is ScheduleActionExecutionStartWorkflow execution)
                    {
                        capture.Record(client, execution.WorkflowId, execution.FirstExecutionRunId);
                    }
                }
            }
            return description;
        }
    }
}
