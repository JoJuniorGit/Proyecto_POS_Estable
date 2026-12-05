using System;
using Core.DTOs;
using Core.Helpers;
using Xunit;

namespace CommandCenter.Tests.Unit;

// Lote 9: PricingRoundingPolicyService fue eliminado; estas pruebas anclan la política pura en Core
// incluyendo la proyección ProjectEffectiveBsS trasladada desde Inventory.Module.
public class PricingRoundingPolicyDelegationTests
{
    [Fact]
    public void Round_DirectResults_AnchorKnownValues()
    {
        Assert.Equal(1.50m, PricingRoundingPolicy.Round(1.37m, RoundingRuleType.UsdPsychological, 1.00m, 30m, true).RoundedValue);
        Assert.Equal(1.25m, PricingRoundingPolicy.Round(1.37m, RoundingRuleType.UsdPsychological, 1.00m, 30m, false).RoundedValue);
        Assert.Equal(685m, PricingRoundingPolicy.Round(682.19m, RoundingRuleType.VesCashFriendlyStep5, 655.00m, 3.85m, true).RoundedValue);
        Assert.Equal(8420m, PricingRoundingPolicy.Round(8422.10m, RoundingRuleType.VesCashFriendlyStep10, 7000.00m, null, false).RoundedValue);
    }

    [Theory]
    [InlineData(RoundingRuleType.UsdPsychological, 1.50, 1.25)]
    [InlineData(RoundingRuleType.UsdPsychological, 0.99, 0.95)]
    [InlineData(RoundingRuleType.ExactMath, 8.00, 7.99)]
    [InlineData(RoundingRuleType.VesCashFriendlyStep5, 8.00, 7.99)]
    public void FindLowerStep_ReturnsExpectedFloorStep(RoundingRuleType rule, decimal amount, decimal expected)
    {
        Assert.Equal(expected, PricingRoundingPolicy.FindLowerStep(amount, rule));
    }

    [Fact]
    public void FindLowerStep_BelowSmallestTermination_ReturnsNull()
    {
        Assert.Null(PricingRoundingPolicy.FindLowerStep(0.25m, RoundingRuleType.UsdPsychological));
    }

    [Theory]
    [InlineData(RoundingRuleType.VesCashFriendlyInteger, 1095)]
    [InlineData(RoundingRuleType.VesCashFriendlyStep5, 1095)]
    [InlineData(RoundingRuleType.VesCashFriendlyStep10, 1090)]
    public void ProjectCashFriendlyBsS_ReturnsExpectedSteps(RoundingRuleType rule, decimal expected)
    {
        var result = PricingRoundingPolicy.ProjectCashFriendlyBsS(1.30m, 842.21m, rule, 1.00m, null, false);
        Assert.NotNull(result);
        Assert.Equal(expected, result!.Value.RoundedValue);
    }

    [Fact]
    public void ProjectEffectiveBsS_RespectsCanonicalFallbackAndCashRounding()
    {
        Assert.Equal(500m, PricingRoundingPolicy.ProjectEffectiveBsS(10m, 50m, null, true));
        Assert.Equal(505m, PricingRoundingPolicy.ProjectEffectiveBsS(10.02m, 50m, RoundingRuleType.VesCashFriendlyStep5, neverRoundDown: true));
    }

    [Fact]
    public void UnknownRule_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PricingRoundingPolicy.Round(1.37m, (RoundingRuleType)99, 1m, null, false));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PricingRoundingPolicy.FindLowerStep(1.50m, (RoundingRuleType)99));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => PricingRoundingPolicy.ProjectCashFriendlyBsS(1.30m, 842.21m, (RoundingRuleType)99, 1m, null, false));
    }
}
