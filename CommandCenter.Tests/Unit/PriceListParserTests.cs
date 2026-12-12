using System.IO;
using System.Text;
using ClosedXML.Excel;
using Inventory.Module.Services.PriceList;
using Xunit;

namespace CommandCenter.Tests.Unit;

// 06-E: el parser no asume layout; los tres Excel reales tienen encabezados en filas 10/3/6.
// Los fixtures son sintéticos (mismos encabezados, datos ficticios).
public class PriceListParserTests
{
    [Fact]
    public void Parse_DromegaLayout_DetectsHeaderAtRow10AndPrefersUsdColumn()
    {
        var content = BuildWorkbook(workbook =>
        {
            var sheet = workbook.AddWorksheet("Listado");
            sheet.Cell("J2").Value = "Nuevas Entradas";
            sheet.Cell("A8").Value = "Listado de Productos Disponibles";
            sheet.Cell("A10").Value = "COD BARRAS";
            sheet.Cell("B10").Value = "CODIGO";
            sheet.Cell("C10").Value = "NUEVO";
            sheet.Cell("D10").Value = "DESCRIPCION";
            sheet.Cell("I10").Value = "PRECIO UNIT";
            sheet.Cell("K10").Value = "PRECIOBS";
            sheet.Cell("L10").Value = "PRECIOUSD";
            sheet.Cell("A11").Value = 733739001054d;
            sheet.Cell("B11").Value = "011264";
            sheet.Cell("D11").Value = "5-HTP CAP X 60 NOW";
            sheet.Cell("I11").Value = 20213.52d;
            sheet.Cell("K11").Value = 19607.11d;
            sheet.Cell("L11").Value = 20.96d;
        });

        var result = PriceListFileParser.Parse(content, "INVENTARIO DROMEGA.xlsx");

        Assert.Equal("Listado", result.SheetName);
        Assert.Equal(10, result.HeaderRowNumber);
        Assert.Equal("PRECIOUSD", result.PriceColumn);
        Assert.Equal("USD", result.Currency);
        var row = Assert.Single(result.Rows);
        Assert.Equal("011264", row.Code);
        Assert.Equal("733739001054", row.Barcode);
        Assert.Equal(20.96m, row.Price);
        Assert.Null(row.Error);
    }

    [Fact]
    public void Parse_LlanosLayout_DetectsHeaderAtRow3()
    {
        var content = BuildWorkbook(workbook =>
        {
            var sheet = workbook.AddWorksheet("Lista de Precios");
            sheet.Cell("A2").Value = "ACTUALIZADO";
            sheet.Cell("A3").Value = "Codigo";
            sheet.Cell("B3").Value = "Nombre";
            sheet.Cell("C3").Value = "Precio";
            sheet.Cell("D3").Value = "Alicuota Impuesto";
            sheet.Cell("A4").Value = "PHS260";
            sheet.Cell("B4").Value = "ACEITE CHICCO C/VIT E x 110cc";
            sheet.Cell("C4").Value = 3d;
            sheet.Cell("A5").Value = "PHS033";
            sheet.Cell("B5").Value = "ACEITE CHICCO x 100cc";
            sheet.Cell("C5").Value = 3.1875d;
        });

        var result = PriceListFileParser.Parse(content, "MD LLANOS.xlsx");

        Assert.Equal(3, result.HeaderRowNumber);
        Assert.Equal("Precio", result.PriceColumn);
        Assert.Equal("USD", result.Currency);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(3.1875m, result.Rows[1].Price);
    }

