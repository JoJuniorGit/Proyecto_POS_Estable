using System;
using System.IO;
using System.Text.RegularExpressions;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato de validación y de superficie del diálogo 46-devolucion-credito: cantidades por tipo
/// de producto, copia vigente del servidor y controles identificables sin instanciar la ventana.
/// </summary>
public class CreditReturnDialogUiTests
{
    private static CreditReturnLineViewModel Line(bool isFractional, decimal soldQuantity)
        => new(new SaleItemDto
        {
            Id = 1,
            ProductId = 1,
            ProductName = "Producto",
            Quantity = soldQuantity,
            IsFractional = isFractional,
            UnitOfMeasure = isFractional ? UnitOfMeasureType.Kg : UnitOfMeasureType.Und,
            UnitPrice = 10m
        });

    [Fact]
    public void UnitProduct_BlocksDecimalSeparatorPasteAndFractionalText()
    {
        var line = Line(isFractional: false, soldQuantity: 2m);

        Assert.False(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "1.5", line));
        Assert.False(CreditReturnDialog.IsQuantityChangeAllowed("1", 1, 0, ".", line));
        Assert.False(CreditReturnDialog.IsQuantityChangeAllowed("1", 1, 0, ",", line));
        Assert.True(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "2", line));
    }

    [Fact]
    public void FractionalProduct_AcceptsDecimalSeparatorsWithinTheExistingPrecision()
    {
        var line = Line(isFractional: true, soldQuantity: 2m);

        Assert.True(CreditReturnDialog.IsQuantityChangeAllowed("1", 1, 0, ".", line));
        Assert.True(CreditReturnDialog.IsQuantityChangeAllowed("1", 1, 0, ",", line));
        Assert.True(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "1.5", line));
        Assert.False(CreditReturnDialog.IsQuantityChangeAllowed("1.234", 5, 0, "5", line));
    }

    [Fact]
    public void CandidateAboveSoldQuantity_IsBlockedForBothProductTypes()
    {
        var unit = Line(isFractional: false, soldQuantity: 2m);
        var fractional = Line(isFractional: true, soldQuantity: 1.5m);

        Assert.False(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "3", unit));
        Assert.True(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "2", unit));
        Assert.False(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "1.6", fractional));
        Assert.True(CreditReturnDialog.IsQuantityChangeAllowed("0", 0, 1, "1.5", fractional));
    }

    [Fact]
    public void Xaml_ReplacesTheOverpagoCopyWithTheServerBaseContract()
    {
        var xaml = Resolve("CreditReturnDialog.xaml");

        Assert.DoesNotContain("overpago", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "El valor devuelto y el reembolso del excedente pagado los calcula el servidor sobre la base efectiva. La caja solo reintegra el monto efectivamente cobrado.",
            xaml,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Xaml_KeepsTheAutomationContractAndUsesNoDropShadow()
    {
        var xaml = Resolve("CreditReturnDialog.xaml");

        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Class=\"Desktop.Client.Views.CreditReturnDialog\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"620\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"440\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReturn_Lines\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReturn_QuantityInput\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReturn_ReasonInput\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReturn_CancelButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReturn_ConfirmButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ConfirmCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ButtonProgressAssist.IsIndicatorVisible=\"{Binding IsProcessing}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ButtonProgressAssist.IsIndeterminate=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ButtonProgressAssist.Value=\"-1\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Xaml_UsesTheAmberHeaderBodyCanvasReasonCounterAndFlatFooter()
    {
        var xaml = Resolve("CreditReturnDialog.xaml");

        Assert.Contains("Background=\"#FFFBEB\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#FDE68A\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,14\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F1F5F9\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxHeight=\"220\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"34\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Height=\"68\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxLength=\"500\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AcceptsReturn=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ReasonCounterDisplay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("RequestedReturnDisplay", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Registrar devolución\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cancelar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void QuantityInput_WiresTypingAndPasteThroughTheHouseFilter()
    {
        var xaml = Resolve("CreditReturnDialog.xaml");
        var codeBehind = Resolve("CreditReturnDialog.xaml.cs");

        Assert.Contains("Loaded=\"QuantityInput_Loaded\"", xaml, StringComparison.Ordinal);
        Assert.Contains("DataObject.AddPastingHandler", codeBehind, StringComparison.Ordinal);
        Assert.Contains("PreviewTextInput", codeBehind, StringComparison.Ordinal);
        Assert.Contains("e.CancelCommand()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("AdjustStockDialog.IsQuantityTextAllowed", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CheckoutViewModel.ParseAmount", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void FocusableControls_DisableTheLegacyFocusVisual()
    {
        var xaml = Resolve("CreditReturnDialog.xaml");
        var textBoxes = Regex.Matches(xaml, "<TextBox\\s[^>]*>");
        Assert.Equal(2, textBoxes.Count);
        foreach (Match textBox in textBoxes)
        {
            Assert.Contains("FocusVisualStyle=\"{x:Null}\"", textBox.Value, StringComparison.Ordinal);
        }

        Assert.Contains("Property=\"FocusVisualStyle\" Value=\"{x:Null}\"", xaml, StringComparison.Ordinal);
    }

    private static string Resolve(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
