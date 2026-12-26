namespace Temporalio.Tests;

public static class Program
{
    internal static bool InProc { get; private set; }

    internal static bool Verbose { get; private set; }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "history-discover")
        {
            return await History.HistoryDiscoveryCommand.RunAsync(args[1..]);
        }
        if (args.Length > 0 && args[0] == "history-replay")
        {
            return await History.HistoryReplayCommand.RunAsync(args[1..]);
        }
        var export = args.FirstOrDefault(arg => arg.StartsWith("--export-histories=", StringComparison.Ordinal));
        if (export != null)
        {
            Environment.SetEnvironmentVariable("TEMPORAL_TEST_HISTORY_DIR", export["--export-histories=".Length..]);
            args = args.Where(arg => arg != export).ToArray();
        }
        if (args.Length > 0 && args[0] == "cloud-namespace")
        {
            return await CloudNamespaceCommand.RunAsync(args[1..]);
        }

        InProc = true;
        Verbose = args.Contains("-verbose");
        // Always put self assembly as first arg if "--help" isn't first arg
        if (args.Length != 1 || args[0] != "--help")
        {
            var newArgs = new string[args.Length + 1];
            newArgs[0] = typeof(Program).Assembly.Location;
            Array.Copy(args, 0, newArgs, 1, args.Length);
            args = newArgs;
        }
        return Xunit.ConsoleClient.Program.Main(args);
    }
}
