namespace Temporalio.Tests.History;

using Xunit.Abstractions;
using Xunit.Sdk;

public sealed class HistoryTheoryDiscoverer(IMessageSink diagnosticMessageSink)
    : TheoryDiscoverer(diagnosticMessageSink)
{
    protected override IEnumerable<IXunitTestCase> CreateTestCasesForDataRow(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo theoryAttribute,
        object[] dataRow) =>
        new[]
        {
            new HistoryTestCase(
                DiagnosticMessageSink,
                discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(),
                testMethod,
                dataRow),
        };

    protected override IEnumerable<IXunitTestCase> CreateTestCasesForTheory(
        ITestFrameworkDiscoveryOptions discoveryOptions,
        ITestMethod testMethod,
        IAttributeInfo theoryAttribute) =>
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEMPORAL_TEST_HISTORY_DIR")) ?
            base.CreateTestCasesForTheory(discoveryOptions, testMethod, theoryAttribute) :
            new[]
            {
                new ExecutionErrorTestCase(
                    DiagnosticMessageSink,
                    discoveryOptions.MethodDisplayOrDefault(),
                    discoveryOptions.MethodDisplayOptionsOrDefault(),
                    testMethod,
                    "History capture requires serializable, pre-enumerated theory rows"),
            };
}
