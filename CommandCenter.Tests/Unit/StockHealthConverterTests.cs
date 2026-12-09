using System.Globalization;
using System.Windows;
using Core.Entities;
using Desktop.Client.Converters;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El estado ámbar/verde del editor de producto es solo presentación: compara stock contra el
/// umbral y formatea la etiqueta, sin tocar los valores financieros ni el inventario.
/// </summary>
public class StockHealthConverterTests
{
    private readonly StockHealthConverter _converter = new();

    [Theory]
    [InlineData(3.0, 3.0, "low")]
    [InlineData(3.0, 5.0, "low")]
    [InlineData(7.0, 5.0, "healthy")]
    public void State_ComparesStockAgainstThreshold(double stock, double threshold, string expected)
    {
        var result = _converter.Convert(
            new object[] { (decimal)stock, (decimal)threshold },
            typeof(string),
            string.Empty,
            CultureInfo.InvariantCulture);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Text_FormatsTheStockPillLabel()
    {
        var result = _converter.Convert(
            new object[] { 3m, 5m, UnitOfMeasureType.Und },
            typeof(string),
            "text",
            CultureInfo.InvariantCulture);

        Assert.Equal("Stock bajo · 3 Und", (string)result);
    }

    [Theory]
    [InlineData(5.0, 5.0, "visibility", "Visible")]
    [InlineData(6.0, 5.0, "visibility", "Collapsed")]
    [InlineData(6.0, 5.0, "healthy-visibility", "Visible")]
    [InlineData(5.0, 5.0, "healthy-visibility", "Collapsed")]
    public void Visibility_FollowsTheStockHealth(double stock, double threshold, string mode, string expected)
    {
        var result = _converter.Convert(
            new object[] { (decimal)stock, (decimal)threshold },
            typeof(Visibility),
            mode,
            CultureInfo.InvariantCulture);

        Assert.Equal(expected, result?.ToString());
    }
}
