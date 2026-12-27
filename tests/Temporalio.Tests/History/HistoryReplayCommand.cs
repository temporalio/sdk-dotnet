namespace Temporalio.Tests.History;

using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Temporalio.Common;
using Temporalio.Worker;

public static class HistoryReplayCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is < 2 or > 3)
        {
            throw new ArgumentException("Usage: history-replay CORPUS HISTORICAL_TEST_ASSEMBLY [RECONSTRUCTED_SOURCE_REVISION]");
        }
        var assemblyPath = Path.GetFullPath(args[1]);
        var context = new HistoricalTests(assemblyPath);
        var assembly = context.LoadFromAssemblyPath(assemblyPath);
        var identity = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var assemblyHash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(assemblyPath)));
        var corpus = Path.GetFullPath(args[0]);
        var manifests = Directory.GetFiles(corpus, "manifest.json", SearchOption.AllDirectories).
            Where(path =>
            {
                var parts = Path.GetRelativePath(corpus, path).Split(Path.DirectorySeparatorChar);
                return parts.Length == 4 && !parts.Any(part => part.StartsWith('.'));
            }).ToArray();
        if (manifests.Length == 0)
        {
            throw new InvalidOperationException("No history cases found");
        }
        var failures = 0;
        var attempted = 0;
        var replayers = new Dictionary<string, WorkflowReplayer>(StringComparer.Ordinal);
        foreach (var path in manifests.Order(StringComparer.Ordinal))
        {
            attempted++;
            var phase = "load";
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
                var manifest = document.RootElement;
                if (manifest.GetProperty("schema_version").GetInt32() != 1 ||
                    manifest.GetProperty("history").GetString() != "history.json" ||
                    manifest.GetProperty("workflow_environment").GetString() != "local")
                {
                    throw new InvalidOperationException("Unsupported corpus schema/history/environment");
                }
                var revision = manifest.GetProperty("source_revision").GetString()!;
                if (args.Length == 3 && args[2] != revision)
                {
                    attempted--;
                    continue;
                }
                if (identity == null || !identity.EndsWith(revision, StringComparison.Ordinal) ||
                    assembly.FullName != manifest.GetProperty("test_assembly").GetProperty("full_name").GetString())
                {
                    throw new InvalidOperationException(
                        $"Historical assembly identity mismatch: loaded {assembly.FullName} / {identity}, expected source {revision}");
                }
                if (args.Length == 2 &&
                    assemblyHash != manifest.GetProperty("test_assembly").GetProperty("sha256").GetString())
                {
                    throw new InvalidOperationException(
                        "Historical assembly differs from the producer; reconstruct its committed sources with the launcher");
                }
                var bytes = await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(path)!, "history.json"));
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) !=
                    manifest.GetProperty("history_sha256").GetString())
                {
                    throw new InvalidOperationException("History checksum mismatch");
                }
                var reference = manifest.GetProperty("replay_factory").GetString()!;
                WorkflowReplayer replayer;
                if (manifest.TryGetProperty("in_memory_storage", out var storage) &&
                    storage.ValueKind != JsonValueKind.Null)
                {
                    var restore = assembly.GetType(
                        "Temporalio.Tests.History.HistoryInMemoryStorage", throwOnError: true)!.
                        GetMethod("Reconstruct", BindingFlags.Public | BindingFlags.Static)!;
                    replayer = restore.Invoke(null, new object[]
                    {
                        Path.GetDirectoryName(path)!, storage.GetRawText(), reference,
                    }) as WorkflowReplayer ??
                        throw new InvalidOperationException("Storage reconstruction returned an incompatible replayer");
                }
                else if (!replayers.TryGetValue(reference, out replayer!))
                {
                    var parts = reference.Split(':');
                    var method = assembly.GetType(parts[0], throwOnError: true)!.
                        GetMethod(parts[1], BindingFlags.Public | BindingFlags.Static)!;
                    replayer = method.Invoke(null, null) as WorkflowReplayer ??
                        throw new InvalidOperationException("Replay factory did not return a WorkflowReplayer");
                    replayers.Add(reference, replayer);
                }
                var history = WorkflowHistory.FromJson(
                    manifest.GetProperty("workflow_id").GetString()!,
                    System.Text.Encoding.UTF8.GetString(bytes));
                if (!HistoryCapture.HasReplayableWorkflowTask(history))
                {
                    throw new InvalidOperationException("Corpus case has no completed workflow task");
                }
                phase = "replay";
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await replayer.ReplayWorkflowAsync(history, cancellationToken: timeout.Token);
                Console.WriteLine($"PASS {path}");
            }
#pragma warning disable CA1031 // A failing historical factory must not prevent checking other cases.
            catch (Exception error)
#pragma warning restore CA1031
            {
                var failure = error is TargetInvocationException { InnerException: { } inner } ? inner : error;
                await Console.Error.WriteLineAsync($"FAIL {phase} {path}: {failure.GetType().FullName}: {failure.Message}");
                failures++;
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            cases = attempted,
            failures,
            reconstructed_source_revision = args.Length == 3 ? args[2] : null,
            test_assembly = HistoryCapture.AssemblyIdentity(assembly),
            sdk_assembly = HistoryCapture.AssemblyIdentity(typeof(WorkflowReplayer).Assembly),
            dependency_bindings = context.Bindings.ToArray(),
        }));
        return failures == 0 ? 0 : 1;
    }

    internal static bool CanShareDependency(AssemblyName requested, string producerPath, Assembly candidate) =>
        candidate.FullName == requested.FullName && !candidate.IsDynamic &&
        SHA256.HashData(File.ReadAllBytes(producerPath)).
            AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(candidate.Location)));

    private sealed class HistoricalTests(string assemblyPath) : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver resolver = new(assemblyPath);

        public ConcurrentBag<object> Bindings { get; } = new();

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Binding SDK references to the candidate is intentional; loading a historical SDK
            // transitively would turn a cross-version check into a producing-version replay.
            if (assemblyName.Name!.StartsWith("Temporalio", StringComparison.Ordinal) &&
                assemblyName.Name != "Temporalio.Tests")
            {
                return Default.LoadFromAssemblyName(new AssemblyName(assemblyName.Name));
            }
            var path = resolver.ResolveAssemblyToPath(assemblyName);
            if (path == null)
            {
                return null;
            }
            Assembly? candidate = null;
            try
            {
                candidate = Default.LoadFromAssemblyName(assemblyName);
            }
            catch (FileNotFoundException)
            {
            }
            catch (FileLoadException)
            {
            }
            // Identical interface libraries must have one CLR type identity across the SDK
            // boundary. Different dependency builds remain isolated and can fail explicitly.
            var shared = candidate != null && CanShareDependency(assemblyName, path, candidate);
            Bindings.Add(new
            {
                requested = assemblyName.FullName,
                producer_path = path,
                producer_sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
                binding = shared ? "byte-identical-default" : "historical",
            });
            return shared ? candidate : LoadFromAssemblyPath(path);
        }
    }
}
