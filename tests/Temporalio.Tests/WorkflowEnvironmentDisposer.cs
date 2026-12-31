namespace Temporalio.Tests;

// The SDK's WorkflowEnvironment only implements IAsyncDisposable on .NET Core, so tests that start
// their own environment pair it with this to have it shut down by `await using` on every target.
public sealed class WorkflowEnvironmentDisposer : IAsyncDisposable
{
    private readonly Temporalio.Testing.WorkflowEnvironment env;

    public WorkflowEnvironmentDisposer(Temporalio.Testing.WorkflowEnvironment env) => this.env = env;

#if NETFRAMEWORK
    public async ValueTask DisposeAsync() => await env.ShutdownAsync();
#else
    public ValueTask DisposeAsync() => env.DisposeAsync();
#endif
}
