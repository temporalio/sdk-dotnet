namespace Temporalio.HistorySource;

using System.Text.Json;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1)
        {
            throw new ArgumentException("Usage: HistorySource REQUESTS.json");
        }
        using var requests = JsonDocument.Parse(await File.ReadAllTextAsync(args[0]));
        var projects = new Dictionary<string, SourceProject>(StringComparer.Ordinal);
        foreach (var request in requests.RootElement.EnumerateArray())
        {
            var id = request.GetProperty("id").GetString()!;
            try
            {
                var path = request.GetProperty("project").GetString()!;
                if (!projects.TryGetValue(path, out var project))
                {
                    project = SourceProject.Load(path);
                    projects.Add(path, project);
                }
                var result = project.Analyze(
                    request.GetProperty("factory").GetString()!,
                    request.GetProperty("workflow_type").GetString()!);
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id,
                    implementation = result.Implementation,
                    configuration = result.Configuration,
                    dependencies = result.Dependencies,
                    policy = "scoped-application-source-v1",
                }));
            }
            catch (UnresolvedException error)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { id, error = error.Message }));
            }
        }
        return 0;
    }
}
