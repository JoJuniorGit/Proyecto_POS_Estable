using Core.Security;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Audit Round 4 (#6): shared fail-closed petty-cash authorization context parser. isCancellation
/// is a REQUIRED JSON boolean and amountUsd is REQUIRED non-negative; any missing/malformed shape
/// fails closed for both the expense and cancellation paths.
/// </summary>
public class PettyCashAuthorizationContextParserTests
{
    [Theory]
    [InlineData("""{"isCancellation":false,"amountUsd":10.5}""", 10.5, false)]
    [InlineData("""{"isCancellation":true,"amountUsd":0}""", 0, true)]
    [InlineData("""{"ISCANCELLATION":true,"AMOUNTUSD":3}""", 3, true)]
    [InlineData("""{"IsCancellation":false,"AmountUsd":"7.25"}""", 7.25, false)]
    public void TryParse_ValidCanonicalContext_ReturnsValues(string json, decimal expectedAmount, bool expectedCancellation)
    {
        var ok = PettyCashAuthorizationContextParser.TryParse(json, out decimal amountUsd, out bool isCancellation);

        Assert.True(ok);
        Assert.Equal(expectedAmount, amountUsd);
        Assert.Equal(expectedCancellation, isCancellation);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{bad-json}")]
    [InlineData("""[]""")]
    [InlineData("""{"amountUsd":10}""")] // isCancellation missing: fail-closed (no fail-open default)
    [InlineData("""{"isCancellation":"false","amountUsd":10}""")] // non-boolean isCancellation
    [InlineData("""{"isCancellation":0,"amountUsd":10}""")]
    [InlineData("""{"isCancellation":null,"amountUsd":10}""")]
    [InlineData("""{"isCancellation":false}""")] // amount missing
    [InlineData("""{"isCancellation":false,"amountUsd":-1}""")] // negative amount
    [InlineData("""{"isCancellation":false,"amountUsd":"ten"}""")] // non-numeric amount
    [InlineData("""{"isCancellation":false,"amountUsd":null}""")]
    public void TryParse_FailClosedShapes_ReturnsFalse(string? json)
    {
        var ok = PettyCashAuthorizationContextParser.TryParse(json, out _, out _);

        Assert.False(ok);
    }
}
