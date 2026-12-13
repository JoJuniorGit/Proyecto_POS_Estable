using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Tabla de artículos retornables sin columna CUSTODIA: la separación por origen se resuelve con
/// filas Entregado / En custodia y se conservan SUBTOTAL HIST. y ACCIÓN (Máx por fila).
/// </summary>
public class RegisterReturnDialogUiTests
{
    [Fact]
    public void ReturnTable_RemovesCustodySubtotalAndActionColumns()
    {
        var xaml = File.ReadAllText(ResolveFile());

        Assert.DoesNotContain("Header=\"CUSTODIA\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"SUBTOTAL HIST.\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"ACCIÓN\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CustodyQtyStepperStyle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ReturnTableHeaderCustodyStyle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SubtotalTextStyle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ReturnTableHeaderRightStyle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("LineSubtotalDisplay", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("FillMaxCommand", xaml, StringComparison.Ordinal);

        Assert.Contains("Header=\"PRODUCTO\" Width=\"*\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"DISP.\" Width=\"0.25*\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"EN BUEN EST.\" Width=\"0.55*\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"MAL ESTADO\" Width=\"0.55*\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ScrollViewer.HorizontalScrollBarVisibility=\"Disabled\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnTable_BindsSplitRowsAndKeepsSteppersComplete()
    {
        var xaml = File.ReadAllText(ResolveFile());

        Assert.Contains("ItemsSource=\"{Binding Rows}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ReturnMainQtyStepperStyle", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"EN BUEN EST.\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"116\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnTable_ShowsCustodyFeedbackAndDisablesMerma()
    {
        var xaml = File.ReadAllText(ResolveFile());

        Assert.Contains("{Binding OriginLabel}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding MermaEnabled", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding MermaUnavailableTooltip}", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding ImpactSummary}", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnQuantityInputs_OnlyAcceptDecimalsForFractionalProducts()
    {
        var xaml = File.ReadAllText(ResolveFile());

        // Dos editores por fila: cantidad principal y merma (la merma se oculta en custodia).
        Assert.Equal(2, CountOccurrences(xaml, "QuantityInputBehavior.IsEnabled=\"True\""));
        Assert.Equal(2, CountOccurrences(xaml, "QuantityInputBehavior.AllowDecimals=\"{Binding IsFractional}\""));
        Assert.Equal(2, CountOccurrences(xaml, "QuantityInputBehavior.MaxDecimalPlaces=\"3\""));
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ResolveFile()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "RegisterReturnDialog.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/RegisterReturnDialog.xaml.");
    }
}
