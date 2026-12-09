using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Temporalio.Api.Common.V1;
using Temporalio.Exceptions;
using Temporalio.Worker;

namespace Temporalio.Converters
{
    /// <summary>
    /// Stores large payloads in a storage driver and fetches them back. These take the payloads of
    /// one field; walking a whole message and applying them to each field is the caller's.
    /// </summary>
    /// <remarks>
    /// References are stored and read in plain form, so a reference's claim data is written to
    /// history unencrypted. The payload codec is not applied to references, and the configured
    /// concurrency limits are not enforced.
    /// </remarks>
    internal sealed class ExternalStorageRunner : IExternalStorageRunner
    {
        private readonly ExternalStorage storage;
        private readonly string? @namespace;
        private readonly IStorageDriverLimiter<Payload> storeLimiter;
        private readonly IStorageDriverLimiter<StorageDriverClaim> retrieveLimiter;
        private readonly NamespacedPayloadCache? payloadCache;

        /// <summary>
        /// Initializes a new instance of the <see cref="ExternalStorageRunner"/> class.
        /// </summary>
        /// <param name="storage">Configured drivers, selector, and size threshold.</param>
        /// <param name="namespace">
        /// Namespace of the client or worker storing through this runner, or null when not known.
        /// </param>
        /// <param name="storeLimiter">Limiter the store contexts carry for drivers to use.</param>
        /// <param name="retrieveLimiter">
        /// Limiter the retrieve contexts carry for drivers to use.
        /// </param>
        /// <param name="payloadCache">
        /// Cache for stored and retrieved payloads, or null to not cache.
        /// </param>
        public ExternalStorageRunner(
            ExternalStorage storage,
            string? @namespace,
            IStorageDriverLimiter<Payload> storeLimiter,
            IStorageDriverLimiter<StorageDriverClaim> retrieveLimiter,
            NamespacedPayloadCache? payloadCache)
        {
            this.storage = storage;
            this.@namespace = @namespace;
            this.storeLimiter = storeLimiter;
            this.retrieveLimiter = retrieveLimiter;
            this.payloadCache = payloadCache;
        }

        /// <inheritdoc />
        public ExternalStorage? Storage => storage;

        /// <summary>
        /// Create a runner for the given configuration, or one that rejects references when it is
        /// null. The concurrency limits are not yet enforced, so a configured runner hands drivers
        /// limiters that run every request immediately.
        /// </summary>
        /// <param name="storage">
        /// Configured drivers, selector, and size threshold, or null when external storage is not
        /// configured.
        /// </param>
        /// <param name="namespace">
        /// Namespace of the client or worker storing through this runner, or null when not known.
        /// </param>
        /// <param name="payloadCache">
        /// Cache for stored and retrieved payloads, or null to not cache.
        /// </param>
        /// <returns>A runner over the given storage, never null.</returns>
        public static IExternalStorageRunner Create(
            ExternalStorage? storage, string? @namespace, NamespacedPayloadCache? payloadCache) =>
            storage is null
                ? UnconfiguredRunner.Instance
                : new ExternalStorageRunner(
                    storage,
                    @namespace,
                    UnboundedStorageDriverLimiter<Payload>.Instance,
                    UnboundedStorageDriverLimiter<StorageDriverClaim>.Instance,
                    payloadCache);

        /// <inheritdoc />
        public Task RetrieveAsync<T>(
            Action<T, PayloadVisitors.WalkEnv, PayloadVisitors.VisitState> walk,
            T message,
            StorageOperationMetricsBuilder? metrics,
            CancellationToken cancellationToken) =>
            PayloadVisitors.VisitAsync(
                message,
                walk,
                new PayloadVisitors.VisitOptions<object?>(
                    async (payload, _, ct) => (await RetrieveAsync(new[] { payload }, metrics, ct)
                        .ConfigureAwait(false)).Single(),
                    (payloads, _, ct) => RetrieveAsync(payloads, metrics, ct))
                {
                    MaxConcurrency = storage.Concurrency.MaxOperationsPerMessage,
                    CancellationToken = cancellationToken,
                });

        /// <inheritdoc />
        public Task StoreAsync<T>(
            Action<T, PayloadVisitors.WalkEnv, PayloadVisitors.VisitState> walk,
            T message,
            IStorageDriverTargetInfo? initialTarget,
            Func<IMessage, IStorageDriverTargetInfo?, IStorageDriverTargetInfo?>? deriveTarget,
            StorageOperationMetricsBuilder? metrics,
            CancellationToken cancellationToken) =>
            PayloadVisitors.VisitAsync(
                message,
                walk,
                new PayloadVisitors.VisitOptions<IStorageDriverTargetInfo?>(
                    async (payload, target, ct) => (await StoreAsync(new[] { payload }, target, metrics, ct)
                        .ConfigureAwait(false)).Single(),
                    (payloads, target, ct) => StoreAsync(payloads, target, metrics, ct))
                {
                    InitialContext = initialTarget,
                    DeriveContext = deriveTarget,
                    MaxConcurrency = storage.Concurrency.MaxOperationsPerMessage,
                    CancellationToken = cancellationToken,
                });

