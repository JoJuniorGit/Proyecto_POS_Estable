using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Regression contract for the CxC payment allocation selector: only the active segment keeps
/// the violet fill and the hover must never turn the selected segment white.
/// </summary>
public sealed class CreditPaymentDialogUiTests
{
    [Fact]
    public void AllocationSelector_HoverOnlyAffectsTheUnselectedSegment()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("AutomationProperties.AutomationId=\"CreditPayment_FifoMode\"", source, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditPayment_ExplicitMode\"", source, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Tag\" Value=\"False\"/>", source, StringComparison.Ordinal);
        Assert.Contains("<MultiTrigger>", source, StringComparison.Ordinal);
        Assert.Contains("<Condition Property=\"IsMouseOver\" Value=\"True\"/>", source, StringComparison.Ordinal);
        Assert.Contains("<Condition Property=\"Tag\" Value=\"False\"/>", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsFifoAllocation}\" Value=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsExplicitAllocation}\" Value=\"True\"", source, StringComparison.Ordinal);

        var selectedTags = source.Split("<Setter Property=\"Tag\" Value=\"True\"/>", StringSplitOptions.None).Length - 1;
        Assert.True(selectedTags >= 2, "Both allocation triggers must mark their selected segment.");
    }

    [Fact]
    public void Footer_GroupsCancelLeftOfConfirmOnTheRight_WithTenPixelGap()
    {
        var source = File.ReadAllText(ResolveViewPath());

        var footerStart = source.IndexOf("<!-- BANDA 6b: PIE FIJO -->", StringComparison.Ordinal);
        var footerEnd = source.IndexOf("<shared:OrderDetailSlideOverControl", StringComparison.Ordinal);
        Assert.True(footerStart >= 0 && footerEnd > footerStart, "No se pudo aislar el pie del diálogo.");

        var footer = source[footerStart..footerEnd];

        Assert.Contains("<StackPanel Orientation=\"Horizontal\" HorizontalAlignment=\"Right\">", footer, StringComparison.Ordinal);
        Assert.DoesNotContain("HorizontalAlignment=\"Left\"", footer, StringComparison.Ordinal);

        var cancelIndex = footer.IndexOf("AutomationProperties.AutomationId=\"CreditPayment_CancelButton\"", StringComparison.Ordinal);
        var confirmIndex = footer.IndexOf("AutomationProperties.AutomationId=\"CreditPayment_ConfirmButton\"", StringComparison.Ordinal);
        Assert.True(cancelIndex >= 0 && confirmIndex > cancelIndex, "Cancelar debe quedar inmediatamente a la izquierda de Registrar Abono.");

        var cancelButton = footer[cancelIndex..confirmIndex];
        Assert.Contains("Margin=\"0,0,10,0\"", cancelButton, StringComparison.Ordinal);

        Assert.Contains("Command=\"{Binding CloseCommand}\"", footer, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ConfirmCommand}\"", footer, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanConfirm}\"", footer, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding IsProcessing, Converter={StaticResource InverseBooleanConverter}}\"", footer, StringComparison.Ordinal);
        Assert.Contains("materialDesign:ButtonProgressAssist.IsIndicatorVisible=\"{Binding IsProcessing}\"", footer, StringComparison.Ordinal);
    }

    [Fact]
    public void View_KeepsZeroDropShadowEffects()
    {
        var source = File.ReadAllText(ResolveViewPath());
        var count = source.Split("DropShadowEffect", StringSplitOptions.None).Length - 1;
        Assert.Equal(0, count);
    }

    private static string ResolveViewPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "CreditPaymentDialog.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/CreditPaymentDialog.xaml.");
    }
}
