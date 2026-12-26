namespace Temporalio.HistorySource;

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

public class SourceProjectTests
{
    private static readonly string[] PlatformPaths =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).
            Distinct(StringComparer.Ordinal).ToArray();

    [Fact]
    public void EquivalentApplicationAcrossSdkVersions_HasEqualKeys()
    {
        var first = Project("1.17.0.0", "original", "helper", "config");
        var second = Project("1.21.1.0", "changed SDK implementation", "helper", "config");
        Assert.Equal(
            first.Analyze("Tests:Create", "Example").Implementation,
            second.Analyze("Tests:Create", "Example").Implementation);
        Assert.Equal(
            first.Analyze("Tests:Create", "Example").Configuration,
            second.Analyze("Tests:Create", "Example").Configuration);
    }

    [Fact]
    public void ReachableApplicationHelperChange_ChangesImplementationKey()
    {
        var first = Project("1.0.0.0", "sdk", "helper-one", "config");
        var second = Project("1.0.0.0", "sdk", "helper-two", "config");
        Assert.NotEqual(
            first.Analyze("Tests:Create", "Example").Implementation,
            second.Analyze("Tests:Create", "Example").Implementation);
    }

    [Fact]
    public void RelevantFactoryConfigurationChange_ChangesConfigurationKey()
    {
        var first = Project("1.0.0.0", "sdk", "helper", "config-one");
        var second = Project("1.0.0.0", "sdk", "helper", "config-two");
        Assert.NotEqual(
            first.Analyze("Tests:Create", "Example").Configuration,
            second.Analyze("Tests:Create", "Example").Configuration);
        Assert.Equal(
            first.Analyze("Tests:Create", "Example").Implementation,
            second.Analyze("Tests:Create", "Example").Implementation);
    }

    [Fact]
    public void UnrelatedTestMethodChange_DoesNotChangeKeys()
    {
        var first = Project("1.0.0.0", "sdk", "helper", "config", "unrelated-one");
        var second = Project("1.0.0.0", "sdk", "helper", "config", "unrelated-two");
        Assert.Equal(
            first.Analyze("Tests:Create", "Example").Implementation,
            second.Analyze("Tests:Create", "Example").Implementation);
        Assert.Equal(
            first.Analyze("Tests:Create", "Example").Configuration,
            second.Analyze("Tests:Create", "Example").Configuration);
    }

    [Fact]
    public void AmbientState_IsUnresolved()
    {
        var project = Project("1.0.0.0", "sdk", "helper", "config", expression: "System.Environment.MachineName");
        Assert.Contains(
            "Ambient",
            Assert.Throws<UnresolvedException>(() =>
            project.Analyze("Tests:Create", "Example")).Message);
    }

    [Theory]
    [InlineData("((dynamic)new object()).Unknown()", "Dynamic")]
    [InlineData("typeof(Example).Assembly.FullName", "reflection")]
    public void UnsupportedReachability_IsRetainedAsUnresolved(string expression, string reason)
    {
        var project = Project("1.17.0.0", "sdk", "helper", "config", expression: expression);
        Assert.Contains(
            reason,
            Assert.Throws<UnresolvedException>(() =>
                project.Analyze("Tests:Create", "Example")).Message);
    }

    [Fact]
    public void RelevantNonSdkDependencyChange_ChangesImplementationKey()
    {
        var first = Project("1.17.0.0", "sdk", "helper", "config", dependencyBody: "first");
        var second = Project("1.21.1.0", "sdk changed", "helper", "config", dependencyBody: "second");
        Assert.NotEqual(
            first.Analyze("Tests:Create", "Example").Implementation,
            second.Analyze("Tests:Create", "Example").Implementation);
    }

    [Fact]
    public void Nameof_IsResolvedAsCompilerIntrinsic()
    {
        var project = Project("1.17.0.0", "sdk", "helper", "config", expression: "nameof(Example.Run)");
        Assert.NotEmpty(project.Analyze("Tests:Create", "Example").Implementation);
    }

    [Theory]
    [InlineData("static Tests() { }", "static initialization")]
    [InlineData("[System.Runtime.CompilerServices.ModuleInitializer] public static void Initialize() { }", "module initialization")]
    public void HiddenInitialization_IsUnresolved(string initializer, string reason)
    {
        var project = Project("1.17.0.0", "sdk", "helper", "config", initializer: initializer);
        Assert.Contains(
            reason,
            Assert.Throws<UnresolvedException>(() =>
                project.Analyze("Tests:Create", "Example")).Message);
    }

    [Theory]
    [InlineData("Direct", "StartWorkflowAsync")]
    [InlineData("Indirect", "StartWorkflowAsync")]
    [InlineData("Scheduled", "CreateScheduleAsync")]
    public void Inventory_ResolvesNestedDefinitionsAndIndirectStarts(string method, string api)
    {
        var project = Project("1.0.0.0", "sdk", "helper", "config", additionalApplication: """
            public class NestedContainer
            {
                public class NestedTests
                {
                    public void Direct() => new Temporalio.Client.TestClient().StartWorkflowAsync();
                    public void Indirect() => ThroughHelper();
                    private void ThroughHelper() => new Temporalio.Client.TestClient().StartWorkflowAsync();
                    public void Scheduled() => new Temporalio.Client.TestClient().CreateScheduleAsync();
                }
            }
            """);
        var discovery = JsonSerializer.SerializeToElement(new
        {
            cases = new[] { new { definition = "NestedContainer+NestedTests." + method } },
        });
        var result = JsonSerializer.SerializeToElement(new SourceInventory(project).Analyze(discovery));
        var test = result.GetProperty("cases")[0];
        Assert.Equal("history-generating-or-attempting", test.GetProperty("classification").GetString());
        Assert.Contains(api, test.GetProperty("start_sites").GetRawText());
        if (method == "Indirect")
        {
            Assert.Contains("ThroughHelper", test.GetProperty("start_sites").GetRawText());
        }
    }

    private static SourceProject Project(
        string sdkVersion,
        string sdkBody,
        string helper,
        string configuration,
        string unrelated = "unrelated",
        string expression = "Helper.Value()",
        string? dependencyBody = null,
        string initializer = "",
        string additionalApplication = "")
    {
        var platform = PlatformPaths.Select(path => MetadataReference.CreateFromFile(path)).ToArray();
        var sdk = CSharpCompilation.Create(
            "Temporalio",
            new[]
            {
                CSharpSyntaxTree.ParseText($$"""
                [assembly: System.Reflection.AssemblyVersion("{{sdkVersion}}")]
                namespace Temporalio.Workflows
                {
                    public sealed class WorkflowAttribute : System.Attribute { }
                    public static class Workflow { public static string Value() => "{{sdkBody}}"; }
                }
                namespace Temporalio.Worker
                {
                    public class WorkflowReplayerOptions
                    {
                        public string Setting { get; set; } = "";
                        public WorkflowReplayerOptions AddWorkflow<T>() => this;
                    }
                    public class WorkflowReplayer { public WorkflowReplayer(WorkflowReplayerOptions options) { } }
                }
                namespace Temporalio.Client
                {
                    public class TestClient
                    {
                        public void StartWorkflowAsync() { }
                        public void CreateScheduleAsync() { }
                    }
                }
                """),
            },
            platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = sdk.Emit(image);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var application = $$"""
            using Temporalio.Worker;
            using Temporalio.Workflows;
            public class WorkflowEnvironmentTestBase { }
            public class Tests : WorkflowEnvironmentTestBase
            {
                {{initializer}}
                public static WorkflowReplayer Create() =>
                    new(new WorkflowReplayerOptions { Setting = "{{configuration}}" }.AddWorkflow<Example>());
                public static string Unrelated() => "{{unrelated}}";
            }
            public static class Helper { public static string Value() => "{{helper}}"; }
            [Workflow] public class Example
            {
                public string Run() => {{expression}} + Workflow.Value();
            }
            {{additionalApplication}}
            """;
        var compiled = CSharpCompilation.Create(
            "Temporalio.Tests",
            new[] { CSharpSyntaxTree.ParseText(application) },
            platform.Append(MetadataReference.CreateFromImage(image.ToArray())),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var hashes = PlatformPaths.ToDictionary(
            path => path,
            path => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
            StringComparer.Ordinal);
        if (dependencyBody != null)
        {
            var dependency = CSharpCompilation.Create(
                "ApplicationDependency",
                new[]
                {
                    CSharpSyntaxTree.ParseText(
                        "public static class External { public static string Value() => \"" + dependencyBody + "\"; }"),
                },
                platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var dependencyImage = new MemoryStream();
            Assert.True(dependency.Emit(dependencyImage).Success);
            var bytes = dependencyImage.ToArray();
            compiled = compiled.RemoveAllSyntaxTrees().AddSyntaxTrees(
                CSharpSyntaxTree.ParseText(application.Replace(
                    "Helper.Value() + Workflow.Value()", "External.Value() + Workflow.Value()", StringComparison.Ordinal))).
                AddReferences(MetadataReference.CreateFromImage(bytes, filePath: "application-dependency.dll"));
            hashes["application-dependency.dll"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
        return new(compiled, hashes, "matching compiler options");
    }
}
