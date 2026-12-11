namespace Temporalio.Converters
{
    /// <summary>
    /// Data converter which combines a payload converter, a failure converter, and a payload codec.
    /// </summary>
    /// <param name="PayloadConverter">Payload converter.</param>
    /// <param name="FailureConverter">Failure converter.</param>
    /// <param name="PayloadCodec">Optional payload codec.</param>
    public record DataConverter(
        IPayloadConverter PayloadConverter,
        IFailureConverter FailureConverter,
        IPayloadCodec? PayloadCodec = null)
    : IWithSerializationContext<DataConverter>
    {
        /// <summary>
        /// Gets default data converter instance.
        /// </summary>
        public static DataConverter Default { get; } =
            new(new DefaultPayloadConverter(), new DefaultFailureConverter());

        /// <summary>
        /// Gets the external storage configuration. When set, payloads at or above its size threshold
        /// are offloaded to a storage driver and replaced on the wire by a reference. The reference
        /// is encoded with <see cref="PayloadCodec" />, like any other payload.
        /// </summary>
        /// <remarks>
        /// WARNING: This API is experimental and may change in the future.
        /// </remarks>
        public ExternalStorage? ExternalStorage { get; init; }

        /// <summary>
        /// Gets the payload cache and the namespace its keys are built for, or null to not cache.
        /// External Storage is currently the only user of the cache.
        /// </summary>
        internal NamespacedPayloadCache? PayloadCache { get; init; }

        /// <summary>
        /// Get this converter with the given payload cache.
        /// </summary>
        /// <param name="cache">Payload cache, or null to not cache.</param>
        /// <returns>This converter if it already has the cache, otherwise a copy with it.</returns>
        internal DataConverter WithPayloadCache(NamespacedPayloadCache? cache) =>
            ReferenceEquals(PayloadCache, cache) ? this : this with { PayloadCache = cache };

        /// <inheritdoc/>
        public virtual DataConverter WithSerializationContext(ISerializationContext context)
        {
            var payloadConverter = PayloadConverter is IWithSerializationContext<IPayloadConverter> p ?
                p.WithSerializationContext(context) : PayloadConverter;
            var failureConverter = FailureConverter is IWithSerializationContext<IFailureConverter> f ?
                f.WithSerializationContext(context) : FailureConverter;
            var payloadCodec = PayloadCodec is IWithSerializationContext<IPayloadCodec> pc ?
                pc.WithSerializationContext(context) : PayloadCodec;

            // Only create if the objects weren't the same as before. There is no benefit to using
            // whether the interface is implemented as the check since the default payload converter
            // implements the interface but returns "this" in most cases. The benefit of preventing
            // the instantiation is probably negligible, but harmless and actually helps in
            // AsyncActivityHandle.
            if (ReferenceEquals(payloadConverter, PayloadConverter) &&
                ReferenceEquals(failureConverter, FailureConverter) &&
                ReferenceEquals(payloadCodec, PayloadCodec))
            {
                return this;
            }

            // Must be `with` rather than a new instance so additive members such as ExternalStorage
            // are carried onto the context-scoped converter.
            return this with
            {
                PayloadConverter = payloadConverter,
                FailureConverter = failureConverter,
                PayloadCodec = payloadCodec,
            };
        }
    }
}
