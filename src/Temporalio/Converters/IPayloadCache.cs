using System;
using System.Threading;
using System.Threading.Tasks;
using Temporalio.Api.Common.V1;

namespace Temporalio.Converters
{
    /// <summary>
    /// Cache of payloads by key.
    /// </summary>
    /// <remarks>
    /// Keys are opaque strings. External Storage is currently the only user. It caches payloads as
    /// its storage driver receives and returns them, after any <see cref="IPayloadCodec" />.
    /// </remarks>
    /// <remarks>
    /// Implementations should not throw. A failed <see cref="GetAsync" /> is treated as a miss and
    /// a failed <see cref="SetAsync" /> is ignored. Implementations are called concurrently, so
    /// they must be thread-safe.
    /// </remarks>
    /// <remarks>
    /// The SDK hands <see cref="SetAsync" /> its own copy of the payload and copies the payload
    /// <see cref="GetAsync" /> returns. An implementation may keep and return the instances it is
    /// given.
    /// </remarks>
    /// <remarks>
    /// WARNING: This API is experimental and may change in the future.
    /// </remarks>
    public interface IPayloadCache
    {
        /// <summary>
        /// Get the payload stored under the given key.
        /// </summary>
        /// <param name="key">Cache key.</param>
        /// <param name="cancellationToken">Cancellation token for the operation.</param>
        /// <returns>The payload stored under the key, or null on a miss.</returns>
        /// <exception cref="OperationCanceledException">Cancellation requested.</exception>
        Task<Payload?> GetAsync(string key, CancellationToken cancellationToken);

        /// <summary>
        /// Store the payload under the given key.
        /// </summary>
        /// <param name="key">Cache key.</param>
        /// <param name="payload">Payload to store.</param>
        /// <param name="cancellationToken">Cancellation token for the operation.</param>
        /// <returns>Whether the cache accepted the payload.</returns>
        /// <exception cref="OperationCanceledException">Cancellation requested.</exception>
        Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken);
    }
}
