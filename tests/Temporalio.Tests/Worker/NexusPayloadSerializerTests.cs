namespace Temporalio.Tests.Worker;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Api.Common.V1;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Nexus;
using Temporalio.Worker;
using Temporalio.Workflows;
using Xunit;

/// <summary>
/// Server-independent unit tests for Nexus payload decoding and converter failure translation.
/// </summary>
public class NexusPayloadSerializerTests
{
    [Fact]
    public async Task DeserializeAsync_SystemPayload_UsesSystemConverter()
    {
        var dataConverter = DataConverter.Default;
        var request = new SignalWithStartWorkflowRequest(
            workflow: "test-workflow",
            id: "target-workflow-id",
            taskQueue: "target-task-queue",
            signal: "test-signal",
            idReusePolicy: WorkflowIdReusePolicy.AllowDuplicate,
            @namespace: "target-namespace")
        {
            Args = new object?[] { "workflow-input" },
        };
        var payload = new SystemNexusPayloadConverter(
            dataConverter.PayloadConverter, dataConverter.FailureConverter).ToPayload(request);
        Assert.True(SystemNexusPayloads.IsSystemPayload(payload));

        var result = Assert.IsType<SignalWithStartWorkflowRequest>(
            await new NexusPayloadSerializer(dataConverter, "default").DeserializeAsync(
                new(payload.ToByteArray()), typeof(SignalWithStartWorkflowRequest)));

        Assert.Equal("workflow-input", Assert.Single(result.Args!)?.ToString());
    }

    [Fact]
    public async Task DeserializeAsync_SystemPayload_AppliesTransferTypeConverter()
    {
        var transferValue = new SignalWithStartWorkflowExecutionRequest { Namespace = "test-value" };
        Assert.True(new BinaryProtoConverter().TryToPayload(transferValue, out var payload));
        SystemNexusPayloads.MarkSystemPayload(payload!);

        var result = Assert.IsType<TestSystemRequest>(
            await new NexusPayloadSerializer(DataConverter.Default, "default").DeserializeAsync(
                new(payload!.ToByteArray()), typeof(TestSystemRequest)));

        Assert.Equal(new TestSystemRequest("test-value"), result);
    }

    [TemporalTransferTypeConverter(typeof(TestSystemRequestConverter))]
    public sealed record TestSystemRequest(string Value);

    public sealed class TestSystemRequestConverter : ITemporalTransferTypeConverter
    {
        public Type TransferType => typeof(SignalWithStartWorkflowExecutionRequest);

        public object ToTransferType(object? value) =>
            new SignalWithStartWorkflowExecutionRequest { Namespace = ((TestSystemRequest)value!).Value };

        public object FromTransferType(object? transferType) =>
            new TestSystemRequest(((SignalWithStartWorkflowExecutionRequest)transferType!).Namespace);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeserializeAsync_UnknownSystemPayload_BecomesRetryableInternal(bool withCodec)
    {
        var codec = new CountingPayloadCodec();
        var dataConverter = withCodec ?
            DataConverter.Default with { PayloadCodec = codec } :
            DataConverter.Default;
        var payload = DataConverter.Default.PayloadConverter.ToPayload("ignored");
        payload.Metadata["messageType"] = ByteString.CopyFromUtf8(
            "temporal.api.workflowservice.v1.UnknownRequest");
        SystemNexusPayloads.MarkSystemPayload(payload);

        var exc = await Assert.ThrowsAsync<HandlerException>(() =>
            new NexusPayloadSerializer(dataConverter, "default").DeserializeAsync(
                new(payload.ToByteArray()), typeof(string)));

        Assert.Equal(HandlerErrorType.Internal, exc.ErrorType);
        Assert.Equal(HandlerErrorRetryBehavior.Retryable, exc.ErrorRetryBehavior);
        Assert.Equal(
            "Unrecognized System Nexus envelope message type: " +
            "temporal.api.workflowservice.v1.UnknownRequest",
            exc.Message);
        Assert.Equal(0, codec.DecodeCount);
    }

