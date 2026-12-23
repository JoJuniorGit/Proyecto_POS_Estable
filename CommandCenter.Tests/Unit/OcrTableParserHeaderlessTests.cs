using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Services.Ocr;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Correcciones 8.240 para facturas impresas: alias/precedencia de encabezados de fórmula libre,
/// parser headerless inferido por geometría y recibo térmico por pares cantidad/precio + nombre/total.
/// </summary>
public class OcrTableParserHeaderlessTests
{
    private const double DefaultHeight = 10;
    private readonly InvoiceTableParser _parser = new();

    private static OcrWord Word(
        string text,
        double x,
        double y,
        double confidence = 90,
        double width = 40,
        double height = DefaultHeight)
        => new(text, x, y, width, height, confidence);

    private static OcrPage Page(params OcrWord[] words) => new(words);

    [Fact]
    public void HeaderAliases_ResolveFormulaLibreColumns_PreferringCantOverUnidadAndVUnitAsCost()
    {
        var page = Page(
            Word("CODIGO", 40, 100),
            Word("DESCRIPCION", 150, 100),
            Word("ALICUOTA", 420, 100),
            Word("UNIDAD", 490, 100),
            Word("CANT.", 560, 100),
            Word("V.", 620, 100),
            Word("UNIT", 650, 100),
            Word("DESC", 700, 100),
            Word("IVA", 740, 100),
            Word("P.", 790, 100),
            Word("TOTAL", 815, 100),
            Word("7592658000066", 40, 130),
            Word("AGUA", 150, 130),
            Word("MINERAL", 200, 130),
            Word("CANAIMA", 260, 130),
            Word("1500X12", 320, 130),
            Word("BUL", 490, 130),
            Word("1,00", 560, 130),
            Word("6,9624", 620, 130),
            Word("0.00%", 700, 130),
            Word("16%", 740, 130),
            Word("6,9624", 790, 130));

        var line = Assert.Single(_parser.Parse([page], template: null));

        Assert.Equal("7592658000066", line.SupplierCode);
        Assert.Equal("AGUA MINERAL CANAIMA 1500X12", line.Name);
        Assert.Equal(1m, line.Quantity);
        Assert.Equal(6.9624m, line.UnitCost);
    }

    [Fact]
    public void HeaderlessFormulaLibre_InfersCodeNameQuantityAndCostFromRows()
    {
        var page = Page(
            Word("7592658000066", 72, 130),
            Word("AGUA", 183, 130),
            Word("MINERAL", 218, 130),
            Word("CANAIMA", 271, 130),
            Word("1500X12", 328, 130),
            Word("UL", 470, 130),
            Word("1,00", 530, 130),
            Word("6,9624", 589, 130),
            Word("0.00%", 646, 130),
            Word("16%", 697, 130),
            Word("6,9624", 740, 130),
            Word("o", 20, 165),
            Word("|", 42, 165),
            Word("7592658000073", 72, 165),
            Word("AGUA", 183, 165),
            Word("MINERAL", 218, 165),
            Word("CANAIMA", 271, 165),
            Word("5LX2", 328, 165),
            Word("BUL", 470, 165),
            Word("4,00", 528, 165),
            Word("4,2632", 589, 165),
            Word("0.00%", 646, 165),
            Word("16%", 697, 165),
            Word("17,0528", 740, 165));

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(2, lines.Count);
        Assert.Equal("7592658000066", lines[0].SupplierCode);
        Assert.Equal("AGUA MINERAL CANAIMA 1500X12", lines[0].Name);
        Assert.Equal(1m, lines[0].Quantity);
        Assert.Equal(6.9624m, lines[0].UnitCost);
        Assert.Equal("7592658000073", lines[1].SupplierCode);
        Assert.Equal("AGUA MINERAL CANAIMA 5LX2", lines[1].Name);
        Assert.Equal(4m, lines[1].Quantity);
        Assert.Equal(4.2632m, lines[1].UnitCost);
    }

