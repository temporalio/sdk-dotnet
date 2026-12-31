namespace Temporalio.Tests;

using Xunit.v3;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class CloudTestExclusionAttribute : Attribute, ITraitAttribute
{
    public CloudTestExclusionAttribute(CloudTestExclusionReason reason, string note)
    {
        Reason = reason;
        Note = note;
    }

    public CloudTestExclusionReason Reason { get; }

    public string Note { get; }

    public IReadOnlyCollection<KeyValuePair<string, string>> GetTraits()
    {
        if (!Enum.IsDefined(typeof(CloudTestExclusionReason), Reason))
        {
            throw new InvalidOperationException($"Unknown exclusion reason: {Reason}");
        }
        return new KeyValuePair<string, string>[]
        {
            new("CloudTest", "Excluded"),
            new("CloudTestExclusionReason", Reason.ToString()),
        };
    }
}