    [Fact]
    public async Task DeserializeAsync_SystemPayloadWithCodec_DecodesNestedPayloads()
    {
        var codec = new ReplacingPayloadCodec();
        var dataConverter = DataConverter.Default with { PayloadCodec = codec };
        var request = new SignalWithStartWorkflowRequest(
            workflow: "test-workflow",
            id: "target-workflow-id",
            taskQueue: "target-task-queue",
            signal: "test-signal",
            idReusePolicy: WorkflowIdReusePolicy.AllowDuplicate,
            @namespace: "target-namespace")
        {
            Args = new object?[] { "workflow-input" },
        };
        var payload = new SystemNexusPayloadConverter(
            dataConverter.PayloadConverter, dataConverter.FailureConverter).ToPayload(request);

        var result = Assert.IsType<SignalWithStartWorkflowRequest>(
            await new NexusPayloadSerializer(dataConverter, "default").DeserializeAsync(
                new(payload.ToByteArray()), typeof(SignalWithStartWorkflowRequest)));

        Assert.Equal(1, codec.DecodeCount);
        Assert.Equal(0, codec.EncodeCount);
        Assert.Equal("decoded-input", Assert.Single(result.Args!)?.ToString());
    }

    [Fact]
    public async Task DeserializeAsync_SystemPayload_UsesDataConverterOnlyForNestedPayloads()
    {
        var request = new SignalWithStartWorkflowRequest(
            workflow: "test-workflow",
            id: "target-workflow-id",
            taskQueue: "target-task-queue",
            signal: "test-signal",
            idReusePolicy: WorkflowIdReusePolicy.AllowDuplicate,
            @namespace: "target-namespace")
        {
            Args = new object?[] { "workflow-input" },
        };
        var payload = new SystemNexusPayloadConverter(
            DataConverter.Default.PayloadConverter,
            DataConverter.Default.FailureConverter).ToPayload(request);
        var converter = new ReplacingPayloadConverter();
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadConverter = converter,
            },
            "default");

        var result = Assert.IsType<SignalWithStartWorkflowRequest>(
            await serializer.DeserializeAsync(
                new(payload.ToByteArray()), typeof(SignalWithStartWorkflowRequest)));

