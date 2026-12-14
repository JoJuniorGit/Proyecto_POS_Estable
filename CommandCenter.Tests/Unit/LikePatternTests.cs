using Core.Helpers;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S1 (#8, Ola 3): única fuente canónica del patrón LIKE/ILIKE "%term%" con los
/// comodines del usuario escapados (\, %, _ en ese orden).
/// </summary>
public class LikePatternTests
{
    [Theory]
    [InlineData("%", "%\\%%")]
    [InlineData("_", "%\\_%")]
    [InlineData("\\", "%\\\\%")]
    [InlineData("a%b_c\\d", "%a\\%b\\_c\\\\d%")]
    [InlineData("hola mundo", "%hola mundo%")]
    public void ToLikePattern_EscapesAndWraps(string term, string expected)
    {
        Assert.Equal(expected, LikePattern.ToLikePattern(term));
    }

    [Fact]
    public void ToLikePattern_EmptyTerm_ReturnsDoublePercent()
    {
        Assert.Equal("%%", LikePattern.ToLikePattern(string.Empty));
    }

    [Fact]
    public void ToLikePattern_NullTerm_ReturnsDoublePercent()
    {
        Assert.Equal("%%", LikePattern.ToLikePattern(null));
    }
}
