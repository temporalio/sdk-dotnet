using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Temporalio.Api.Common.V1;
using Temporalio.Common;

namespace Temporalio.Converters
{
    /// <summary>
    /// Payload cache that records hit, miss, and rejection metrics for another cache.
    /// </summary>
    internal sealed class MetricsPayloadCache : IPayloadCache
    {
        private static readonly Dictionary<string, object> DeclinedTags =
            new() { { "reason", "declined" } };

        private static readonly Dictionary<string, object> ErrorTags =
            new() { { "reason", "error" } };

        private readonly IPayloadCache cache;
        private readonly Lazy<Counters> counters;

        /// <summary>
        /// Initializes a new instance of the <see cref="MetricsPayloadCache"/> class.
        /// </summary>
        /// <param name="cache">Cache to record metrics for.</param>
        /// <param name="runtime">
        /// Runtime whose meter and metric prefix the counters use. Not read until the cache is
        /// first used.
        /// </param>
        /// <param name="tags">Tags for every counter.</param>
        public MetricsPayloadCache(
            IPayloadCache cache,
            Lazy<Bridge.Runtime> runtime,
            IEnumerable<KeyValuePair<string, object>> tags)
        {
            this.cache = cache;
            counters = new(() => new Counters(
                MetricMeterBridge.LazyFromRuntime(runtime.Value).Value.WithTags(tags),
                runtime.Value.MetricPrefix));
        }

        /// <inheritdoc />
        public async Task<Payload?> GetAsync(string key, CancellationToken cancellationToken)
        {
            Payload? payload;
            try
            {
                payload = await cache.GetAsync(key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (
                !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                counters.Value.LookupMiss.Add(1);
                throw;
            }
            if (payload is not null)
            {
                counters.Value.LookupHit.Add(1);
                counters.Value.LookupHitBytes.Add(payload.CalculateSize());
            }
            else
            {
                counters.Value.LookupMiss.Add(1);
            }
            return payload;
        }

        /// <inheritdoc />
        public async Task<bool> SetAsync(
            string key, Payload payload, CancellationToken cancellationToken)
        {
            bool accepted;
            try
            {
                accepted = await cache.SetAsync(key, payload, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (
                !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                counters.Value.Rejection.Add(1, ErrorTags);
                throw;
            }
            if (!accepted)
            {
                counters.Value.Rejection.Add(1, DeclinedTags);
            }
            return accepted;
        }

        private sealed class Counters
        {
            public Counters(MetricMeter meter, string prefix)
            {
                LookupHit = meter.CreateCounter<long>(
                    prefix + "payload_cache_lookup_hit",
                    description: "Payload cache lookups that returned a payload");
                LookupHitBytes = meter.CreateCounter<long>(
                    prefix + "payload_cache_lookup_hit_bytes",
                    "By",
                    "Total payload bytes returned by cache lookups");
                LookupMiss = meter.CreateCounter<long>(
                    prefix + "payload_cache_lookup_miss",
                    description: "Payload cache lookups that returned no payload or failed");
                Rejection = meter.CreateCounter<long>(
                    prefix + "payload_cache_rejection",
                    description: "Payloads the cache declined to store, tagged by reason");
            }

            public MetricCounter<long> LookupHit { get; }

            public MetricCounter<long> LookupHitBytes { get; }

            public MetricCounter<long> LookupMiss { get; }

            public MetricCounter<long> Rejection { get; }
        }
    }
}