    [Fact]
    public void HeaderlessFormulaLibre_ParsesRowsWhoseCodeWasNotRecognized()
    {
        var page = Page(
            Word("CLUB", 237, 391),
            Word("SOCIAL", 276, 391),
            Word("NAVIDAD", 330, 391),
            Word("158GR20", 413, 391),
            Word("UNI", 588, 391),
            Word("1,00", 662, 391),
            Word("1,2300", 738, 391),
            Word("0.00%", 806, 391),
            Word("16%", 871, 391),
            Word("1,2300", 925, 391),
            Word("101610", 104, 466),
            Word("HIG", 238, 466),
            Word("ROSAL", 266, 466),
            Word("PLUS", 316, 466),
            Word("60X4X12", 360, 466),
            Word("UNI", 588, 466),
            Word("4,00", 662, 466),
            Word("2,1700", 738, 466),
            Word("0.00%", 806, 466),
            Word("16%", 871, 466),
            Word("8,6800", 925, 466));

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(2, lines.Count);
        Assert.Null(lines[0].SupplierCode);
        Assert.Equal("CLUB SOCIAL NAVIDAD 158GR20", lines[0].Name);
        Assert.Equal(1m, lines[0].Quantity);
        Assert.Equal(1.23m, lines[0].UnitCost);
        Assert.Equal("101610", lines[1].SupplierCode);
        Assert.Equal("HIG ROSAL PLUS 60X4X12", lines[1].Name);
        Assert.Equal(4m, lines[1].Quantity);
        Assert.Equal(2.17m, lines[1].UnitCost);
    }

    [Fact]
    public void HeaderlessFormulaLibre_IgnoresAddressRowsWithShortCodeLikeTokens()
    {
        var page = Page(
            Word("LOCAL", 10, 90),
            Word("NRO", 70, 90),
            Word("4-10", 120, 90),
            Word("SECTOR", 170, 90),
            Word("CENTRO", 230, 90),
            Word("MCPIO", 290, 90),
            Word("8", 700, 90),
            Word("101610", 104, 466),
            Word("HIG", 238, 466),
            Word("ROSAL", 266, 466),
            Word("PLUS", 316, 466),
            Word("60X4X12", 360, 466),
            Word("UNI", 588, 466),
            Word("4,00", 662, 466),
            Word("2,1700", 738, 466),
            Word("0.00%", 806, 466),
            Word("16%", 871, 466),
            Word("8,6800", 925, 466),
            Word("200114", 104, 540),
            Word("SERVILLETA", 238, 540),
            Word("Z", 330, 540),
            Word("PEQ", 360, 540),
            Word("160X20", 420, 540),
            Word("UNI", 588, 540),
            Word("2,00", 662, 540),
            Word("0,6200", 738, 540),
            Word("0.00%", 806, 540),
            Word("16%", 871, 540),
            Word("1,2400", 925, 540));

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(2, lines.Count);
        Assert.Equal("HIG ROSAL PLUS 60X4X12", lines[0].Name);
        Assert.Equal("SERVILLETA Z PEQ 160X20", lines[1].Name);
        Assert.DoesNotContain(lines, line => line.Name is not null && line.Name.Contains("LOCAL", StringComparison.Ordinal));
    }

    [Fact]
    public void SinglePackCodeRowWithoutValues_IsNotEmittedAsProduct()
    {
        var page = Page(
            Word("Descripción", 40, 100),
            Word("Cantidad", 200, 100),
            Word("Precio", 340, 100),
            Word("Café", 40, 130),
            Word("2", 200, 130),
            Word("4,50", 340, 130),
            Word("20HX2D", 40, 160));

        var line = Assert.Single(_parser.Parse([page], template: null));

        Assert.Equal("Café", line.Name);
    }

    [Fact]
    public void HeaderlessReceipt_PairsQuantityPriceRowWithNameTotalRow()
    {
        var page = Page(
            Word("10", 15, 300),
            Word("x", 35, 300),
            Word("Bs", 50, 300),
            Word("1096,84", 75, 300),
            Word("ZOECK", 15, 340),
            Word("CROCANTE", 70, 340),
            Word("(G)", 160, 340),
            Word("Bs", 220, 340),
            Word("9455,52", 245, 340),
            Word("30", 15, 380),
            Word("x", 35, 380),
            Word("Bs", 50, 380),
            Word("1005,13", 75, 380),
            Word("BARQUILLA", 15, 420),
            Word("(G)", 110, 420),
            Word("Bs", 200, 420),
            Word("25994,74", 225, 420));

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(2, lines.Count);
        Assert.Equal("ZOECK CROCANTE (G)", lines[0].Name);
        Assert.Equal(10m, lines[0].Quantity);
        Assert.Equal(1096.84m, lines[0].UnitCost);
        Assert.Equal("BARQUILLA (G)", lines[1].Name);
        Assert.Equal(30m, lines[1].Quantity);
        Assert.Equal(1005.13m, lines[1].UnitCost);
    }

    [Fact]
    public void HeaderlessReceipt_WithoutQuantityLine_StillEmitsProductName()
    {
        var page = Page(
            Word("BARQUILLA", 15, 420),
            Word("(G)", 110, 420),
            Word("Bs", 200, 420),
            Word("25994,74", 225, 420));

        var line = Assert.Single(_parser.Parse([page], template: null));

        Assert.Equal("BARQUILLA (G)", line.Name);
        Assert.Null(line.Quantity);
        Assert.Null(line.UnitCost);
    }
}
