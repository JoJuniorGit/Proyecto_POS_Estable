using CommandCenter.Tests.TestHelpers;
using Desktop.Client.Validation;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Reglas del editor porcentual de comisiones: un solo separador, máximo dos decimales, sin
/// signos/espacios/letras y rango 0..100 reutilizado por el ViewModel.
/// </summary>
public class PercentageInputParserTests
{
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("5")]
    [InlineData("5.")]
    [InlineData(".5")]
    [InlineData("3.5")]
    [InlineData("3,75")]
    [InlineData("100")]
    public void IsValidTypingText_AllowsDigitsOneSeparatorAndTwoDecimals(string text)
    {
        Assert.True(PercentageInputParser.IsValidTypingText(text));
    }

    [Theory]
    [InlineData("xxsdanbasd7")]
    [InlineData("-5")]
    [InlineData("+5")]
    [InlineData("1 2")]
    [InlineData("1.234")]
    [InlineData("1,234")]
    [InlineData("1..2")]
    [InlineData("1,2,3")]
    public void IsValidTypingText_RejectsLettersSignsSpacesAndExtraDecimals(string text)
    {
        Assert.False(PercentageInputParser.IsValidTypingText(text));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("3.75")]
    [InlineData("3,75")]
    [InlineData("100")]
    [InlineData("100.")]
    [InlineData(".5")]
    public void IsValidPaste_AcceptsValidClipboardText(string text)
    {
        Assert.True(PercentageInputParser.IsValidPaste(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("xxsdanbasd7")]
    [InlineData("-5")]
    [InlineData("1.234")]
    [InlineData("1,2,3")]
    [InlineData("1 2")]
    public void IsValidPaste_RejectsInvalidClipboardText(string text)
    {
        Assert.False(PercentageInputParser.IsValidPaste(text));
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("100", true)]
    [InlineData("100.00", true)]
    [InlineData("100.01", false)]
    [InlineData("101", false)]
    [InlineData("-1", false)]
    [InlineData("", false)]
    public void TryParseInRange_UsesTheZeroToOneHundredRange(string text, bool expected)
    {
        Assert.Equal(expected, PercentageInputParser.TryParseInRange(text, out _));
    }

    [Fact]
    public void Normalize_FormatsWithTheActiveCultureAndKeepsEmptyText()
    {
        using var culture = new CultureScope("es-VE");

        Assert.Equal(string.Empty, PercentageInputParser.Normalize(""));
        Assert.Equal("3,5", PercentageInputParser.Normalize("003,50"));
        Assert.Equal("5", PercentageInputParser.Normalize("5."));
        Assert.Equal("100", PercentageInputParser.Normalize("100,00"));
    }
}
