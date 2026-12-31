using Temporalio.Exceptions;

namespace Temporalio.Tests;

using Temporalio.Client;
using Temporalio.Common;
using Temporalio.Runtime;
using Xunit;
using Xunit.Abstractions;

[Collection("Environment")]
public abstract class WorkflowEnvironmentTestBase : TestBase
{
    protected static readonly SearchAttributeKey<bool> AttrBool =
        SearchAttributeKey.CreateBool("DotNetTemporalTestBool");

    protected static readonly SearchAttributeKey<DateTimeOffset> AttrDateTime =
        SearchAttributeKey.CreateDateTimeOffset("DotNetTemporalTestDateTime");

    protected static readonly SearchAttributeKey<double> AttrDouble =
        SearchAttributeKey.CreateDouble("DotNetTemporalTestDouble");

    protected static readonly SearchAttributeKey<string> AttrKeyword =
        SearchAttributeKey.CreateKeyword("DotNetTemporalTestKeyword");

    protected static readonly SearchAttributeKey<IReadOnlyCollection<string>> AttrKeywordList =
        SearchAttributeKey.CreateKeywordList("DotNetTemporalTestKeywordList");

    protected static readonly SearchAttributeKey<long> AttrLong =
        SearchAttributeKey.CreateLong("DotNetTemporalTestLong");

    protected static readonly SearchAttributeKey<string> AttrText =
        SearchAttributeKey.CreateText("DotNetTemporalTestText");

    protected WorkflowEnvironmentTestBase(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output)
    {
        Env = env;
        // We need to update the client logger with our factory
        var newOptions = (TemporalClientOptions)env.Client.Options.Clone();
        newOptions.LoggerFactory = LoggerFactory;
        Client = new TemporalClient(env.Client.Connection, newOptions);
    }

    internal static IReadOnlyCollection<SearchAttributeKey> CustomSearchAttributes =>
        new SearchAttributeKey[]
        {
            AttrBool, AttrDateTime, AttrDouble, AttrKeyword, AttrKeywordList, AttrLong, AttrText,
        };

    protected WorkflowEnvironment Env { get; private init; }

    protected ITemporalClient Client { get; private init; }

    protected async Task<TemporalClient> ConnectClientWithRuntimeAsync(TemporalRuntime runtime)
    {
        var connectionOptions = (TemporalConnectionOptions)Client.Connection.Options.Clone();
        connectionOptions.Runtime = runtime;
        return new(
            await TemporalConnection.ConnectAsync(connectionOptions),
            (TemporalClientOptions)Client.Options.Clone());
    }

    /// <summary>Check for Worker Versioning feature support.</summary>
    /// <returns>True if the server supports it.</returns>
    protected async Task<bool> ServerSupportsWorkerVersioning()
    {
        var tq = $"tq-test-worker-ver-{Guid.NewGuid()}";
        try
        {
#pragma warning disable CS0618 // Testing obsolete APIs
            await Client.UpdateWorkerBuildIdCompatibilityAsync(tq, new BuildIdOp.AddNewDefault("yoyoyo"));
#pragma warning restore CS0618
        }
        catch (RpcException e) when (e.Code == RpcException.StatusCode.PermissionDenied ||
                                     e.Code == RpcException.StatusCode.Unimplemented)
        {
            return false;
        }

        return true;
    }

    protected async Task EnsureSearchAttributesPresentAsync()
    {
        try
        {
            // Only add search attributes if not present
            var resp = await Client.OperatorService.ListSearchAttributesAsync(
                new() { Namespace = Client.Options.Namespace });
            if (resp.CustomAttributes.ContainsKey(AttrBool.Name))
            {
                return;
            }
            await Client.OperatorService.AddSearchAttributesAsync(new()
            {
                Namespace = Client.Options.Namespace,
                SearchAttributes = { CustomSearchAttributes.ToDictionary(key => key.Name, key => key.ValueType) },
            });
        }
        catch (RpcException e) when (e.Code == RpcException.StatusCode.PermissionDenied ||
                                     e.Code == RpcException.StatusCode.Unimplemented)
        {
            // Cloud refuses OperatorService calls, so the Cloud CI harness adds these search
            // attributes when it creates the namespace. A namespace from somewhere else can lack
            // them, and then a test that upserts a missing attribute hangs while its workflow task
            // fails and retries. This visibility query fails immediately on an undefined attribute.
            await Client.CountWorkflowsAsync(string.Join(
                " AND ", CustomSearchAttributes.Select(key => $"{key.Name} IS NULL")));
            return;
        }
        var listResp = await Client.OperatorService.ListSearchAttributesAsync(
            new() { Namespace = Client.Options.Namespace });
        Assert.Contains(AttrBool.Name, listResp.CustomAttributes.Keys);
    }
}
