namespace Temporalio.Tests;

public static class Program
{
    internal static bool InProc { get; private set; }

    internal static bool Verbose { get; private set; }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "cloud-namespace")
        {
            return await CloudNamespaceCommand.RunAsync(args[1..]);
        }

        // `dotnet test` and IDE test explorers start this executable as a Microsoft.Testing.Platform
        // server. This is the same check as the entry point that xUnit generates.
        if (args.Any(arg => arg is "--server" or "--internal-msbuild-node"))
        {
            return await Xunit.MicrosoftTestingPlatform.TestPlatformTestFramework.RunAsync(
                args, SelfRegisteredExtensions.AddSelfRegisteredExtensions);
        }

        // Other xUnit runners pass -automated and parse this executable's output, so only a direct
        // run should log to the console.
        InProc = !args.Contains("-automated");
        Verbose = args.Contains("-verbose");
        return await Xunit.Runner.InProc.SystemConsole.ConsoleRunner.Run(args);
    }
}
