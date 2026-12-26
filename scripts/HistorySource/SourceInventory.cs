namespace Temporalio.HistorySource;

using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed class SourceInventory(SourceProject project)
{
    private readonly Dictionary<IMethodSymbol, SyntaxNode> declarations = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, MethodFacts> facts = new(SymbolEqualityComparer.Default);

    internal object Analyze(JsonElement discovered)
    {
        foreach (var tree in project.Compilation.SyntaxTrees)
        {
            var model = project.Compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes())
            {
                var symbol = node switch
                {
                    BaseMethodDeclarationSyntax method => model.GetDeclaredSymbol(method) as IMethodSymbol,
                    LocalFunctionStatementSyntax local => model.GetDeclaredSymbol(local),
                    AccessorDeclarationSyntax accessor => model.GetDeclaredSymbol(accessor) as IMethodSymbol,
                    _ => null,
                };
                if (symbol is IMethodSymbol declared)
                {
                    declarations[declared.OriginalDefinition] = node;
                }
                if (node is PropertyDeclarationSyntax property &&
                    model.GetDeclaredSymbol(property) is IPropertySymbol propertySymbol &&
                    property.ExpressionBody != null && propertySymbol.GetMethod is { } getter)
                {
                    declarations[getter.OriginalDefinition] = property.ExpressionBody;
                }
            }
        }
        var results = new List<object>();
        foreach (var test in discovered.GetProperty("cases").EnumerateArray())
        {
            var definition = test.GetProperty("definition").GetString()!.Replace('+', '.');
            var root = declarations.Keys.FirstOrDefault(method =>
                method.ContainingType.ToDisplayString() + "." + method.Name == definition);
            if (root == null)
            {
                results.Add(new { test, classification = "unresolved-definition", reason = "Discovery definition has no resolved source declaration" });
                continue;
            }
            var reachable = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            var pending = new Queue<(IMethodSymbol Method, string[] Path)>();
            pending.Enqueue((root, new[] { root.ToDisplayString() }));
            var context = new List<IMethodSymbol>();
            for (var type = root.ContainingType; type != null; type = type.BaseType)
            {
                foreach (var method in type.GetMembers().OfType<IMethodSymbol>().Where(method =>
                    method.MethodKind == MethodKind.Constructor ||
                    method.Name is "InitializeAsync" or "DisposeAsync" or "Dispose"))
                {
                    if (declarations.ContainsKey(method.OriginalDefinition))
                    {
                        context.Add(method);
                    }
                }
            }
            foreach (var method in context)
            {
                pending.Enqueue((method, new[] { "test lifecycle", method.ToDisplayString() }));
                foreach (var parameter in method.Parameters)
                {
                    if (parameter.Type is INamedTypeSymbol fixture &&
                        fixture.Locations.Any(location => location.IsInSource))
                    {
                        foreach (var initialize in fixture.GetMembers("InitializeAsync").OfType<IMethodSymbol>())
                        {
                            pending.Enqueue((initialize, new[] { "fixture initialization", initialize.ToDisplayString() }));
                        }
                    }
                }
            }
            var starts = new List<object>();
            var servers = new List<object>();
            var workers = new List<object>();
            var unresolved = new List<object>();
            var variants = new List<object>();
            var registered = new Dictionary<string, object>(StringComparer.Ordinal);
            while (pending.TryDequeue(out var next))
            {
                var method = next.Method.OriginalDefinition;
                if (!reachable.Add(method) || !declarations.TryGetValue(method, out var syntax))
                {
                    continue;
                }
                if (syntax.SyntaxTree.FilePath.Replace('\\', '/').Contains("/History/", StringComparison.Ordinal))
                {
                    continue;
                }
                var data = Facts(method, syntax);
                starts.AddRange(data.Starts.Select(site => new { site, via = next.Path }));
                servers.AddRange(data.Servers.Select(site => new { site, via = next.Path }));
                workers.AddRange(data.Workers.Select(site => new { site, via = next.Path }));
                unresolved.AddRange(data.Unresolved.Select(site => new { site, via = next.Path }));
                variants.AddRange(data.Variants.Select(site => new { site, via = next.Path }));
                foreach (var pair in data.Workflows)
                {
                    registered[pair.Key] = pair.Value;
                }
                foreach (var called in data.Calls)
                {
                    pending.Enqueue((called, next.Path.Append(called.ToDisplayString()).ToArray()));
                }
            }
            results.Add(new
            {
                test,
                classification = starts.Count != 0 ? "history-generating-or-attempting" :
                    unresolved.Count != 0 ? "review-unresolved-call-sites" : "no-reachable-start",
                definition_location = Location(declarations[root.OriginalDefinition]),
                start_sites = starts,
                environment_sites = servers,
                worker_sites = workers,
                unresolved_sites = unresolved,
                runtime_variants = variants,
                workflow_registrations = registered.Values.ToArray(),
                source = declarations[root.OriginalDefinition].ToString(),
                reachable_application_members = reachable.Select(method => method.ToDisplayString()).
                    Order(StringComparer.Ordinal).ToArray(),
            });
        }
        var allStarts = declarations.SelectMany(pair => Facts(pair.Key, pair.Value).Starts).ToArray();
        return new { policy = "repo-wide-source-start-inventory-v1", cases = results, all_application_start_sites = allStarts };
    }

    private static object Location(SyntaxNode node) => new
    {
        file = node.SyntaxTree.FilePath,
        line = node.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
    };

    private static string MetadataName(INamedTypeSymbol type) =>
        type.ContainingType != null ? MetadataName(type.ContainingType) + "+" + type.MetadataName :
        type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;

    private MethodFacts Facts(IMethodSymbol method, SyntaxNode syntax)
    {
        if (facts.TryGetValue(method, out var result))
        {
            return result;
        }
        result = new();
        facts[method] = result;
        var model = project.Compilation.GetSemanticModel(syntax.SyntaxTree);
        foreach (var node in syntax.DescendantNodes())
        {
            if (node is IdentifierNameSyntax or MemberAccessExpressionSyntax &&
                model.GetSymbolInfo(node).Symbol is IPropertySymbol property)
            {
                if (property.GetMethod is { } getter && declarations.ContainsKey(getter.OriginalDefinition))
                {
                    result.Calls.Add(getter.OriginalDefinition);
                }
                if (property.SetMethod is { } setter && declarations.ContainsKey(setter.OriginalDefinition))
                {
                    result.Calls.Add(setter.OriginalDefinition);
                }
            }
            if (node is ForEachStatementSyntax loop)
            {
                result.Variants.Add(new { location = Location(loop), expression = loop.Expression.ToString() });
            }
            if (node is not (InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax))
            {
                continue;
            }
            if (model.GetSymbolInfo(node).Symbol is not IMethodSymbol called)
            {
                if (node is InvocationExpressionSyntax invocation &&
                    invocation.Expression.ToString() != "nameof")
                {
                    result.Unresolved.Add(new { location = Location(node), expression = node.ToString() });
                }
                continue;
            }
            var target = (called.ReducedFrom ?? called).OriginalDefinition;
            if (declarations.ContainsKey(target))
            {
                result.Calls.Add(target);
            }
            if (called.Name is "AddWorkflow" or "ExecuteWorkerAsync" ||
                (called.Name == "ExecuteAsync" && called.ContainingType.Name == "WorkflowEventGroupsTests"))
            {
                foreach (var workflow in called.TypeArguments.OfType<INamedTypeSymbol>())
                {
                    var attribute = workflow.GetAttributes().FirstOrDefault(attribute =>
                        attribute.AttributeClass?.ToDisplayString() == "Temporalio.Workflows.WorkflowAttribute");
                    if (attribute != null)
                    {
                        var name = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? workflow.Name;
                        var source = string.Join("\n", workflow.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax().ToString()));
                        result.Workflows[workflow.ToDisplayString()] = new
                        {
                            type = workflow.ToDisplayString(),
                            metadata_name = MetadataName(workflow),
                            logical_name = name,
                            source,
                            location = workflow.DeclaringSyntaxReferences.Select(reference => Location(reference.GetSyntax())).ToArray(),
                            helper_default_interceptor =
                                (called.Name == "ExecuteWorkerAsync" && called.ContainingType.Name == "WorkflowWorkerTests") ||
                                (called.Name == "ExecuteAsync" && called.ContainingType.Name == "WorkflowEventGroupsTests"),
                        };
                    }
                }
            }
            var site = new
            {
                location = Location(node),
                api = called.ToDisplayString(),
                expression = node.ToString(),
                conditions = node.Ancestors().OfType<IfStatementSyntax>().
                    Select(condition => condition.Condition.ToString()).ToArray(),
            };
            if (SourceProject.IsSdk(called.ContainingAssembly))
            {
                if (called.Name is "StartWorkflowAsync" or "ExecuteWorkflowAsync" or
                    "StartUpdateWithStartWorkflowAsync" or "ExecuteUpdateWithStartWorkflowAsync" or
                    "StartWorkflowExecutionAsync" or "SignalWithStartWorkflowExecutionAsync" or
                    "ResetWorkflowExecutionAsync" or "ExecuteMultiOperationAsync" or "CreateScheduleAsync" or
                    "StartNexusOperationAsync" or "ExecuteNexusOperationAsync" ||
                    (called.ContainingType.Name == "ScheduleHandle" && called.Name is "TriggerAsync" or "BackfillAsync"))
                {
                    result.Starts.Add(site);
                }
                if (called.ContainingNamespace.ToDisplayString().StartsWith("Temporalio.Testing", StringComparison.Ordinal) &&
                    called.Name is "StartLocalAsync" or "StartTimeSkippingAsync" or "CreateFromEnvConfigAsync")
                {
                    result.Servers.Add(site);
                }
                if (called.Name is "AddWorkflow" or "AddWorkflowInstance" or "AddAllWorkflows" ||
                    (called.MethodKind == MethodKind.Constructor && called.ContainingType.Name == "TemporalWorker"))
                {
                    result.Workers.Add(site);
                }
                foreach (var argument in node.DescendantNodes().OfType<ArgumentSyntax>())
                {
                    if (model.GetSymbolInfo(argument.Expression).Symbol is IMethodSymbol callback &&
                        declarations.ContainsKey(callback.OriginalDefinition))
                    {
                        result.Calls.Add(callback.OriginalDefinition);
                    }
                }
                if (called.Name is "AddAllActivities" or "AddAllNexusServices")
                {
                    foreach (var argument in node.DescendantNodes().OfType<ArgumentSyntax>())
                    {
                        if (model.GetTypeInfo(argument.Expression).Type is INamedTypeSymbol callbackType)
                        {
                            foreach (var callback in callbackType.GetMembers().OfType<IMethodSymbol>())
                            {
                                if (declarations.ContainsKey(callback.OriginalDefinition))
                                {
                                    result.Calls.Add(callback.OriginalDefinition);
                                }
                            }
                        }
                    }
                }
            }
            if (called.MethodKind == MethodKind.Constructor &&
                called.ContainingType.Locations.Any(location => location.IsInSource))
            {
                foreach (var callback in called.ContainingType.GetMembers().OfType<IMethodSymbol>().Where(callback =>
                    callback.Name is "InitializeAsync" or "DisposeAsync" or "ConfigureWorker" or "ConfigureClient"))
                {
                    if (declarations.ContainsKey(callback.OriginalDefinition))
                    {
                        result.Calls.Add(callback.OriginalDefinition);
                    }
                }
            }
        }
        return result;
    }

    private sealed class MethodFacts
    {
        public HashSet<IMethodSymbol> Calls { get; } = new(SymbolEqualityComparer.Default);

        public List<object> Starts { get; } = new();

        public List<object> Servers { get; } = new();

        public List<object> Workers { get; } = new();

        public List<object> Unresolved { get; } = new();

        public List<object> Variants { get; } = new();

        public Dictionary<string, object> Workflows { get; } = new(StringComparer.Ordinal);
    }
}