    [Fact]
    public void Parse_TrujilloLayout_DetectsHeaderAtRow6AndChoosesFirstUsdSaleColumn()
    {
        var content = BuildWorkbook(workbook =>
        {
            var sheet = workbook.AddWorksheet("Hoja1");
            sheet.Cell("A2").Value = "DROGUERIA RR FARMACOS OTC C.A.";
            sheet.Cell("A6").Value = "CODIGO";
            sheet.Cell("B6").Value = "PRODUCTO";
            sheet.Cell("C6").Value = "PRECIO VENTA $";
            sheet.Cell("D6").Value = "PRECIO VENTA EN BS TASA BCV";
            sheet.Cell("E6").Value = "DESCUENTO ADICIONAL %";
            sheet.Cell("F6").Value = "PRECIO VENTA $ DESPUES DE DESCUENTO";
            sheet.Cell("G6").Value = "PRECIO VENTA CON DESCUENTO EN BS";
            sheet.Cell("K6").Value = "CODIGO DE BARRAS";
            sheet.Cell("A7").Value = "060103111012";
            sheet.Cell("B7").Value = "ACEMUK 100ML JARABE";
            sheet.Cell("C7").Value = 24.6446d;
            sheet.Cell("F7").Value = 14.78676d;
            sheet.Cell("K7").Value = 7795380043091d;
        });

        var result = PriceListFileParser.Parse(content, "TRUJILLO.xlsx");

        Assert.Equal(6, result.HeaderRowNumber);
        Assert.Equal("PRECIO VENTA $", result.PriceColumn);
        Assert.Equal("USD", result.Currency);
        var row = Assert.Single(result.Rows);
        Assert.Equal("060103111012", row.Code);
        Assert.Equal("7795380043091", row.Barcode);
        Assert.Equal(24.6446m, row.Price);
    }

    [Fact]
    public void Parse_CsvSemicolonAndVesHeader_ReturnsVesCurrencyAndDecimalComma()
    {
        var content = Encoding.UTF8.GetBytes(
            "CODIGO;DESCRIPCION;PRECIO BS\n" +
            "A-1;PRODUCTO UNO;1.234,56\n" +
            "A-2;PRODUCTO DOS;10,5\n");

        var result = PriceListFileParser.Parse(content, "lista.csv");

        Assert.Equal("VES", result.Currency);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(1234.56m, result.Rows[0].Price);
        Assert.Equal(10.5m, result.Rows[1].Price);
    }

    [Fact]
    public void Parse_InvalidPriceRows_AreReturnedWithError()
    {
        var content = BuildWorkbook(workbook =>
        {
            var sheet = workbook.AddWorksheet("Precios");
            sheet.Cell("A1").Value = "CODIGO";
            sheet.Cell("B1").Value = "DESCRIPCION";
            sheet.Cell("C1").Value = "PRECIO";
            sheet.Cell("A2").Value = "OK-1";
            sheet.Cell("B2").Value = "PRODUCTO OK";
            sheet.Cell("C2").Value = 5d;
            sheet.Cell("A3").Value = "BAD-1";
            sheet.Cell("B3").Value = "PRODUCTO SIN PRECIO";
            sheet.Cell("A4").Value = "BAD-2";
            sheet.Cell("B4").Value = "PRODUCTO TEXTO";
            sheet.Cell("C4").Value = "no es precio";
        });

        var result = PriceListFileParser.Parse(content, "lista.xlsx");

        Assert.Equal(3, result.Rows.Count);
        Assert.Null(result.Rows[0].Error);
        Assert.Equal("Precio vacío.", result.Rows[1].Error);
        Assert.StartsWith("Precio inválido:", result.Rows[2].Error);
    }

    [Fact]
    public void Parse_Xls_IsRejectedWithClearMessage()
    {
        var exception = Assert.Throws<NotSupportedException>(
            () => PriceListFileParser.Parse([1, 2, 3], "lista.xls"));

        Assert.Contains(".xls", exception.Message);
    }

    [Fact]
    public void Parse_WithoutRecognizableHeader_Throws()
    {
        var content = BuildWorkbook(workbook =>
        {
            var sheet = workbook.AddWorksheet("Hoja1");
            sheet.Cell("A1").Value = "Hola";
            sheet.Cell("B1").Value = "Mundo";
        });

        var exception = Assert.Throws<InvalidDataException>(
            () => PriceListFileParser.Parse(content, "lista.xlsx"));

        Assert.Contains("encabezado", exception.Message);
    }

    private static byte[] BuildWorkbook(Action<XLWorkbook> build)
    {
        using var workbook = new XLWorkbook();
        build(workbook);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }
}
