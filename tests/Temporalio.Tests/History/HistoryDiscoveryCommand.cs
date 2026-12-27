namespace Temporalio.Tests.History;

using System.Collections.Concurrent;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

public static class HistoryDiscoveryCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1)
        {
            throw new ArgumentException("Usage: history-discover OUTPUT.json");
        }
        var options = new DiscoveryOptions();
        options.SetValue("xunit.discovery.PreEnumerateTheories", true);
        using var sink = new DiscoverySink();
        using var framework = new XunitTestFramework(sink);
        using var discoverer = framework.GetDiscoverer(Reflector.Wrap(typeof(Program).Assembly));
        discoverer.Find(false, sink, options);
        await sink.Completion.Task.WaitAsync(TimeSpan.FromMinutes(2));
        var result = new
        {
            source_assembly = HistoryCapture.AssemblyIdentity(typeof(Program).Assembly),
            cases = sink.Cases.OrderBy(test => test.UniqueID, StringComparer.Ordinal).Select(test =>
            {
                var method = test.TestMethod.Method.ToRuntimeMethod();
                return new
                {
                    test_id = test.UniqueID,
                    test_name = test.DisplayName,
                    definition = test.TestMethod.TestClass.Class.Name + "." + test.TestMethod.Method.Name,
                    arguments = test.TestMethodArguments?.Select(value => new
                    {
                        type = value?.GetType().FullName,
                        value = value?.ToString(),
                    }).ToArray(),
                    deferred_theory = test is XunitTheoryTestCase,
                    skip_reason = test.SkipReason,
                    replay_factory = HistoryTestCase.ResolveFactory(method, test.TestMethodArguments),
                };
            }).ToArray(),
            diagnostics = sink.Diagnostics.ToArray(),
        };
        await File.WriteAllTextAsync(args[0], JsonSerializer.Serialize(result, JsonOptions));
        return 0;
    }

    private sealed class DiscoveryOptions : ITestFrameworkDiscoveryOptions
    {
        private readonly Dictionary<string, object?> values = new(StringComparer.Ordinal);

        public TValue GetValue<TValue>(string name) =>
            values.TryGetValue(name, out var value) ? (TValue)value! : default!;

        public void SetValue<TValue>(string name, TValue value) => values[name] = value;
    }

    private sealed class DiscoverySink : Xunit.Sdk.LongLivedMarshalByRefObject, IMessageSink, IDisposable
    {
        public ConcurrentBag<IXunitTestCase> Cases { get; } = new();

        public ConcurrentBag<string> Diagnostics { get; } = new();

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool OnMessage(IMessageSinkMessage message)
        {
            switch (message)
            {
                case ITestCaseDiscoveryMessage discovered:
                    Cases.Add((IXunitTestCase)discovered.TestCase);
                    break;
                case IDiscoveryCompleteMessage:
                    Completion.TrySetResult();
                    break;
                case IDiagnosticMessage diagnostic:
                    Diagnostics.Add(diagnostic.Message);
                    break;
            }
            return true;
        }

        public void Dispose()
        {
        }
    }
}