        Assert.Equal("converted-workflow-input", Assert.Single(result.Args!));
        Assert.Equal(1, converter.DecodeCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeserializeAsync_CompletionSource_SelectsContextForEachField(bool includeSource, bool fail)
    {
        var handlerContext = new OperationStartContext(
            Service: "notification",
            Operation: "on-complete",
            CancellationToken: CancellationToken.None,
            RequestId: "notification-task");
        NexusOperationExecutionContext.AsyncLocalCurrent.Value = new(
            handlerContext,
            new("caller-ns", "tq", string.Empty, handlerContext.Service, handlerContext.Operation, handlerContext.RequestId),
            NullLogger.Instance,
            new(() => throw new InvalidOperationException("No metrics expected in this test")),
            temporalClient: null);
        try
        {
            var observed = new List<(string, string)>();
            var dataConverter = DataConverter.Default with
            {
                PayloadConverter = new ContextRecordingPayloadConverter(observed, null),
                PayloadCodec = new ContextCheckingPayloadCodec(observed, null),
            };
            var wire = new Api.NotificationService.V1.OnCompleteRequest
            {
                SourceContext = ContextCheckingPayloadCodec.PayloadWithContext("tracking ID", "notification/on-complete"),
            };
            var outcomeContext = includeSource ? "reports/export" : "notification/on-complete";
            if (fail)
            {
                wire.Failure = new()
                {
                    Message = "export failed",
                    ApplicationFailureInfo = new()
                    {
                        Details = new()
                        {
                            Payloads_ = { ContextCheckingPayloadCodec.PayloadWithContext("failure detail", outcomeContext) },
                        },
                    },
                };
            }
            else
            {
                wire.Success = ContextCheckingPayloadCodec.PayloadWithContext("report URL", outcomeContext);
            }
            if (includeSource)
            {
                wire.Source = new()
                {
                    Nexus = new() { Endpoint = "reports-e", Service = "reports", Operation = "export", OperationId = "op-123" },
                };
            }
            Assert.True(new BinaryProtoConverter().TryToPayload(wire, out var payload));
            SystemNexusPayloads.MarkSystemPayload(payload!);
            var model = typeof(Temporalio.Nexus.Notifications.OnCompleteRequest<string, string>);
            var serializer = new NexusPayloadSerializer(dataConverter, "caller-ns", new[] { ("notification", "on-complete") });
            if (!includeSource)
            {
                var error = await Assert.ThrowsAsync<HandlerException>(
                    () => serializer.DeserializeAsync(new(payload!.ToByteArray()), model));
                Assert.Equal(HandlerErrorType.BadRequest, error.ErrorType);
                Assert.Equal(HandlerErrorRetryBehavior.NonRetryable, error.ErrorRetryBehavior);
                serializer = new NexusPayloadSerializer(dataConverter, "caller-ns");
            }

            var result = Assert.IsType<Temporalio.Nexus.Notifications.OnCompleteRequest<string, string>>(
                await serializer.DeserializeAsync(new(payload!.ToByteArray()), model));
            Assert.Equal("tracking ID", result.SourceContext);
            if (fail)
            {
                var failure = Assert.IsType<Temporalio.Nexus.Notifications.OnCompleteRequestResult<string>.Failure>(result.Result);
                Assert.Equal("failure detail", Assert.IsType<ApplicationFailureException>(failure.Value).Details.ElementAt<string>(0));
                Assert.Contains(("failure detail", outcomeContext), observed);
            }
            else
            {
                Assert.Equal("report URL", Assert.IsType<Temporalio.Nexus.Notifications.OnCompleteRequestResult<string>.Success>(result.Result).Value);
                Assert.Contains(("report URL", outcomeContext), observed);
            }
            Assert.Contains(("tracking ID", "notification/on-complete"), observed);
        }
        finally
        {
            NexusOperationExecutionContext.AsyncLocalCurrent.Value = null;
        }
    }

    private sealed class ContextCheckingPayloadCodec(
        List<(string, string)> observed,
        ISerializationContext.Nexus? context) : IPayloadCodec, IWithSerializationContext<IPayloadCodec>
    {
        public static Payload PayloadWithContext(string value, string context)
        {
            var payload = DataConverter.Default.PayloadConverter.ToPayload(value);
            payload.Metadata["test-context"] = ByteString.CopyFromUtf8(context);
            return payload;
        }

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(IReadOnlyCollection<Payload> payloads) =>
            Task.FromResult(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(IReadOnlyCollection<Payload> payloads)
        {
            foreach (var payload in payloads)
            {
                if (payload.Metadata.TryGetValue("test-context", out var expected))
                {
                    var actual = $"{context?.Service}/{context?.Operation}";
                    Assert.Equal(expected.ToStringUtf8(), actual);
                    observed.Add((Assert.IsType<string>(DataConverter.Default.PayloadConverter.ToValue(payload, typeof(string))), actual));
                }
            }
            return Task.FromResult(payloads);
        }

        public IPayloadCodec WithSerializationContext(ISerializationContext serializationContext) =>
            new ContextCheckingPayloadCodec(observed, serializationContext as ISerializationContext.Nexus);
    }

    private sealed class ContextRecordingPayloadConverter(
        List<(string, string)> observed,
        ISerializationContext.Nexus? context) : IPayloadConverter, IWithSerializationContext<IPayloadConverter>
    {
        public Payload ToPayload(object? value) => DataConverter.Default.PayloadConverter.ToPayload(value);

        public object? ToValue(Payload payload, Type type)
        {
            var value = DataConverter.Default.PayloadConverter.ToValue(payload, type);
            if (value is string text && context != null)
            {
                observed.Add((text, $"{context.Service}/{context.Operation}"));
            }
            return value;
        }

        public IPayloadConverter WithSerializationContext(ISerializationContext serializationContext) =>
            new ContextRecordingPayloadConverter(observed, serializationContext as ISerializationContext.Nexus);
    }

    private class ReplacingPayloadConverter : IPayloadConverter
    {
        private readonly IPayloadConverter inner = DataConverter.Default.PayloadConverter;

        public int DecodeCount { get; private set; }

        public Payload ToPayload(object? value) => inner.ToPayload(value);

        public object? ToValue(Payload payload, Type type)
        {
            Assert.False(SystemNexusPayloads.IsSystemPayload(payload));
            Assert.Equal(typeof(object), type);
            DecodeCount++;
            return $"converted-{inner.ToValue(payload, type)}";
        }
    }

    private class ReplacingPayloadCodec : IPayloadCodec
    {
        public int DecodeCount { get; private set; }

        public int EncodeCount { get; private set; }

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(
            IReadOnlyCollection<Payload> payloads)
        {
            EncodeCount++;
            return Task.FromResult(payloads);
        }

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(
            IReadOnlyCollection<Payload> payloads)
        {
            Assert.All(payloads, payload =>
                Assert.False(SystemNexusPayloads.IsSystemPayload(payload)));
            DecodeCount++;
            return Task.FromResult<IReadOnlyCollection<Payload>>(new[]
            {
                DataConverter.Default.PayloadConverter.ToPayload("decoded-input"),
            });
        }
    }

    private class CountingPayloadCodec : IPayloadCodec
    {
        public int DecodeCount { get; private set; }

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(
            IReadOnlyCollection<Payload> payloads) => Task.FromResult(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(
            IReadOnlyCollection<Payload> payloads)
        {
            DecodeCount++;
            return Task.FromResult(payloads);
        }
    }

    [Fact]
    public async Task DeserializeAsync_UnmarkedPayload_UsesUserConverter()
    {
        var payload = DataConverter.Default.PayloadConverter.ToPayload("ordinary-input");
        Assert.False(SystemNexusPayloads.IsSystemPayload(payload));

        var result = await new NexusPayloadSerializer(DataConverter.Default, "default").DeserializeAsync(
            new(payload.ToByteArray()), typeof(string));

        Assert.Equal("ordinary-input", result);
    }

    [Fact]
    public async Task DeserializeAsync_ConverterPayloadValidationFailure_BecomesBadRequest()
    {
        var cause = PayloadValidationError.CreateException(new { Reason = "invalid input" });
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadConverter = new ThrowingPayloadConverter(cause),
            },
            "default");
        var content = await CreateContentAsync("some-input");

        var exc = await Assert.ThrowsAsync<HandlerException>(
            () => serializer.DeserializeAsync(content, typeof(string)));
        Assert.Equal(HandlerErrorType.BadRequest, exc.ErrorType);
        Assert.Equal(HandlerErrorRetryBehavior.NonRetryable, exc.ErrorRetryBehavior);
        // A validation failure gets its own message, distinct from the generic decode failure
        Assert.Equal("Invalid operation input", exc.Message);
        Assert.Same(cause, exc.InnerException);
        var inner = Assert.IsType<ApplicationFailureException>(exc.InnerException);
        Assert.Equal("Payload validation failed", inner.Message);
        Assert.Equal("PayloadValidationError", inner.ErrorType);
        Assert.True(inner.NonRetryable);
    }

    [Fact]
    public async Task DeserializeAsync_CodecPayloadValidationFailure_BecomesBadRequest()
    {
        var cause = PayloadValidationError.CreateException(new { Reason = "invalid input" });
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadCodec = new ThrowingPayloadCodec(cause),
            },
            "default");
        var content = await CreateContentAsync("some-input");

