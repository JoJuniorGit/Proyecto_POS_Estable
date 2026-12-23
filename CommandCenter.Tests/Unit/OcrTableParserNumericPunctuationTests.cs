using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Services.Ocr;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.242: recuperación de comas/puntos decimales perdidos por Tesseract en facturas impresas
/// (cantidades con checkmark manuscrito y precios con 4 decimales sin separador).
/// </summary>
public class OcrTableParserNumericPunctuationTests
{
    private const double DefaultHeight = 10;
    private readonly InvoiceTableParser _parser = new();

    private static OcrWord Word(
        string text,
        double x,
        double y,
        double width = 40,
        double confidence = 90,
        double height = DefaultHeight)
        => new(text, x, y, width, height, confidence);

    private static OcrPage Page(params OcrWord[] words) => new(words);

    [Fact]
    public void HeaderTable_RecoversQuantityAndUnitCost_WhenDecimalSeparatorIsLost()
    {
        // OCCI-like: CANT/V.UNIT/P.TOTAL impresos con coma; Tesseract perdió la coma en varias
        // cantidades y precios pero conservó la de la fila 4 y los totales.
        var page = Page(
        [
            Word("CODIGO", 40, 100, 55),
            Word("DESCRIPCION", 150, 100, 85),
            Word("CANT", 560, 100, 35),
            Word("PRECIO", 660, 100, 45),
            .. Row(130, "76222013543800", "BELVITA", "100", "24000", "2,4000"),
            .. Row(165, "76222023820300", "CLUB", "100", "12300", "1,2300"),
            .. Row(200, "SOVPNC0070000", "FAVEP", "100", "22766", "2,2766"),
            .. Row(235, "101610", "HIG", "4,00", "2.1700", "8,6900")
        ]);

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(4, lines.Count);
        Assert.Equal(1m, lines[0].Quantity);
        Assert.Equal(2.4000m, lines[0].UnitCost);
        Assert.Equal(1m, lines[1].Quantity);
        Assert.Equal(1.2300m, lines[1].UnitCost);
        Assert.Equal(1m, lines[2].Quantity);
        Assert.Equal(2.2766m, lines[2].UnitCost);
        Assert.Equal(4m, lines[3].Quantity);
        Assert.Equal(2.1700m, lines[3].UnitCost);
    }

    [Fact]
    public void HeaderTable_RecoversNoisyPercentQuantityAndMergedCheckmarkToken()
    {
        // OCCI raw2: fila 1 "1,00✓" leído "190,%" (se reconstruye por total/costo); fila 6
        // "2,00✓" leído "2.004" y precio "0,7900" leído "0,790"; el total 1,5900 tiene error de
        // redondeo de 0,01 pero el formato de columna desempata 2,00 * 0,7900.
        var page = Page(
        [
            Word("CODIGO", 40, 100, 55),
            Word("DESCRIPCION", 150, 100, 85),
            Word("CANT", 560, 100, 35),
            Word("PRECIO", 660, 100, 45),
            .. Row(130, "101610", "HIG", "4,00", "2.1700", "8,6900"),
            .. Row(165, "200114", "SERVILLETA", "2,00", "0.6200", "1,2400"),
            .. Row(200, "76222013543800", "BELVITA", "190,%", "24000", "2,4000"),
            .. Row(235, "105256", "ROSAL", "2.004", "0,790", "1,5900")
        ]);

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(4, lines.Count);
        Assert.Equal(4m, lines[0].Quantity);
        Assert.Equal(2.1700m, lines[0].UnitCost);
        Assert.Equal(1m, lines[2].Quantity);
        Assert.Equal(2.4000m, lines[2].UnitCost);
        Assert.Equal(2m, lines[3].Quantity);
        Assert.Equal(0.79m, lines[3].UnitCost);
    }

