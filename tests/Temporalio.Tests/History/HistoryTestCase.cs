namespace Temporalio.Tests.History;

using System.Reflection;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;
using TestCaseFinished = Xunit.Sdk.TestCaseFinished;
using TestCaseStarting = Xunit.Sdk.TestCaseStarting;
using TestFailed = Xunit.Sdk.TestFailed;
using TestFinished = Xunit.Sdk.TestFinished;
using TestMethodDisplay = Xunit.Sdk.TestMethodDisplay;
using TestMethodDisplayOptions = Xunit.Sdk.TestMethodDisplayOptions;
using TestStarting = Xunit.Sdk.TestStarting;

public sealed class HistoryTestCase : XunitTestCase
{
    [Obsolete("Required by xUnit serialization")]
    public HistoryTestCase()
    {
    }

    public HistoryTestCase(
        IMessageSink diagnosticMessageSink,
        TestMethodDisplay defaultMethodDisplay,
        TestMethodDisplayOptions defaultMethodDisplayOptions,
        ITestMethod testMethod,
        object[]? testMethodArguments = null)
        : base(
            diagnosticMessageSink,
            defaultMethodDisplay,
            defaultMethodDisplayOptions,
            testMethod,
            testMethodArguments)
    {
    }

    public override async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink,
        IMessageBus messageBus,
        object[] constructorArguments,
        ExceptionAggregator aggregator,
        CancellationTokenSource cancellationTokenSource)
    {
        var directory = Environment.GetEnvironmentVariable("TEMPORAL_TEST_HISTORY_DIR");
        if (string.IsNullOrEmpty(directory))
        {
            return await base.RunAsync(
                diagnosticMessageSink,
                messageBus,
                constructorArguments,
                aggregator,
                cancellationTokenSource);
        }
        using var buffered = new BufferedResults(messageBus);
        HistoryCapture? capture = null;
        RunSummary summary;
        try
        {
            var method = TestMethod.Method.ToRuntimeMethod();
            var factory = ResolveFactory(method, TestMethodArguments) ??
                throw new InvalidOperationException("History test has no replay factory");
            capture = new HistoryCapture(
                directory, UniqueID, DisplayName, method.DeclaringType!, factory);
            HistoryCapture.Current.Value = capture;
            summary = await base.RunAsync(
                diagnosticMessageSink,
                buffered,
                constructorArguments,
                aggregator,
                cancellationTokenSource);
            if (summary.Failed == 0 && summary.Skipped == 0 && !aggregator.HasExceptions)
            {
                await capture.PublishAsync();
            }
        }
#pragma warning disable CA1031 // Factories and export failures must become per-case xUnit failures.
        catch (Exception error)
#pragma warning restore CA1031
        {
            // xUnit has already disposed the test when publication runs. Replace its pending
            // success rather than reporting an unobserved runner exception after TestFinished.
            buffered.Failure = error;
            summary = new RunSummary { Total = 1, Failed = 1 };
        }
        finally
        {
            HistoryCapture.Current.Value = null;
            capture?.Dispose();
        }
        buffered.Flush(this);
        return summary;
    }

    internal static string? ResolveFactory(MethodInfo method, object[]? arguments)
    {
        var theory = method.GetCustomAttribute<HistoryTheoryAttribute>();
        if (theory?.FactorySelector is { } selector)
        {
            var select = method.DeclaringType!.GetMethod(selector, BindingFlags.Public | BindingFlags.Static) ??
                throw new ArgumentException($"Missing public static history factory selector {selector}");
            return select.Invoke(null, arguments) as string ??
                throw new ArgumentException($"History factory selector {selector} must return a factory name");
        }
        return method.GetCustomAttribute<HistoryFactAttribute>()?.Factory ?? theory?.Factory;
    }

    private sealed class BufferedResults(IMessageBus next) : IMessageBus
    {
        private readonly List<IMessageSinkMessage> results = new();

        public Exception? Failure { get; set; }

        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestResultMessage or ITestFinished or ITestCaseFinished)
            {
                results.Add(message);
                return true;
            }
            return next.QueueMessage(message);
        }

        public void Flush(HistoryTestCase testCase)
        {
            if (results.Count == 0 && Failure != null)
            {
                var test = new XunitTest(testCase, testCase.DisplayName);
                next.QueueMessage(new TestCaseStarting(testCase));
                next.QueueMessage(new TestStarting(test));
                next.QueueMessage(new TestFailed(test, 0, string.Empty, Failure));
                next.QueueMessage(new TestFinished(test, 0, string.Empty));
                next.QueueMessage(new TestCaseFinished(testCase, 0, 1, 1, 0));
                return;
            }
            foreach (var result in results)
            {
                next.QueueMessage(result switch
                {
                    ITestPassed passed when Failure != null =>
                        new TestFailed(passed.Test, passed.ExecutionTime, passed.Output, Failure),
                    ITestCaseFinished finished when Failure != null =>
                        new TestCaseFinished(testCase, finished.ExecutionTime, 1, 1, 0),
                    _ => result,
                });
            }
        }

        public void Dispose()
        {
        }
    }
}
