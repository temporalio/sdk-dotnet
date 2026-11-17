namespace Temporalio.Tests;

public static class Program
{
    internal static bool InProc { get; private set; }

    internal static bool Verbose { get; private set; }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "cloud-namespace")
        {
            return await CloudNamespaceCommand.RunAsync(args.Skip(1).ToArray());
        }

        // Runners such as the VSTest adapter behind `dotnet test` also launch this executable,
        // passing -automated either directly or inside an "@@ <file>" response file. Only a direct
        // run should log to the console, since a runner's output must stay machine-parseable.
        InProc = !args.Contains("-automated") && !(args.Length > 0 && args[0] == "@@");
        Verbose = args.Contains("-verbose");
        return await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
    }
}
