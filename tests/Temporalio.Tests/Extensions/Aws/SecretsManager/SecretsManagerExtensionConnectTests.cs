namespace Temporalio.Tests.Extensions.Aws.SecretsManager;

using Temporalio.Client;
using Temporalio.Extensions.Aws.SecretsManager;
using Xunit;
using Xunit.Abstractions;
using static Temporalio.Tests.Extensions.Aws.SecretsManager.SecretsManagerExtensionTests;
using static Temporalio.Tests.Extensions.Aws.SecretsManager.TestHelpers;

/// <summary>
/// Tests that connect to the local test server.
/// </summary>
[CloudTestExclusion(
    CloudTestExclusionReason.RequiresLocalServer,
    "Connects without TLS using a fake API key from fake Secrets Manager secrets.")]
public class SecretsManagerExtensionConnectTests : WorkflowEnvironmentTestBase
{
    public SecretsManagerExtensionConnectTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    [Fact]
    public async Task ConnectAsync_ApiKeyIsRefreshedInBackground()
    {
        var secrets = new FakeSecrets().Put("id", "key1");
        var options = LocalOptions(secrets, refreshInterval: TimeSpan.Zero);
        Plugin(options).MinRefreshInterval = TimeSpan.FromMilliseconds(20);
        var client = await TemporalClient.ConnectAsync(options);
        Assert.Equal("key1", client.Connection.ApiKey);

        secrets.Put("id", "key2");
        await WaitUntilAsync(() => client.Connection.ApiKey == "key2");
        var entry = Plugin(options).Cache.ApiKey!;
        lock (entry.Lock)
        {
            Assert.Null(entry.FailedAt);
        }

        // A failed refresh keeps the current key. Wait for the cache to record the failure, not for
        // another fetch. The failed fetch can occur before a fetch count is read, and after it the
        // cache returns the stale key without a fetch until FailedRefreshRetryInterval has passed.
        secrets.Put("id", new InvalidOperationException("down"));
        await WaitUntilAsync(() =>
        {
            lock (entry.Lock)
            {
                return entry.FailedAt != null;
            }
        });
        Assert.Equal("key2", client.Connection.ApiKey);
        GC.KeepAlive(client);
    }

    [Fact]
    public async Task ConnectAsync_ApiKeyIsRemovedPastMaxStaleness()
    {
        var secrets = new FakeSecrets().Put("id", "key1");
        var options = LocalOptions(secrets, refreshInterval: TimeSpan.Zero);
        var plugin = Plugin(options);
        plugin.MinRefreshInterval = TimeSpan.FromMilliseconds(20);
        var now = TimeSpan.Zero;
        plugin.Cache.Now = () => now;
        var client = await TemporalClient.ConnectAsync(options);
        Assert.Equal("key1", client.Connection.ApiKey);

        secrets.Put("id", new InvalidOperationException("down"));
        now += plugin.Cache.MaxStaleness + TimeSpan.FromTicks(1);
        await WaitUntilAsync(() => client.Connection.ApiKey == null);

        // A successful refresh sets the key again
        secrets.Put("id", "key2");
        await WaitUntilAsync(() => client.Connection.ApiKey == "key2");
        GC.KeepAlive(client);
    }

    [Fact]
    public async Task ConnectAsync_ApiKeyIsRemovedOnUnexpectedRefreshError()
    {
        var secrets = new FakeSecrets().Put("id", "key1");
        var options = LocalOptions(secrets, refreshInterval: TimeSpan.Zero);
        var plugin = Plugin(options);
        plugin.MinRefreshInterval = TimeSpan.FromMilliseconds(20);
        var now = plugin.Cache.Now;
        var client = await TemporalClient.ConnectAsync(options);
        Assert.Equal("key1", client.Connection.ApiKey);

        // Not a fetch failure, so a bug in the cache
        plugin.Cache.Now = () => throw new InvalidOperationException("bug");
        await WaitUntilAsync(() => client.Connection.ApiKey == null);

        // The refresh loop is still running
        plugin.Cache.Now = now;
        secrets.Put("id", "key2");
        await WaitUntilAsync(() => client.Connection.ApiKey == "key2");
        GC.KeepAlive(client);
    }

    [Fact]
    public async Task ConnectAsync_RefreshStopsWhenConnectionIsCollected()
    {
        var secrets = new FakeSecrets().Put("id", "key1");
        var options = LocalOptions(secrets, refreshInterval: TimeSpan.Zero);
        Plugin(options).MinRefreshInterval = TimeSpan.FromMilliseconds(20);
        var connectionRef = await ConnectAndForgetAsync(options);
        await WaitUntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !connectionRef.TryGetTarget(out _);
        });
        var calls = secrets.CallCount("id");
        await Task.Delay(200);
        // At most a refresh that was already in progress, rather than one every 20ms
        Assert.True(secrets.CallCount("id") <= calls + 1);
    }

    private static async Task<WeakReference<TemporalConnection>> ConnectAndForgetAsync(
        TemporalClientConnectOptions options)
    {
        var client = await TemporalClient.ConnectAsync(options);
        return new((TemporalConnection)client.Connection);
    }

    private TemporalClientConnectOptions LocalOptions(FakeSecrets secrets, TimeSpan refreshInterval)
    {
        var options = Load(
            $"[profile.default]\naddress = \"{Client.Connection.Options.TargetHost}\"\n" +
                "[profile.default.tls]\ndisabled = true\n" + Ext + "api_key_id = \"id\"\n",
            secrets,
            options: new SecretsManagerExtensionOptions { RefreshInterval = refreshInterval });
        options.Namespace = Client.Options.Namespace;
        return options;
    }
}