        /// <summary>
        /// Replace every payload at or above the configured size threshold with a reference,
        /// preserving order. Payloads below the threshold, or that the selector declines, are left
        /// as they are.
        /// </summary>
        /// <param name="payloads">Payloads of one field.</param>
        /// <param name="target">
        /// Execution the stored payloads are offloaded on behalf of, carried on the store contexts
        /// handed to drivers. Null when no target is known.
        /// </param>
        /// <param name="metrics">Accumulates what was stored, or null to not measure it.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The payloads with each stored one replaced by a reference.</returns>
        public async Task<IReadOnlyCollection<Payload>> StoreAsync(
            IReadOnlyCollection<Payload> payloads,
            IStorageDriverTargetInfo? target,
            StorageOperationMetricsBuilder? metrics,
            CancellationToken cancellationToken)
        {
            if (payloads.Count == 0)
            {
                return payloads;
            }

            var result = payloads.ToArray();
            var selectContext = new StorageDriverSelectContext { Target = target, Namespace = @namespace };
            var groups = new Dictionary<
                string, (IStorageDriver Driver, List<(int Index, long Size)> Items)>();
            for (var i = 0; i < result.Length; i++)
            {
                var payload = result[i];
                long size = payload.CalculateSize();
                if (size < storage.PayloadSizeThreshold)
                {
                    continue;
                }
                IStorageDriver? driver;
                try
                {
                    driver = storage.DriverSelector(selectContext, payload);
                }
                catch (Exception e)
                {
                    throw new ExternalStorageException("Storage driver selector failed.", e);
                }
                if (driver is null)
                {
                    continue;
                }
                // Checked by reference, so a driver built to look like a registered one is rejected.
                if (!ReferenceEquals(storage.GetDriver(driver.Name), driver))
                {
                    throw new ExternalStorageException(
                        "Storage driver selector returned a driver that is not registered: " +
                        $"'{driver.Name}'.");
                }
                if (!groups.TryGetValue(driver.Name, out var group))
                {
                    group = (driver, new List<(int, long)>());
                    groups[driver.Name] = group;
                }
                group.Items.Add((i, size));
            }

            if (groups.Count == 0)
            {
                return payloads;
            }

            var context = new StorageDriverStoreContext
            {
                Target = target,
                Namespace = @namespace,
                Limiter = storeLimiter,
            };
            await WhenAllCancelOnFailureAsync(
                groups.Values,
                async (group, token) =>
                {
                    var toStore = group.Items.Select(item => result[item.Index]).ToArray();
                    var startTimestamp = Stopwatch.GetTimestamp();
                    IReadOnlyCollection<StorageDriverClaim> claims;
                    try
                    {
                        claims = await group.Driver
                            .StoreAsync(context, toStore, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (
                        e is not ExternalStorageException && !IsExpectedCancellation(e, token))
                    {
                        throw new ExternalStorageException(
                            $"Storage driver '{group.Driver.Name}' failed to store payloads.", e);
                    }
                    var endTimestamp = Stopwatch.GetTimestamp();
                    if (claims.Count != group.Items.Count)
                    {
                        throw new ExternalStorageException(
                            $"Storage driver '{group.Driver.Name}' returned {claims.Count} " +
                            $"claims for {group.Items.Count} payloads.");
                    }
                    foreach (var (item, claim) in group.Items.Zip(claims, (i, c) => (i, c)))
                    {
                        result[item.Index] = ExternalStorageReferences.CreateReferencePayload(
                            group.Driver.Name, claim.ClaimData, item.Size);
                    }
                    if (payloadCache is not null)
                    {
                        await Task.WhenAll(toStore.Zip(claims, (payload, claim) => CacheSetAsync(
                            CacheKey(group.Driver.Name, claim.ClaimData),
                            payload,
                            token))).ConfigureAwait(false);
                    }
                    metrics?.Record(
                        group.Driver.Name,
                        group.Items.Count,
                        group.Items.Sum(item => item.Size),
                        startTimestamp,
                        endTimestamp);
                },
                cancellationToken).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Replace every reference with the payload the driver returns for it, preserving order.
        /// </summary>
        /// <param name="payloads">Payloads of one field.</param>
        /// <param name="metrics">Accumulates what was retrieved, or null to not measure it.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The payloads with each reference replaced by its stored payload.</returns>
        public async Task<IReadOnlyCollection<Payload>> RetrieveAsync(
            IReadOnlyCollection<Payload> payloads,
            StorageOperationMetricsBuilder? metrics,
            CancellationToken cancellationToken)
        {
            if (payloads.Count == 0)
            {
                return payloads;
            }

            var result = payloads.ToArray();
            var groups = new Dictionary<string, List<(int Index, StorageDriverClaim Claim)>>();
            for (var i = 0; i < result.Length; i++)
            {
                if (!ExternalStorageReferences.IsPlainReference(result[i]))
                {
                    continue;
                }
                var reference = ExternalStorageReferences.ParseReference(result[i]);
                if (!groups.TryGetValue(reference.DriverName, out var items))
                {
                    items = new List<(int, StorageDriverClaim)>();
                    groups[reference.DriverName] = items;
                }
                items.Add((i, new StorageDriverClaim(reference.ClaimData.ToDictionary(
                    pair => pair.Key, pair => pair.Value))));
            }

            if (groups.Count == 0)
            {
                return payloads;
            }

            // Resolve every driver first, so an unregistered name fails before any request is made.
            var work = new List<RetrieveGroup>();
            foreach (var group in groups)
            {
                var driver = storage.GetDriver(group.Key) ??
                    throw new InvalidExternalStorageReferenceException(
                        "External storage reference names a driver that is not registered: " +
                        $"'{group.Key}'.",
                        inner: null);
                work.Add(new(driver, group.Value));
            }

            if (payloadCache is not null)
            {
                work = await RetrieveFromCacheAsync(work, result, cancellationToken)
                    .ConfigureAwait(false);
                if (work.Count == 0)
                {
                    return result;
                }
            }

            var context = new StorageDriverRetrieveContext { Limiter = retrieveLimiter };
            await WhenAllCancelOnFailureAsync(
                work,
                async (entry, token) =>
                {
                    var claims = entry.Items.Select(item => item.Claim).ToArray();
                    var startTimestamp = Stopwatch.GetTimestamp();
                    IReadOnlyCollection<Payload> retrieved;
                    try
                    {
                        retrieved = await entry.Driver
                            .RetrieveAsync(context, claims, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (
                        e is not ExternalStorageException && !IsExpectedCancellation(e, token))
                    {
                        throw new ExternalStorageException(
                            $"Storage driver '{entry.Driver.Name}' failed to retrieve payloads.", e);
                    }
                    var endTimestamp = Stopwatch.GetTimestamp();
                    if (retrieved.Count != entry.Items.Count)
                    {
                        throw new ExternalStorageException(
                            $"Storage driver '{entry.Driver.Name}' returned {retrieved.Count} " +
                            $"payloads for {entry.Items.Count} claims.");
                    }
                    long totalSizeBytes = 0;
                    foreach (var (item, payload) in entry.Items.Zip(retrieved, (i, p) => (i, p)))
                    {
                        // Later passes modify payloads in place, which must not reach an instance
                        // the driver may still hold or have returned for another claim.
                        result[item.Index] = payload.Clone();
                        totalSizeBytes += payload.CalculateSize();
                    }
                    if (payloadCache is not null)
                    {
                        await Task.WhenAll(entry.Items.Zip(retrieved, (item, payload) => CacheSetAsync(
                            CacheKey(entry.Driver.Name, item.Claim.ClaimData),
                            payload,
                            token))).ConfigureAwait(false);
                    }
                    metrics?.Record(
                        entry.Driver.Name,
                        entry.Items.Count,
                        totalSizeBytes,
                        startTimestamp,
                        endTimestamp);
                },
                cancellationToken).ConfigureAwait(false);
            return result;
        }

        // A cancellation that matches the token is the caller stopping the work, such as a worker
        // shutting down, and must propagate as cancellation rather than become a storage failure. A
        // driver that raises cancellation for its own reason while the token is not set is a real
        // failure, which is why the source is confirmed rather than assumed from the type alone.
        private static bool IsExpectedCancellation(Exception e, CancellationToken token) =>
            e is OperationCanceledException && token.IsCancellationRequested;

        private static async Task WhenAllCancelOnFailureAsync<T>(
            IEnumerable<T> items,
            Func<T, CancellationToken, Task> run,
            CancellationToken cancellationToken)
        {
            using (var cancelOthers = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken))
            {
                ExceptionDispatchInfo? firstFailure = null;
                var tasks = items.Select(async item =>
                {
                    try
                    {
                        await run(item, cancelOthers.Token).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        if (Interlocked.CompareExchange(
                            ref firstFailure, ExceptionDispatchInfo.Capture(e), null) is null)
                        {
                            cancelOthers.Cancel();
                        }
                        throw;
                    }
                }).ToList();
                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch
                {
                    // Cancelling can finish another task before the one that cancelled it, so the
                    // failure WhenAll surfaces may be that task's response rather than the cause.
                    firstFailure?.Throw();
                    throw;
                }
            }
        }

        /// <summary>
        /// Fill every cached payload into the result and return the work left for the drivers.
        /// </summary>
        /// <param name="work">Claims to retrieve, grouped by driver.</param>
        /// <param name="result">Payloads being retrieved into, by position.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The claims that missed the cache, grouped by driver, without empty groups.</returns>
        private async Task<List<RetrieveGroup>> RetrieveFromCacheAsync(
            List<RetrieveGroup> work, Payload[] result, CancellationToken cancellationToken)
        {
            var lookups = work
                .Select(entry => Task.WhenAll(entry.Items.Select(item => CacheGetAsync(
                    CacheKey(entry.Driver.Name, item.Claim.ClaimData),
                    cancellationToken))))
                .ToList();
            var cached = await Task.WhenAll(lookups).ConfigureAwait(false);
            var missed = new List<RetrieveGroup>();
            foreach (var (entry, payloads) in work.Zip(cached, (e, p) => (e, p)))
            {
                var missedItems = new List<(int Index, StorageDriverClaim Claim)>();
                foreach (var (item, payload) in entry.Items.Zip(payloads, (i, p) => (i, p)))
                {
                    if (payload is null)
                    {
                        missedItems.Add(item);
                    }
                    else
                    {
                        result[item.Index] = payload;
                    }
                }
                if (missedItems.Count > 0)
                {
                    missed.Add(new(entry.Driver, missedItems));
                }
            }
            return missed;
        }

        private string CacheKey(string driverName, IReadOnlyDictionary<string, string> claimData) =>
            PayloadCacheKey.Create(payloadCache!.Namespace, driverName, claimData);

        private async Task<Payload?> CacheGetAsync(string key, CancellationToken cancellationToken)
        {
            try
            {
                var payload = await payloadCache!.Cache.GetAsync(key, cancellationToken)
                    .ConfigureAwait(false);
                return payload?.Clone();
            }
            catch (Exception e) when (!IsExpectedCancellation(e, cancellationToken))
            {
                return null;
            }
        }

        private async Task CacheSetAsync(
            string key, Payload payload, CancellationToken cancellationToken)
        {
            try
            {
                await payloadCache!.Cache.SetAsync(key, payload.Clone(), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (!IsExpectedCancellation(e, cancellationToken))
            {
            }
        }

        private sealed record RetrieveGroup(
            IStorageDriver Driver, List<(int Index, StorageDriverClaim Claim)> Items);

        // Rejects references when no external storage is configured, since nothing can retrieve them.
        private sealed class UnconfiguredRunner : IExternalStorageRunner
        {
            public static readonly UnconfiguredRunner Instance = new();

            public ExternalStorage? Storage => null;

            public Task RetrieveAsync<T>(
                Action<T, PayloadVisitors.WalkEnv, PayloadVisitors.VisitState> walk,
                T message,
                StorageOperationMetricsBuilder? metrics,
                CancellationToken cancellationToken) =>
                PayloadVisitors.VisitAsync(
                    message,
                    walk,
                    new PayloadVisitors.VisitOptions<object?>(
                        (payload, _, _) =>
                        {
                            RejectIfReference(payload);
                            return Task.FromResult(payload);
                        },
                        (payloads, _, _) =>
                        {
                            foreach (var payload in payloads)
                            {
                                RejectIfReference(payload);
                            }

                            return Task.FromResult(payloads);
                        })
                    {
                        CancellationToken = cancellationToken,
                    });

            public Task<IReadOnlyCollection<Payload>> RetrieveAsync(
                IReadOnlyCollection<Payload> payloads,
                StorageOperationMetricsBuilder? metrics,
                CancellationToken cancellationToken)
            {
                foreach (var payload in payloads)
                {
                    RejectIfReference(payload);
                }

                return Task.FromResult(payloads);
            }

            public Task StoreAsync<T>(
                Action<T, PayloadVisitors.WalkEnv, PayloadVisitors.VisitState> walk,
                T message,
                IStorageDriverTargetInfo? initialTarget,
                Func<IMessage, IStorageDriverTargetInfo?, IStorageDriverTargetInfo?>? deriveTarget,
                StorageOperationMetricsBuilder? metrics,
                CancellationToken cancellationToken) =>
                Task.CompletedTask;

            public Task<IReadOnlyCollection<Payload>> StoreAsync(
                IReadOnlyCollection<Payload> payloads,
                IStorageDriverTargetInfo? target,
                StorageOperationMetricsBuilder? metrics,
                CancellationToken cancellationToken) =>
                Task.FromResult(payloads);

            private static void RejectIfReference(Payload payload)
            {
                if (ExternalStorageReferences.NeedsRetrieval(payload))
                {
                    throw new ExternalStorageNotConfiguredException();
                }
            }
        }
    }
}
