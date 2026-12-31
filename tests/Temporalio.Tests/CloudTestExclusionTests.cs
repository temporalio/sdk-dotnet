namespace Temporalio.Tests;

using System.Reflection;
using Xunit;

public class CloudTestExclusionTests
{
    [Theory]
    [InlineData(
        nameof(RequiresCloudProvisioning),
        nameof(CloudTestExclusionReason.RequiresCloudProvisioning))]
    [InlineData(
        nameof(NeedsCloudAdaptation),
        nameof(CloudTestExclusionReason.NeedsCloudAdaptation))]
    [InlineData(
        nameof(RequiresLocalServer),
        nameof(CloudTestExclusionReason.RequiresLocalServer))]
    public void GetTraits_Reason_GetsExclusionAndReasonTraits(
        string methodName,
        string expectedReasonName)
    {
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["CloudTest"] = "Excluded",
                ["CloudTestExclusionReason"] = expectedReasonName,
            },
            GetAttribute(methodName).
                GetTraits().
                ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    [Fact]
    public void GetTraits_UnknownReason_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            GetAttribute(nameof(UnknownReason)).GetTraits());
    }

    private static CloudTestExclusionAttribute GetAttribute(string methodName)
    {
        var method = typeof(CloudTestExclusionTests).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new InvalidOperationException($"Missing test method {methodName}");
        return method.GetCustomAttribute<CloudTestExclusionAttribute>()!;
    }

    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresCloudProvisioning,
        "Provides attribute metadata for the trait test.")]
    private void RequiresCloudProvisioning()
    {
    }

    [CloudTestExclusion(
        CloudTestExclusionReason.NeedsCloudAdaptation,
        "Provides attribute metadata for the trait test.")]
    private void NeedsCloudAdaptation()
    {
    }

    [CloudTestExclusion(
        CloudTestExclusionReason.RequiresLocalServer,
        "Provides attribute metadata for the trait test.")]
    private void RequiresLocalServer()
    {
    }

    [CloudTestExclusion(
        (CloudTestExclusionReason)int.MaxValue,
        "Provides attribute metadata for the trait test.")]
    private void UnknownReason()
    {
    }
}
