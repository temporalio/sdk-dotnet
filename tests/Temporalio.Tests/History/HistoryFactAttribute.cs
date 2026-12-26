namespace Temporalio.Tests.History;

using Xunit;
using Xunit.Sdk;

[AttributeUsage(AttributeTargets.Method)]
[XunitTestCaseDiscoverer("Temporalio.Tests.History.HistoryFactDiscoverer", "Temporalio.Tests")]
public sealed class HistoryFactAttribute(string factory) : FactAttribute
{
    public string Factory { get; } = factory;
}
