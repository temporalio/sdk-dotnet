using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Temporalio.Api.Common.V1;

namespace Temporalio.Converters
{
    /// <summary>
    /// In-memory payload cache that evicts the least recently used entries once either limit is
    /// reached.
    /// </summary>
    /// <remarks>
    /// Entry size is the serialized size of the payload. A payload larger than
    /// <see cref="MaxTotalBytes" /> is declined, as is every payload when
    /// <see cref="MaxEntries" /> is <c>0</c>.
    /// </remarks>
    /// <remarks>
    /// WARNING: This API is experimental and may change in the future.
    /// </remarks>
    public sealed class InMemoryPayloadCache : IPayloadCache
    {
        private const long DefaultMaxTotalBytes = 64L * 1024 * 1024;
        private const int DefaultMaxEntries = 10_000;

        private readonly object entriesLock = new();
        private readonly LinkedList<Entry> leastToMostRecentlyUsed = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> entries = new();
        private readonly long maxTotalBytes = DefaultMaxTotalBytes;
        private readonly int maxEntries = DefaultMaxEntries;
        private long currentBytes;

        /// <summary>
        /// Gets the maximum total serialized size, in bytes, of all entries. Defaults to 64MiB.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">If set to a negative value.</exception>
        public long MaxTotalBytes
        {
            get => maxTotalBytes;
            init
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), value, "MaxTotalBytes cannot be negative.");
                }
                maxTotalBytes = value;
            }
        }

        /// <summary>
        /// Gets the maximum number of entries. Defaults to 10,000.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">If set to a negative value.</exception>
        public int MaxEntries
        {
            get => maxEntries;
            init
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), value, "MaxEntries cannot be negative.");
                }
                maxEntries = value;
            }
        }

        /// <inheritdoc />
        public Task<Payload?> GetAsync(string key, CancellationToken cancellationToken)
        {
            lock (entriesLock)
            {
                if (!entries.TryGetValue(key, out var node))
                {
                    return Task.FromResult<Payload?>(null);
                }
                leastToMostRecentlyUsed.Remove(node);
                leastToMostRecentlyUsed.AddLast(node);
                return Task.FromResult<Payload?>(node.Value.Payload);
            }
        }

        /// <inheritdoc />
        public Task<bool> SetAsync(string key, Payload payload, CancellationToken cancellationToken)
        {
            long size = payload.CalculateSize();
            if (size > maxTotalBytes || maxEntries == 0)
            {
                return Task.FromResult(false);
            }
            lock (entriesLock)
            {
                if (entries.TryGetValue(key, out var existing))
                {
                    RemoveNode(existing);
                }
                while (leastToMostRecentlyUsed.First is { } oldest &&
                    (entries.Count >= maxEntries || currentBytes + size > maxTotalBytes))
                {
                    RemoveNode(oldest);
                }
                entries[key] = leastToMostRecentlyUsed.AddLast(new Entry(key, payload, size));
                currentBytes += size;
            }
            return Task.FromResult(true);
        }

        private void RemoveNode(LinkedListNode<Entry> node)
        {
            leastToMostRecentlyUsed.Remove(node);
            entries.Remove(node.Value.Key);
            currentBytes -= node.Value.Size;
        }

        private sealed record Entry(string Key, Payload Payload, long Size);
    }
}
