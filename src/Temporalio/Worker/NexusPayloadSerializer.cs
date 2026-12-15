using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Google.Protobuf;
using NexusRpc;
using NexusRpc.Handlers;
using Temporalio.Api.Common.V1;
using Temporalio.Api.NotificationService.V1;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Nexus;
using Temporalio.Nexus.SystemNexus;

namespace Temporalio.Worker
{
    /// <summary>
    /// Nexus serializer that delegates to Temporal data converter.
    /// </summary>
    internal class NexusPayloadSerializer : ISerializer
    {
        private readonly DataConverter dataConverter;
        private readonly string @namespace;
        private readonly ICollection<(string Service, string Operation)> completionSourceOperations;

        /// <summary>
        /// Initializes a new instance of the <see cref="NexusPayloadSerializer"/> class.
        /// </summary>
        /// <param name="dataConverter">Temporal data converter.</param>
        /// <param name="namespace">Namespace of the worker storing serialized results.</param>
        /// <param name="completionSourceOperations">Source-aware callback operations.</param>
        public NexusPayloadSerializer(
            DataConverter dataConverter,
            string @namespace,
            ICollection<(string Service, string Operation)>? completionSourceOperations = null)
        {
            this.dataConverter = dataConverter;
            this.@namespace = @namespace;
            this.completionSourceOperations =
                completionSourceOperations ?? Array.Empty<(string Service, string Operation)>();
        }

        /// <inheritdoc/>
        public async Task<ISerializer.Content> SerializeAsync(object? value)
        {
            // Treat NoValue as null
            if (value is NoValue)
            {
                value = null;
            }
            var converter = CreateContextualDataConverter();
            var payload = await converter.ToPayloadAsync(
                value, ExternalStorageContext.For(converter, @namespace, target: null))
                .ConfigureAwait(false);
            return new(payload.ToByteArray());
        }

