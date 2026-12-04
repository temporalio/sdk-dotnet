using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Temporalio.Converters
{
    /// <summary>
    /// Builds the payload cache key for a payload in external storage.
    /// </summary>
    internal static class PayloadCacheKey
    {
        private const string Prefix = "v0/temporal/extstore/";

        /// <summary>
        /// Create the cache key for the payload a driver stored under the given claim.
        /// </summary>
        /// <param name="namespace">Namespace of the client or worker using the cache.</param>
        /// <param name="driverName">Name of the driver that stored the payload.</param>
        /// <param name="claimData">Claim data the driver returned for the payload.</param>
        /// <returns>The cache key.</returns>
        internal static string Create(
            string @namespace, string driverName, IReadOnlyDictionary<string, string> claimData)
        {
            var key = new StringBuilder(Prefix);
            AppendLengthPrefixed(key, @namespace);
            AppendLengthPrefixed(key, driverName);
            var sorted = claimData
                .Select(pair => (Pair: pair, KeyBytes: Encoding.UTF8.GetBytes(pair.Key)))
                .OrderBy(entry => entry.KeyBytes, Utf8BytesComparer.Instance);
            foreach (var (pair, _) in sorted)
            {
                AppendLengthPrefixed(key, pair.Key);
                AppendLengthPrefixed(key, pair.Value);
            }
            return key.ToString();
        }

        private static void AppendLengthPrefixed(StringBuilder key, string value) =>
            key.Append(Encoding.UTF8.GetByteCount(value)).Append(':').Append(value);

        private sealed class Utf8BytesComparer : IComparer<byte[]>
        {
            public static readonly Utf8BytesComparer Instance = new();

            public int Compare(byte[]? left, byte[]? right)
            {
                var sharedLength = Math.Min(left!.Length, right!.Length);
                for (var i = 0; i < sharedLength; i++)
                {
                    if (left[i] != right[i])
                    {
                        return left[i].CompareTo(right[i]);
                    }
                }
                return left.Length.CompareTo(right.Length);
            }
        }
    }
}
