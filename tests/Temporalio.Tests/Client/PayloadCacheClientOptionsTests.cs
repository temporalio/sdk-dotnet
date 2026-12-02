namespace Temporalio.Tests.Client;

using Temporalio.Client;
using Temporalio.Converters;
using Xunit;
using Xunit.Abstractions;

public class PayloadCacheClientOptionsTests : TestBase
{
    public PayloadCacheClientOptionsTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public void CreateLazy_PayloadCacheSet_ClientUsesIt()
    {
        var cache = new InMemoryPayloadCache();

        var client = TemporalClient.CreateLazy(new("localhost:7233") { PayloadCache = cache });

        Assert.IsType<MetricsPayloadCache>(client.Options.DataConverter.PayloadCache);
        Assert.Same(cache, client.Options.PayloadCache);
    }

    [Fact]
    public void CreateLazy_Unset_DoesNotCache()
    {
        var client = TemporalClient.CreateLazy(new("localhost:7233"));

        Assert.Null(client.Options.DataConverter.PayloadCache);
    }

    [Fact]
    public void CreateLazy_DataConverterFromCachingClient_DoesNotCarryItsCache()
    {
        var caching = TemporalClient.CreateLazy(
            new("localhost:7233") { PayloadCache = new InMemoryPayloadCache() });

        var client = TemporalClient.CreateLazy(
            new("localhost:7233") { DataConverter = caching.Options.DataConverter });

        Assert.Null(client.Options.DataConverter.PayloadCache);
    }

    [Fact]
    public void CreateLazy_CacheAndDisableBothSet_Throws()
    {
        Assert.Throws<ArgumentException>(() => TemporalClient.CreateLazy(new("localhost:7233")
        {
            PayloadCache = new InMemoryPayloadCache(),
            DisablePayloadCache = true,
        }));
    }

    [Fact]
    public void CreateLazy_PluginDisablesWhileCacheSet_Throws()
    {
        Assert.Throws<ArgumentException>(() => TemporalClient.CreateLazy(new("localhost:7233")
        {
            PayloadCache = new InMemoryPayloadCache(),
            Plugins = new[] { new ConfigurePlugin(options => options.DisablePayloadCache = true) },
        }));
    }

    [Fact]
    public void CreateLazy_PluginSetsCache_ClientUsesIt()
    {
        var cache = new InMemoryPayloadCache();

        var client = TemporalClient.CreateLazy(new("localhost:7233")
        {
            Plugins = new[] { new ConfigurePlugin(options => options.PayloadCache = cache) },
        });

        Assert.IsType<MetricsPayloadCache>(client.Options.DataConverter.PayloadCache);
        Assert.Same(cache, client.Options.PayloadCache);
    }

    [Fact]
    public void Clone_SharesPayloadCache()
    {
        var cache = new InMemoryPayloadCache();
        var options = new TemporalClientOptions { PayloadCache = cache, DisablePayloadCache = true };
        var connectOptions = new TemporalClientConnectOptions("localhost:7233")
        {
            PayloadCache = cache,
            DisablePayloadCache = true,
        };

        var cloned = (TemporalClientOptions)options.Clone();
        var connectCloned = (TemporalClientConnectOptions)connectOptions.Clone();
        var converted = connectOptions.ToClientOptions();

        Assert.Same(cache, cloned.PayloadCache);
        Assert.True(cloned.DisablePayloadCache);
        Assert.Same(cache, connectCloned.PayloadCache);
        Assert.True(connectCloned.DisablePayloadCache);
        Assert.Same(cache, converted.PayloadCache);
        Assert.True(converted.DisablePayloadCache);
    }

    private sealed class ConfigurePlugin : ITemporalClientPlugin
    {
        private readonly Action<TemporalClientOptions> configure;

        public ConfigurePlugin(Action<TemporalClientOptions> configure) => this.configure = configure;

        public string Name => "ConfigurePlugin";

        public void ConfigureClient(TemporalClientOptions options) => configure(options);

        public Task<TemporalConnection> ConnectAsync(
            TemporalClientConnectOptions options,
            Func<TemporalClientConnectOptions, Task<TemporalConnection>> continuation) =>
            continuation(options);
    }
}
