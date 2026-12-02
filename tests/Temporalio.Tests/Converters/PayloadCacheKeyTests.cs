namespace Temporalio.Tests.Converters;

using System.Collections.Generic;
using Temporalio.Converters;
using Xunit;
using Xunit.Abstractions;

public class PayloadCacheKeyTests : TestBase
{
    public PayloadCacheKeyTests(ITestOutputHelper output)
        : base(output)
    {
    }

    [Fact]
    public void Create_MatchesTypeScriptKey()
    {
        var key = PayloadCacheKey.Create(
            "aws-s3", new Dictionary<string, string> { ["key"] = "1", ["bucket"] = "abc" });

        Assert.Equal("v0/temporal/extstore/6:aws-s36:bucket3:abc3:key1:1", key);
    }

    [Fact]
    public void Create_MultibyteValue_PrefixCountsUtf8Bytes()
    {
        Assert.Equal(
            "v0/temporal/extstore/1:d1:k2:é",
            PayloadCacheKey.Create("d", new Dictionary<string, string> { ["k"] = "é" }));
    }

    [Fact]
    public void Create_KeysThatSortDifferentlyInUtf16_SortByUtf8Bytes()
    {
        var key = PayloadCacheKey.Create(
            "d", new Dictionary<string, string> { ["\U0001D11E"] = "b", ["！"] = "a" });

        Assert.Equal("v0/temporal/extstore/1:d3:！1:a4:\U0001D11E1:b", key);
    }
}
