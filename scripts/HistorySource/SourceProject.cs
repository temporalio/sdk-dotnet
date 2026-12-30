namespace Temporalio.HistorySource;

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

internal sealed class SourceProject(CSharpCompilation compilation, IReadOnlyDictionary<string, string> references, string options)
{
    internal CSharpCompilation Compilation { get; } = compilation;

    internal IReadOnlyDictionary<string, string> References { get; } = references;

    internal static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static bool IsSdk(IAssemblySymbol? assembly) =>
        assembly != null &&
        (assembly.Name == "Temporalio" || assembly.Name.StartsWith("Temporalio.Extensions.", StringComparison.Ordinal));

    internal static string SymbolName(ISymbol symbol) =>
        symbol.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    internal static SourceProject Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var input = document.RootElement;
        var root = input.GetProperty("directory").GetString()!;
        var properties = input.GetProperty("evaluation").GetProperty("Properties");
        var items = input.GetProperty("evaluation").GetProperty("Items");
        var defines = properties.GetProperty("DefineConstants").GetString()!.Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (!LanguageVersionFacts.TryParse(properties.GetProperty("LangVersion").GetString(), out var language))
        {
            throw new UnresolvedException("Unsupported producing C# language version");
        }
        var parse = new CSharpParseOptions(language, preprocessorSymbols: defines);
        var trees = new List<SyntaxTree>();
        foreach (var item in items.GetProperty("Compile").EnumerateArray())
        {
            var file = Path.GetFullPath(Path.Combine(root, item.GetProperty("Identity").GetString()!));
            if (!File.Exists(file))
            {
                throw new UnresolvedException($"Missing committed application compilation unit: {file}");
            }
            trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(file), parse, file));
        }
        var globals = new StringBuilder();
        foreach (var item in items.GetProperty("Using").EnumerateArray())
        {
            var name = item.GetProperty("Identity").GetString();
            var alias = item.TryGetProperty("Alias", out var a) ? a.GetString() : null;
            var isStatic = item.TryGetProperty("Static", out var s) &&
                string.Equals(s.GetString(), "true", StringComparison.OrdinalIgnoreCase);
            globals.Append("global using ");
            if (alias is { Length: > 0 })
            {
                globals.Append(alias).Append(" = ");
            }
            else if (isStatic)
            {
                globals.Append("static ");
            }
            globals.Append(name).AppendLine(";");
        }
        trees.Add(CSharpSyntaxTree.ParseText(globals.ToString(), parse, "sdk-global-usings.g.cs"));
        var metadata = new List<MetadataReference>();
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in items.GetProperty("ReferencePath").EnumerateArray())
        {
            var file = item.GetProperty("FullPath").GetString()!;
            metadata.Add(MetadataReference.CreateFromFile(file));
            hashes[file] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
        }
        var nullable = properties.GetProperty("Nullable").GetString() switch
        {
            "enable" => NullableContextOptions.Enable,
            "annotations" => NullableContextOptions.Annotations,
            "warnings" => NullableContextOptions.Warnings,
            _ => NullableContextOptions.Disable,
        };
        var compilationOptions = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            allowUnsafe: string.Equals(properties.GetProperty("AllowUnsafeBlocks").GetString(), "true", StringComparison.OrdinalIgnoreCase),
            checkOverflow: string.Equals(properties.GetProperty("CheckForOverflowUnderflow").GetString(), "true", StringComparison.OrdinalIgnoreCase),
            optimizationLevel: string.Equals(properties.GetProperty("Optimize").GetString(), "true", StringComparison.OrdinalIgnoreCase) ?
                OptimizationLevel.Release : OptimizationLevel.Debug,
            nullableContextOptions: nullable);
        var built = CSharpCompilation.Create("Temporalio.Tests", trees, metadata, compilationOptions);
        var identity = JsonSerializer.Serialize(new
        {
            language = language.ToString(),
            defines = defines.Order(StringComparer.Ordinal).ToArray(),
            nullable = nullable.ToString(),
            compilationOptions.CheckOverflow,
        });
        return new(built, hashes, identity);
    }

    internal AnalysisResult Analyze(string factoryReference, string workflowType)
    {
        if (Compilation.SyntaxTrees.Any(tree => tree.GetRoot().DescendantTokens().Any(token =>
            token.IsKind(SyntaxKind.IdentifierToken) &&
            token.ValueText is "ModuleInitializer" or "ModuleInitializerAttribute")))
        {
            throw new UnresolvedException("Application module initialization requires separate reachability proof");
        }
        var parts = factoryReference.Split(':');
        var type = Compilation.GetTypeByMetadataName(parts[0]) ??
            throw new UnresolvedException("Factory type is unavailable");
        var method = type.GetMembers(parts[1]).OfType<IMethodSymbol>().
            SingleOrDefault(method => method.IsStatic && method.Parameters.Length == 0) ??
            throw new UnresolvedException("Factory must resolve uniquely to a zero-argument static method");
        if (type.StaticConstructors.Any(constructor => !constructor.IsImplicitlyDeclared) ||
            type.GetMembers().OfType<IFieldSymbol>().Any(field => field.IsStatic && !field.IsConst))
        {
            throw new UnresolvedException("Factory containing-type static initialization requires separate proof");
        }
        var configuration = new SourceGraph(this, factory: true);
        configuration.AddMember(method);
        var candidates = configuration.Registrations.
            Where(pair => pair.Value == workflowType).Select(pair => pair.Key).ToArray();
        if (candidates.Length != 1)
        {
            throw new UnresolvedException("Cannot uniquely select workflow from explicit factory registrations");
        }
        var implementation = new SourceGraph(this, factory: false);
        implementation.AddType(candidates[0]);
        return new(
            Hash(options + implementation.Encode()),
            Hash(options + configuration.Encode()),
            configuration.Dependencies.Concat(implementation.Dependencies).
                Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray());
    }

    internal sealed record AnalysisResult(
        string Implementation, string Configuration, ImmutableArray<string> Dependencies);
}
