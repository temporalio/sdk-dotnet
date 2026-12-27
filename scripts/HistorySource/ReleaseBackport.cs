namespace Temporalio.HistorySource;

using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal static class ReleaseBackport
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Run(string releaseDirectory, string toolingDirectory, string reportPath)
    {
        var report = new List<object>();
        foreach (var currentPath in Directory.GetFiles(toolingDirectory, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(toolingDirectory, currentPath);
            if (relative.Split(Path.DirectorySeparatorChar).Any(p => p is "History" or "bin" or "obj"))
            {
                continue;
            }
            var current = CSharpSyntaxTree.ParseText(File.ReadAllText(currentPath)).GetCompilationUnitRoot();
            var marked = current.DescendantNodes().OfType<MethodDeclarationSyntax>().
                Where(m => m.AttributeLists.SelectMany(a => a.Attributes).
                    Any(a => a.Name.ToString().Contains("HistoryFact", StringComparison.Ordinal) ||
                        a.Name.ToString().Contains("HistoryTheory", StringComparison.Ordinal))).ToArray();
            if (marked.Length == 0)
            {
                continue;
            }
            var originalPath = Path.Combine(releaseDirectory, relative);
            if (!File.Exists(originalPath))
            {
                throw new InvalidOperationException($"Opted-in source missing from release: {relative}");
            }
            var text = SourceText.From(File.ReadAllText(originalPath));
            var original = CSharpSyntaxTree.ParseText(text).GetCompilationUnitRoot();
            var methods = original.DescendantNodes().OfType<MethodDeclarationSyntax>().ToDictionary(Key);
            var edits = new List<TextChange>();
            foreach (var method in marked)
            {
                if (!methods.TryGetValue(Key(method), out var old))
                {
                    throw new InvalidOperationException($"Opted-in method missing from release: {relative} {Key(method)}");
                }
                var marker = method.AttributeLists.SelectMany(a => a.Attributes).
                    Single(a => a.Name.ToString().Contains("HistoryFact", StringComparison.Ordinal) ||
                        a.Name.ToString().Contains("HistoryTheory", StringComparison.Ordinal));
                var oldMarker = old.AttributeLists.SelectMany(a => a.Attributes).
                    Single(a => a.Name.ToString() is "Fact" or "Theory");
                edits.Add(new(oldMarker.Span, marker.ToString()));
                report.Add(new
                {
                    file = relative,
                    method = Key(method),
                    current_body_matches_release = method.Body?.ToFullString() == old.Body?.ToFullString(),
                    release_body_preserved = true,
                    release_attributes = old.AttributeLists.ToFullString(),
                    current_attributes = method.AttributeLists.ToFullString(),
                });
            }
            foreach (var type in current.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var additions = type.Members.OfType<MethodDeclarationSyntax>().
                    Where(m => m.Identifier.ValueText.Contains("History", StringComparison.Ordinal) &&
                        m.Modifiers.Any(SyntaxKind.StaticKeyword) && !methods.ContainsKey(Key(m))).ToArray();
                if (additions.Length == 0)
                {
                    continue;
                }
                var oldType = original.DescendantNodes().OfType<ClassDeclarationSyntax>().
                    Single(t => TypeKey(t) == TypeKey(type));
                edits.Add(new(
                    new TextSpan(oldType.OpenBraceToken.Span.End, 0),
                    "\n" + string.Join("\n\n", additions.Select(m => "    " + m.ToString())) + "\n"));
            }
            var oldUsings = original.DescendantNodes().OfType<UsingDirectiveSyntax>().ToArray();
            var usings = oldUsings.Concat(current.DescendantNodes().OfType<UsingDirectiveSyntax>()).
                DistinctBy(u => u.ToString(), StringComparer.Ordinal).
                OrderBy(u => u.Alias != null ? 2 : u.Name!.ToString().StartsWith("System", StringComparison.Ordinal) ? 0 : 1).
                ThenBy(u => u.Alias?.Name.ToString() ?? u.Name!.ToString(), StringComparer.Ordinal).
                Select(u => u.ToString());
            edits.Add(new(
                TextSpan.FromBounds(oldUsings[0].Span.Start, oldUsings[^1].FullSpan.End),
                string.Join("\n", usings) + "\n"));
            File.WriteAllText(originalPath, text.WithChanges(edits).ToString());
        }
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, JsonOptions));
    }

    private static string TypeKey(TypeDeclarationSyntax type) =>
        string.Join(".", type.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.ValueText));

    private static string Key(MethodDeclarationSyntax method) =>
        TypeKey((TypeDeclarationSyntax)method.Parent!) + "." + method.Identifier.ValueText +
        method.TypeParameterList?.ToString() + method.ParameterList.ToString();
}