        /// <inheritdoc/>
        public async Task<object?> DeserializeAsync(ISerializer.Content content, Type type)
        {
            // As a special case, if type is NoValue, we need it to be NoValue? so it can/should be
            // serialized to null. Other SDKs treat void/absent Nexus return/param as null, but our
            // .NET "unit" type is a struct that cannot support this natively, so we change the type
            // just for the deserializer to support it, but we will ignore the result anyways later
            // in this method.
            var contextualDataConverter = CreateContextualDataConverter();
            var noValueType = type == typeof(NoValue);
            if (noValueType)
            {
                type = typeof(NoValue?);
            }

            var payload = Payload.Parser.ParseFrom(content.Data);
            var isSystemPayload = SystemNexusPayloads.IsSystemPayload(payload);

            if (isSystemPayload &&
                !PayloadVisitors.TryGetEnvelopeWalk(payload, out var messageType, out _))
            {
                throw new HandlerException(
                    HandlerErrorType.Internal,
                    $"Unrecognized System Nexus envelope message type: {messageType}",
                    errorRetryBehavior: HandlerErrorRetryBehavior.Retryable);
            }

            var callbackContext = NexusOperationExecutionContext.AsyncLocalCurrent.Value?.SerializationContext;
            var notification =
                UsesCompletionSource(completionSourceOperations, callbackContext) ?
                    ReadCompletionNotification(payload) : null;
            var outcomeConverter = notification != null
                ? dataConverter.WithSerializationContext(CompletionOutcomeContext(notification))
                : null;

            // Decode with payload codec if configured. Codec failures are treated as
            // retryable INTERNAL errors since they are typically transient (e.g. a remote
            // decryption service is temporarily down). Application failures and handler
            // exceptions are passed through untouched so users can control the resulting
            // Nexus error, except non-retryable payload validation failures which report
            // invalid input and therefore become non-retryable BAD_REQUEST errors.
            if (contextualDataConverter.PayloadCodec != null || outcomeConverter?.PayloadCodec != null)
            {
                try
                {
                    if (notification != null)
                    {
                        if (outcomeConverter?.PayloadCodec is { } outcomeCodec)
                        {
                            if (notification.Success != null)
                            {
                                await PayloadCodecHelper.DecodeAsync(outcomeCodec, notification.Success).ConfigureAwait(false);
                            }
                            else if (notification.Failure != null)
                            {
                                await PayloadCodecHelper.DecodeAsync(outcomeCodec, notification.Failure).ConfigureAwait(false);
                            }
                        }
                        if (notification.SourceContext != null &&
                            contextualDataConverter.PayloadCodec is { } callbackCodec)
                        {
                            await PayloadCodecHelper.DecodeAsync(callbackCodec, notification.SourceContext).ConfigureAwait(false);
                        }
                        payload.Data = notification.ToByteString();
                    }
                    else if (contextualDataConverter.PayloadCodec is { } codec)
                    {
                        await PayloadCodecHelper.DecodeAsync(codec, payload).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (PayloadValidationError.IsException(e))
                {
                    throw new HandlerException(
                        HandlerErrorType.BadRequest,
                        "Invalid operation input",
                        e,
                        HandlerErrorRetryBehavior.NonRetryable);
                }
                catch (Exception e) when (
                    e is not ApplicationFailureException && e is not HandlerException)
                {
                    throw new HandlerException(
                        HandlerErrorType.Internal,
                        "Payload codec failed to decode Nexus operation input",
                        e);
                }
            }

            // Convert with payload converter. Converter failures are non-retryable
            // BAD_REQUEST errors since the payload data doesn't match the expected type/format
            // and retrying with the same input will never succeed. Application failures and
            // handler exceptions are passed through untouched so users can control the
            // resulting Nexus error, except non-retryable payload validation failures which
            // report invalid input and therefore become non-retryable BAD_REQUEST errors.
            object? result;
            try
            {
                var payloadConverter = isSystemPayload ?
                    new SystemNexusPayloadConverter(
                        contextualDataConverter.PayloadConverter,
                        contextualDataConverter.FailureConverter) :
                    contextualDataConverter.PayloadConverter;
                if (notification != null && outcomeConverter != null &&
                    TemporalTransferTypePayloadConverter.GetConverter(type) is { } transfer &&
                    transfer.TransferType == typeof(OnCompleteRequest))
                {
                    using var converterContext = SystemNexusConverterContext.Push(
                        new CallbackPayloadConverter(
                            outcomeConverter.PayloadConverter,
                            contextualDataConverter.PayloadConverter,
                            notification.SourceContext),
                        outcomeConverter.FailureConverter);
                    result = transfer.FromTransferType(notification);
                }
                else
                {
                    result = payloadConverter.ToValue(payload, type);
                }
            }
            catch (Exception e) when (PayloadValidationError.IsException(e))
            {
                throw new HandlerException(
                    HandlerErrorType.BadRequest,
                    "Invalid operation input",
                    e,
                    HandlerErrorRetryBehavior.NonRetryable);
            }
            catch (Exception e) when (
                e is not ApplicationFailureException && e is not HandlerException)
            {
                throw new HandlerException(
                    HandlerErrorType.BadRequest,
                    "Payload converter failed to decode Nexus operation input",
                    e,
                    HandlerErrorRetryBehavior.NonRetryable);
            }

            // Ignore result if type is NoValue. We choose to still go through the data converter
            // machinations (it will be for null value) in case user has expectations of _all_
            // inputs/outputs going through there even if null (e.g. to check encryption w/ key).
            if (noValueType)
            {
                return default(NoValue);
            }
            return result;
        }

        /// <summary>Checks whether this callback operation opts in to source-aware decoding.</summary>
        /// <param name="operations">The operations that opt in.</param>
        /// <param name="context">The receiving operation context.</param>
        /// <returns>Whether the callback uses the original context for its outcome.</returns>
        internal static bool UsesCompletionSource(
            ICollection<(string Service, string Operation)> operations,
            ISerializationContext.Nexus? context) =>
            context is { Endpoint: "" } && operations.Contains((context.Service, context.Operation));

        /// <summary>Reads a completion notification from a System Nexus envelope.</summary>
        /// <param name="payload">The Nexus task input.</param>
        /// <returns>The notification, if this envelope carries one.</returns>
        internal static OnCompleteRequest? ReadCompletionNotification(Payload? payload)
        {
            if (payload == null || !SystemNexusPayloads.IsSystemPayload(payload) ||
                !payload.Metadata.TryGetValue("messageType", out var messageType) ||
                messageType.ToStringUtf8() != OnCompleteRequest.Descriptor.FullName)
            {
                return null;
            }
            try
            {
                return OnCompleteRequest.Parser.ParseFrom(payload.Data);
            }
            catch (InvalidProtocolBufferException err)
            {
                throw new HandlerException(
                    HandlerErrorType.BadRequest,
                    "Invalid Nexus completion notification",
                    err,
                    HandlerErrorRetryBehavior.NonRetryable);
            }
        }

        /// <summary>Gets the context of the operation whose outcome was delivered.</summary>
        /// <param name="notification">The completion notification.</param>
        /// <returns>The original Nexus operation's context.</returns>
        internal static ISerializationContext.Nexus CompletionOutcomeContext(OnCompleteRequest notification)
        {
            var source = notification.Source?.Nexus;
            if (source == null || source.Endpoint.Length == 0 ||
                source.Service.Length == 0 || source.Operation.Length == 0)
            {
                throw new HandlerException(
                    HandlerErrorType.BadRequest,
                    "Worker callback requires the original Nexus endpoint, service and operation",
                    errorRetryBehavior: HandlerErrorRetryBehavior.NonRetryable);
            }
            return new(source.Endpoint, source.Service, source.Operation);
        }

        /// <summary>
        /// Creates a data converter scoped to the operation currently being handled.
        /// </summary>
        /// <remarks>
        /// A single serializer is shared by every operation the worker handles, so the context is
        /// resolved per call from the task being handled rather than captured once. Falls back to
        /// the uncontextualized converter when there is no Nexus operation in scope, which is the
        /// case when this serializer is used directly rather than by the worker.
        /// </remarks>
        private DataConverter CreateContextualDataConverter() =>
            Temporalio.Nexus.NexusOperationExecutionContext.AsyncLocalCurrent.Value is { } ctx ?
                dataConverter.WithSerializationContext(ctx.SerializationContext) : dataConverter;

        private sealed record CallbackPayloadConverter(
            IPayloadConverter Outcome, IPayloadConverter Callback, Payload? Tracking) : IPayloadConverter
        {
            public Payload ToPayload(object? value) => Outcome.ToPayload(value);

            public object? ToValue(Payload payload, Type type) =>
                (ReferenceEquals(payload, Tracking) ? Callback : Outcome).ToValue(payload, type);
        }
    }
}
