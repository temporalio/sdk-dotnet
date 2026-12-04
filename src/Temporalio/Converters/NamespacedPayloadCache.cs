namespace Temporalio.Converters
{
    /// <summary>
    /// A payload cache and the namespace its cache keys are built for.
    /// </summary>
    /// <param name="Cache">Cache to store and look up payloads in.</param>
    /// <param name="Namespace">Namespace included in every cache key.</param>
    internal sealed record NamespacedPayloadCache(IPayloadCache Cache, string Namespace);
}
