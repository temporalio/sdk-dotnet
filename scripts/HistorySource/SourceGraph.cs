namespace Temporalio.HistorySource;

using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed class SourceGraph(SourceProject project, bool factory)
{
    private readonly SortedDictionary<string, string> nodes = new(StringComparer.Ordinal);
    private readonly SortedSet<string> references = new(StringComparer.Ordinal);
    private readonly HashSet<ISymbol> seen = new(SymbolEqualityComparer.Default);
    private readonly HashSet<IAssemblySymbol> assemblies = new(SymbolEqualityComparer.Default);
    private readonly SortedDictionary<string, string> registrationAttributes = new(StringComparer.Ordinal);

    internal Dictionary<INamedTypeSymbol, string> Registrations { get; } = new(SymbolEqualityComparer.Default);

    internal IEnumerable<string> Dependencies => references;

    internal string Encode() => JsonSerializer.Serialize(new
    {
        nodes,
        references,
        registrationAttributes,
        registrations = Registrations.Select(pair =>
            pair.Value + ":" + SourceProject.SymbolName(pair.Key)).Order(StringComparer.Ordinal).ToArray(),
    });

    internal void AddType(INamedTypeSymbol type)
    {
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, project.Compilation.Assembly))
        {
            AddExternal(type);
            return;
        }
        if (!seen.Add(type.OriginalDefinition))
        {
            return;
        }
        var declarations = type.OriginalDefinition.DeclaringSyntaxReferences;
        if (declarations.Length == 0)
        {
            throw new UnresolvedException($"Missing application type declaration: {type}");
        }
        foreach (var declaration in declarations)
        {
            AddNode(SourceProject.SymbolName(type), declaration.GetSyntax());
        }
    }

    internal void AddMember(ISymbol symbol)
    {
        if (!SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, project.Compilation.Assembly))
        {
            AddExternal(symbol);
            return;
        }
        if (symbol is INamedTypeSymbol type)
        {
            AddType(type);
            return;
        }
        var owner = symbol.ContainingType;
        if (owner != null && !IsTestContainer(owner))
        {
            AddType(owner);
            return;
        }
        if (!seen.Add(symbol.OriginalDefinition))
        {
            return;
        }
        if (symbol.DeclaringSyntaxReferences.Length == 0)
        {
            throw new UnresolvedException($"Unresolved generated application member: {symbol}");
        }
        foreach (var declaration in symbol.DeclaringSyntaxReferences)
        {
            var node = declaration.GetSyntax();
            if (node is VariableDeclaratorSyntax)
            {
                node = node.Parent!.Parent!;
            }
            AddNode(SourceProject.SymbolName(symbol), node);
        }
    }

    private static bool IsTestContainer(INamedTypeSymbol type)
    {
        for (var parent = type.BaseType; parent != null; parent = parent.BaseType)
        {
            if (parent.Name is "WorkflowEnvironmentTestBase" or "TestBase")
            {
                return true;
            }
        }
        return false;
    }

    private static void CheckSupported(ISymbol symbol, SyntaxNode node)
    {
        var owner = symbol.ContainingType?.ToDisplayString() ?? string.Empty;
        if (owner == "System.Environment" || owner.StartsWith("System.IO.", StringComparison.Ordinal) ||
            owner.StartsWith("System.Reflection.", StringComparison.Ordinal) ||
            owner is "System.Type" or "System.AppDomain" or "System.Random" ||
            owner.StartsWith("System.Diagnostics.Stack", StringComparison.Ordinal) ||
            symbol.Name == "GetType" ||
            symbol.Name is "AssemblyQualifiedName" or "ModuleVersionId" or "Assembly" ||
            (owner is "System.DateTime" or "System.DateTimeOffset" && symbol.Name is "Now" or "UtcNow") ||
            (owner == "System.Guid" && symbol.Name == "NewGuid"))
        {
            throw new UnresolvedException($"Ambient state or reflection dependency: {symbol}");
        }
        if (symbol is IMethodSymbol called && called.Parameters.Any(parameter =>
            parameter.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices" &&
                attribute.AttributeClass.Name.StartsWith("Caller", StringComparison.Ordinal))))
        {
            throw new UnresolvedException($"Caller-sensitive application source: {symbol}");
        }
        if (symbol is IFieldSymbol { IsStatic: true, IsConst: false } field &&
            field.Locations.Any(location => location.IsInSource) &&
            (!field.IsReadOnly || field.Type.IsReferenceType))
        {
            throw new UnresolvedException($"Mutable static application state: {symbol}");
        }
        if (symbol is IMethodSymbol { ContainingType.TypeKind: TypeKind.Interface } method &&
            method.Locations.Any(location => location.IsInSource))
        {
            throw new UnresolvedException($"Unresolved application interface dispatch: {symbol}");
        }
        if (symbol is IMethodSymbol { IsVirtual: true, IsSealed: false } virtualMethod &&
            virtualMethod.Locations.Any(location => location.IsInSource) &&
            node is not MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax } &&
            node is not InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax },
            } &&
            !node.Ancestors().OfType<MemberAccessExpressionSyntax>().
                Any(access => access.Expression is BaseExpressionSyntax))
        {
            throw new UnresolvedException($"Unresolved application virtual dispatch: {symbol}");
        }
        if (SourceProject.IsSdk(symbol.ContainingAssembly) &&
            symbol.Name is "BuildId" or "CurrentBuildId" or "SdkVersion" or "DeploymentVersion" &&
            node.Parent is not AssignmentExpressionSyntax)
        {
            throw new UnresolvedException($"SDK/build identity observation: {symbol}");
        }
    }

    private void AddNode(string key, SyntaxNode node)
    {
        var model = project.Compilation.GetSemanticModel(node.SyntaxTree);
        if (node.DescendantTokens().Any(token =>
            token.IsKind(SyntaxKind.UnsafeKeyword) || token.IsKind(SyntaxKind.ExternKeyword)))
        {
            throw new UnresolvedException($"Unsafe or external application source: {key}");
        }
        if (node.DescendantTrivia(descendIntoTrivia: true).Any(trivia =>
            trivia.IsKind(SyntaxKind.DisabledTextTrivia) ||
            (trivia.IsDirective && trivia.GetStructure() is not
                (PragmaWarningDirectiveTriviaSyntax or RegionDirectiveTriviaSyntax or EndRegionDirectiveTriviaSyntax))))
        {
            throw new UnresolvedException($"Conditional application source: {key}");
        }
        var errors = model.GetDiagnostics(node.Span).
            Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0)
        {
            throw new UnresolvedException(
                $"Unresolved application source bindings: {key}: {string.Join("; ", errors.Select(error => error.ToString()))}");
        }
        var text = node.ReplaceTrivia(
            node.DescendantTrivia(descendIntoTrivia: true),
            (_, _) => default).WithoutTrivia().NormalizeWhitespace().ToFullString();
        nodes[key + "#" + nodes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)] = text;
        var skipped = new List<Microsoft.CodeAnalysis.Text.TextSpan>();
        if (factory)
        {
            foreach (var invocation in node.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is IMethodSymbol
                    {
                        Name: "AddWorkflow", TypeArguments.Length: 1,
                    } method && SourceProject.IsSdk(method.ContainingAssembly))
                {
                    if (method.TypeArguments[0] is not INamedTypeSymbol workflow)
                    {
                        throw new UnresolvedException("Non-concrete workflow registration");
                    }
                    var attribute = workflow.GetAttributes().SingleOrDefault(attribute =>
                        attribute.AttributeClass?.ToDisplayString() == "Temporalio.Workflows.WorkflowAttribute") ??
                        throw new UnresolvedException($"Missing workflow attribute: {workflow}");
                    if (attribute.NamedArguments.Any(argument => argument.Key == "Dynamic" && argument.Value.Value is true))
                    {
                        throw new UnresolvedException("Dynamic workflow registration");
                    }
                    var logical = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Name").Value.Value as string ??
                        attribute.ConstructorArguments.FirstOrDefault().Value as string ?? workflow.Name;
                    Registrations[workflow] = logical;
                    registrationAttributes[SourceProject.SymbolName(workflow)] = string.Join(
                        ";",
                        attribute.ConstructorArguments.Select(value => value.ToCSharpString()).
                            Concat(attribute.NamedArguments.OrderBy(argument => argument.Key, StringComparer.Ordinal).
                                Select(argument => argument.Key + "=" + argument.Value.ToCSharpString())));
                    var generic = invocation.Expression.DescendantNodesAndSelf().
                        OfType<GenericNameSyntax>().LastOrDefault(name => name.Identifier.ValueText == "AddWorkflow");
                    if (generic != null)
                    {
                        skipped.Add(generic.TypeArgumentList.Span);
                    }
                }
            }
        }
        foreach (var item in node.DescendantNodesAndSelf())
        {
            if (skipped.Any(span => span.Contains(item.Span)))
            {
                continue;
            }
            if (item is not (ExpressionSyntax or AttributeSyntax or ConstructorInitializerSyntax))
            {
                continue;
            }
            var info = model.GetSymbolInfo(item);
            if (info.Symbol is { } symbol)
            {
                if (symbol is INamespaceSymbol or IAliasSymbol)
                {
                    continue;
                }
                CheckSupported(symbol, item);
                if (symbol.ContainingAssembly == null)
                {
                    continue;
                }
                if (SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, project.Compilation.Assembly))
                {
                    if (symbol.DeclaringSyntaxReferences.Any(reference =>
                        reference.SyntaxTree == node.SyntaxTree && node.FullSpan.Contains(reference.Span)))
                    {
                        continue;
                    }
                    AddMember(symbol);
                }
                else
                {
                    AddExternal(symbol);
                }
            }
            else if (item is InvocationExpressionSyntax
            {
                Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" },
            })
            {
                // nameof has no invocation symbol; its operand's resolved identity is still visited.
            }
            else if (item is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
            {
                throw new UnresolvedException($"Dynamic or unresolved invocation: {item}");
            }
            if (item is ExpressionSyntax expression && model.GetTypeInfo(expression).Type?.TypeKind == TypeKind.Dynamic)
            {
                throw new UnresolvedException($"Dynamic application expression: {item}");
            }
        }
    }

    private void AddExternal(ISymbol symbol)
    {
        var assembly = symbol.ContainingAssembly;
        references.Add("api:" + SourceProject.SymbolName(symbol));
        if (assembly != null && !SourceProject.IsSdk(assembly))
        {
            AddAssembly(assembly);
        }
    }

    private void AddAssembly(IAssemblySymbol assembly)
    {
        if (!assemblies.Add(assembly))
        {
            return;
        }
        var reference = project.Compilation.References.FirstOrDefault(reference =>
            SymbolEqualityComparer.Default.Equals(project.Compilation.GetAssemblyOrModuleSymbol(reference), assembly));
        if (reference?.Display is not { } path || !project.References.TryGetValue(path, out var hash))
        {
            throw new UnresolvedException($"Unresolved application dependency assembly: {assembly.Identity}");
        }
        references.Add("dependency:" + assembly.Identity + ":" + hash);
        foreach (var dependency in assembly.Modules.SelectMany(module => module.ReferencedAssemblySymbols))
        {
            if (!SourceProject.IsSdk(dependency))
            {
                AddAssembly(dependency);
            }
        }
    }
}
