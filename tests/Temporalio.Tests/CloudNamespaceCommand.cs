using System.Diagnostics;
using Google.Protobuf;
using Temporalio.Api.Cloud.Namespace.V1;
using Temporalio.Api.Cloud.Operation.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using CloudSearchAttributeType = Temporalio.Api.Cloud.Namespace.V1.NamespaceSpec.Types.SearchAttributeType;

namespace Temporalio.Tests;

internal static class CloudNamespaceCommand
{
    private const string CloudRegion = "aws-ca-central-1";
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromMinutes(10);

    // Retrying the writes is safe because each sends a fixed AsyncOperationId that Cloud dedupes on.
    private static readonly RpcOptions RetryRpcOptions = new() { Retry = true };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 2 && args[0] == "create" && args[1] is "mtls" or "api-key")
        {
            await CreateAsync(args[1]);
        }
        else if (args.Length == 2 && args[0] == "delete")
        {
            await DeleteAsync(args[1]);
        }
        else
        {
            throw new ArgumentException(
                "Usage: Temporalio.Tests cloud-namespace create mtls|api-key | delete <namespace>",
                nameof(args));
        }
        return 0;
    }

    private static async Task CreateAsync(string authMethod)
    {
        var client = await ConnectAsync();
        var spec = new NamespaceSpec
        {
            Name = $"sdk-dotnet-ci-{RequiredEnv("GITHUB_RUN_ID")}-{RequiredEnv("GITHUB_RUN_ATTEMPT")}-{authMethod}",
            RetentionDays = 1,
            Replicas = { new ReplicaSpec { Region = CloudRegion } },
            // Cloud refuses the OperatorService calls that tests use to add these elsewhere.
            SearchAttributes =
            {
                WorkflowEnvironmentTestBase.CustomSearchAttributes.ToDictionary(
                    key => key.Name,
                    key => key.ValueType switch
                    {
                        IndexedValueType.Bool => CloudSearchAttributeType.Bool,
                        IndexedValueType.Datetime => CloudSearchAttributeType.Datetime,
                        IndexedValueType.Double => CloudSearchAttributeType.Double,
                        IndexedValueType.Int => CloudSearchAttributeType.Int,
                        IndexedValueType.Keyword => CloudSearchAttributeType.Keyword,
                        IndexedValueType.KeywordList => CloudSearchAttributeType.KeywordList,
                        IndexedValueType.Text => CloudSearchAttributeType.Text,
                        _ => throw new InvalidOperationException(
                            $"No Cloud search attribute type for {key.ValueType}"),
                    }),
            },
        };
        // Cloud fixes a namespace's auth method at creation and rejects enabling both, so each
        // auth method needs its own namespace.
        if (authMethod == "mtls")
        {
            spec.MtlsAuth = new()
            {
                AcceptedClientCa = ByteString.CopyFrom(
                    await File.ReadAllBytesAsync(RequiredEnv("TEMPORAL_CLOUD_CLIENT_CA_PATH"))),
                Enabled = true,
            };
        }
        else
        {
            spec.ApiKeyAuth = new() { Enabled = true };
        }
        var result = await client.CloudService.CreateNamespaceAsync(
            new()
            {
                AsyncOperationId = Guid.NewGuid().ToString(),
                Spec = spec,
            },
            RetryRpcOptions);
        if (string.IsNullOrEmpty(result.Namespace))
        {
            throw new InvalidOperationException("Create namespace response did not include a namespace");
        }

        // Persist the namespace before polling so cleanup can run if provisioning later fails.
        await File.AppendAllTextAsync(
            RequiredEnv("GITHUB_OUTPUT"),
            $"namespace={result.Namespace}{Environment.NewLine}");
        await WaitForOperationAsync(client, result.AsyncOperation);
    }

    private static async Task DeleteAsync(string namespaceName)
    {
        var client = await ConnectAsync();
        var existing = await client.CloudService.GetNamespaceAsync(
            new() { Namespace = namespaceName },
            RetryRpcOptions);
        var resourceVersion = existing.Namespace?.ResourceVersion;
        if (string.IsNullOrEmpty(resourceVersion))
        {
            throw new InvalidOperationException(
                $"Cloud namespace {namespaceName} did not include a resource version");
        }

        var result = await client.CloudService.DeleteNamespaceAsync(
            new()
            {
                Namespace = namespaceName,
                ResourceVersion = resourceVersion,
                AsyncOperationId = Guid.NewGuid().ToString(),
            },
            RetryRpcOptions);
        await WaitForOperationAsync(client, result.AsyncOperation);
    }

    private static Task<TemporalCloudOperationsClient> ConnectAsync() =>
        TemporalCloudOperationsClient.ConnectAsync(
            new(RequiredEnv("TEMPORAL_CLIENT_CLOUD_API_KEY"))
            {
                Version = RequiredEnv("TEMPORAL_CLIENT_CLOUD_API_VERSION"),
            });

    private static string RequiredEnv(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ?
            value :
            throw new InvalidOperationException($"Missing required environment variable {name}");

    private static async Task WaitForOperationAsync(
        TemporalCloudOperationsClient client,
        AsyncOperation? initialOperation)
    {
        var operationId = initialOperation?.Id;
        if (string.IsNullOrEmpty(operationId))
        {
            throw new InvalidOperationException("Cloud operation response did not include an ID");
        }

        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var response = await client.CloudService.GetAsyncOperationAsync(
                new() { AsyncOperationId = operationId },
                RetryRpcOptions);
            var operation = response.AsyncOperation ??
                throw new InvalidOperationException($"Cloud operation {operationId} could not be read");
            if (operation.State == AsyncOperation.Types.State.Fulfilled)
            {
                return;
            }
            if (operation.State is AsyncOperation.Types.State.Failed or
                AsyncOperation.Types.State.Cancelled or
                AsyncOperation.Types.State.Rejected)
            {
                throw new InvalidOperationException(
                    $"Cloud operation {operationId} {operation.State}: {operation.FailureReason}");
            }

            var remaining = OperationTimeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"Timed out waiting for Cloud operation {operationId}");
            }

            // Honor server guidance when present and avoid aggressive polling when it is absent.
            var delay = operation.CheckDuration?.ToTimeSpan() ?? TimeSpan.FromSeconds(10);
            if (delay < TimeSpan.FromSeconds(1))
            {
                delay = TimeSpan.FromSeconds(1);
            }
            await Task.Delay(delay < remaining ? delay : remaining);
        }
    }
}