    [Fact]
    public void HeaderTable_ReconcilesSmallPriceDigitErrorFromTotalAndQuantity()
    {
        // OCCI: 12200 con total 1,2300 -> 1.23; 0,6200 con total 1,2600 y qty 2 -> 0.63;
        // 0,7900 con total OCR 1,5900 no cierra a 2 decimales (0.80*2=1.60) y se conserva 0.79.
        var page = Page(
        [
            Word("CODIGO", 40, 100, 55),
            Word("DESCRIPCION", 150, 100, 85),
            Word("CANT", 560, 100, 35),
            Word("PRECIO", 660, 100, 45),
            .. Row(130, "A", "UNO", "1,00", "12200", "1,2300"),
            .. Row(165, "B", "DOS", "2,00", "0,6200", "1,2600"),
            .. Row(200, "C", "TRES", "2,00", "0,7900", "1,5900")
        ]);

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(3, lines.Count);
        Assert.Equal(1.23m, lines[0].UnitCost);
        Assert.Equal(0.63m, lines[1].UnitCost);
        Assert.Equal(0.79m, lines[2].UnitCost);
    }

    [Fact]
    public void HeaderlessFormulaLibre_RecoversArasQuantitiesAndPrices_WithoutSeparators()
    {
        // ARAS raw2: cantidad 1,00/4,00/1,00 con checkmark manuscrito (100 / 4007 / 100);
        // precio 6,9624/4,2632/2,4935 leído sin coma (69624 / 42632 / 24935); total con coma.
        var page = Page(
            // Fila 1: 1,00 * 6,9624 = 6,9624 (checkmark "7" separado junto a la cantidad)
            Word("7592659000066", 72, 130, 90),
            Word("AGUA", 183, 130, 35),
            Word("MINERAL", 218, 130, 48),
            Word("CANAIMA", 271, 130, 50),
            Word("1500X12", 328, 130, 48),
            Word("BUL", 470, 130, 25),
            Word("100", 528, 130, 40),
            Word("7", 552, 130, 10),
            Word("69624", 589, 130, 45),
            Word("0.00%", 646, 130, 48),
            Word("16%", 697, 130, 28),
            Word("6,9624", 740, 130, 45),
            // Fila 2: 4,00 * 4,2632 = 17,0528 (checkmark fusionado: 4007)
            Word("7592658000073", 72, 165, 90),
            Word("AGUA", 183, 165, 35),
            Word("MINERAL", 218, 165, 48),
            Word("CANAIMA", 271, 165, 50),
            Word("5LX2", 328, 165, 35),
            Word("BUL", 470, 165, 25),
            Word("4007", 528, 165, 86),
            Word("42632", 589, 165, 45),
            Word("0.00%", 646, 165, 48),
            Word("16%", 697, 165, 28),
            Word("17,0528", 740, 165, 45),
            // Fila 3: 1,00 * 2,4935 = 2,4935
            Word("7702011091185", 72, 200, 90),
            Word("BON", 183, 200, 30),
            Word("BON", 218, 200, 30),
            Word("BUM", 253, 200, 30),
            Word("SURTIDA", 288, 200, 55),
            Word("456GRX24X15", 350, 200, 80),
            Word("UNI", 470, 200, 25),
            Word("100", 528, 200, 40),
            Word("24935", 589, 200, 45),
            Word("0.00%", 646, 200, 48),
            Word("16%", 697, 200, 28),
            Word("2,4935", 740, 200, 45));

        var lines = _parser.Parse([page], template: null);

        Assert.Equal(3, lines.Count);
        Assert.Equal("7592659000066", lines[0].SupplierCode);
        Assert.Equal("AGUA MINERAL CANAIMA 1500X12", lines[0].Name);
        Assert.Equal(1m, lines[0].Quantity);
        Assert.Equal(6.9624m, lines[0].UnitCost);

        Assert.Equal("7592658000073", lines[1].SupplierCode);
        Assert.Equal("AGUA MINERAL CANAIMA 5LX2", lines[1].Name);
        Assert.Equal(4m, lines[1].Quantity);
        Assert.Equal(4.2632m, lines[1].UnitCost);

        Assert.Equal("7702011091185", lines[2].SupplierCode);
        Assert.Equal(1m, lines[2].Quantity);
        Assert.Equal(2.4935m, lines[2].UnitCost);
    }

    private static OcrWord[] Row(double y, string code, string name, string quantity, string cost, string total) =>
    [
        Word(code, 40, y, 90),
        Word(name, 150, y, 60),
        Word("UNI", 470, y, 25),
        Word(quantity, 560, y, 40),
        Word(cost, 660, y, 45),
        Word("0.00%", 750, y, 48),
        Word("16%", 810, y, 28),
        Word(total, 870, y, 45)
    ];
}