        var exc = await Assert.ThrowsAsync<HandlerException>(
            () => serializer.DeserializeAsync(content, typeof(string)));
        Assert.Equal(HandlerErrorType.BadRequest, exc.ErrorType);
        Assert.Equal(HandlerErrorRetryBehavior.NonRetryable, exc.ErrorRetryBehavior);
        // A validation failure gets its own message, distinct from the generic decode failure
        Assert.Equal("Invalid operation input", exc.Message);
        Assert.Same(cause, exc.InnerException);
        var inner = Assert.IsType<ApplicationFailureException>(exc.InnerException);
        Assert.Equal("Payload validation failed", inner.Message);
        Assert.Equal("PayloadValidationError", inner.ErrorType);
        Assert.True(inner.NonRetryable);
    }

    [Fact]
    public async Task DeserializeAsync_ConverterOtherFailure_KeepsGenericDecodeMessage()
    {
        var cause = new InvalidOperationException("Simulated converter failure");
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadConverter = new ThrowingPayloadConverter(cause),
            },
            "default");
        var content = await CreateContentAsync("some-input");

        var exc = await Assert.ThrowsAsync<HandlerException>(
            () => serializer.DeserializeAsync(content, typeof(string)));
        Assert.Equal(HandlerErrorType.BadRequest, exc.ErrorType);
        Assert.Equal(HandlerErrorRetryBehavior.NonRetryable, exc.ErrorRetryBehavior);
        Assert.Equal("Payload converter failed to decode Nexus operation input", exc.Message);
        Assert.Same(cause, exc.InnerException);
    }

    [Fact]
    public async Task DeserializeAsync_CodecOtherFailure_KeepsGenericDecodeMessage()
    {
        var cause = new InvalidOperationException("Simulated codec failure");
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadCodec = new ThrowingPayloadCodec(cause),
            },
            "default");
        var content = await CreateContentAsync("some-input");

        var exc = await Assert.ThrowsAsync<HandlerException>(
            () => serializer.DeserializeAsync(content, typeof(string)));
        Assert.Equal(HandlerErrorType.Internal, exc.ErrorType);
        Assert.Equal("Payload codec failed to decode Nexus operation input", exc.Message);
        Assert.Same(cause, exc.InnerException);
    }

    // Only a non-retryable failure with the exact reserved error type is a bad request, everything
    // else is passed through untouched for the regular error handling path to convert.
    [Theory]
    [InlineData(false, "PayloadValidationError")]
    [InlineData(true, "SomeOtherError")]
    [InlineData(false, "SomeOtherError")]
    [InlineData(true, null)]
    public async Task DeserializeAsync_ConverterOtherApplicationFailure_IsPassedThrough(
        bool nonRetryable, string? errorType)
    {
        var cause = new ApplicationFailureException(
            "Intentional failure", errorType: errorType, nonRetryable: nonRetryable);
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadConverter = new ThrowingPayloadConverter(cause),
            },
            "default");
        var content = await CreateContentAsync("some-input");

        var exc = await Assert.ThrowsAsync<ApplicationFailureException>(
            () => serializer.DeserializeAsync(content, typeof(string)));
        Assert.Same(cause, exc);
    }

    [Theory]
    [InlineData(false, "PayloadValidationError")]
    [InlineData(true, "SomeOtherError")]
    [InlineData(false, "SomeOtherError")]
    [InlineData(true, null)]
    public async Task DeserializeAsync_CodecOtherApplicationFailure_IsPassedThrough(
        bool nonRetryable, string? errorType)
    {
        var cause = new ApplicationFailureException(
            "Intentional failure", errorType: errorType, nonRetryable: nonRetryable);
        var serializer = new NexusPayloadSerializer(
            DataConverter.Default with
            {
                PayloadCodec = new ThrowingPayloadCodec(cause),
            },
            "default");
        var content = await CreateContentAsync("some-input");

        var exc = await Assert.ThrowsAsync<ApplicationFailureException>(
            () => serializer.DeserializeAsync(content, typeof(string)));
        Assert.Same(cause, exc);
    }

    private static async Task<ISerializer.Content> CreateContentAsync(string value)
    {
        var payload = await DataConverter.Default.ToPayloadAsync(value);
        return new(payload.ToByteArray());
    }

    private class ThrowingPayloadConverter : IPayloadConverter
    {
        private readonly IPayloadConverter inner = DataConverter.Default.PayloadConverter;
        private readonly Exception exception;

        public ThrowingPayloadConverter(Exception exception) => this.exception = exception;

        public Payload ToPayload(object? value) => inner.ToPayload(value);

        public object? ToValue(Payload payload, Type type) => throw exception;
    }

    private class ThrowingPayloadCodec : IPayloadCodec
    {
        private readonly Exception exception;

        public ThrowingPayloadCodec(Exception exception) => this.exception = exception;

        public Task<IReadOnlyCollection<Payload>> EncodeAsync(
            IReadOnlyCollection<Payload> payloads) => Task.FromResult(payloads);

        public Task<IReadOnlyCollection<Payload>> DecodeAsync(
            IReadOnlyCollection<Payload> payloads) => throw exception;
    }
}
