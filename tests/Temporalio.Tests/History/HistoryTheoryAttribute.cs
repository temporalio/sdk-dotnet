namespace Temporalio.Tests.History;

using Xunit;
using Xunit.Sdk;

[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Temporalio.Tests.History.HistoryTheoryDiscoverer", "Temporalio.Tests")]
public sealed class HistoryTheoryAttribute(string factory) : TheoryAttribute
{
    public string Factory { get; } = factory;

    public string? FactorySelector { get; set; }
}
