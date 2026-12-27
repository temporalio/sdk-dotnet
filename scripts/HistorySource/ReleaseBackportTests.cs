namespace Temporalio.HistorySource;

using System.Text.Json;
using Xunit;

public class ReleaseBackportTests
{
    [Fact]
    public void Backport_PreservesReleaseBodiesAndTheoryRows()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var release = Path.Combine(root, "release");
            var tooling = Path.Combine(root, "tooling");
            Directory.CreateDirectory(release);
            Directory.CreateDirectory(tooling);
            const string original = """
                namespace Tests;
                using Xunit;
                public class Cases
                {
                    [Theory]
                    [InlineData(false)]
                    [InlineData(true)]
                    public async Task Test(bool row) { await OriginalWorkflow(row); }
                    public async Task Workflow() { await OriginalHelper(); }
                }
                """;
            const string current = """
                namespace Tests;
                using Xunit;
                public class Cases
                {
                    public static WorkflowReplayer CreateHistoryReplayer() => new();
                    [History.HistoryTheory(nameof(CreateHistoryReplayer))]
                    [InlineData(123)]
                    public async Task Test(bool row) { await DifferentWorkflow(row); }
                    public async Task Workflow() { await DifferentHelper(); }
                }
                """;
            File.WriteAllText(Path.Combine(release, "Cases.cs"), original);
            File.WriteAllText(Path.Combine(tooling, "Cases.cs"), current);
            var report = Path.Combine(root, "report.json");
            ReleaseBackport.Run(release, tooling, report);
            var actual = File.ReadAllText(Path.Combine(release, "Cases.cs"));
            Assert.Contains("await OriginalWorkflow(row);", actual, StringComparison.Ordinal);
            Assert.Contains("await OriginalHelper();", actual, StringComparison.Ordinal);
            Assert.Contains("[InlineData(false)]", actual, StringComparison.Ordinal);
            Assert.Contains("[InlineData(true)]", actual, StringComparison.Ordinal);
            Assert.DoesNotContain("Different", actual, StringComparison.Ordinal);
            Assert.DoesNotContain("InlineData(123)", actual, StringComparison.Ordinal);
            using var audit = JsonDocument.Parse(File.ReadAllText(report));
            Assert.False(audit.RootElement[0].GetProperty("current_body_matches_release").GetBoolean());
            Assert.True(audit.RootElement[0].GetProperty("release_body_preserved").GetBoolean());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
