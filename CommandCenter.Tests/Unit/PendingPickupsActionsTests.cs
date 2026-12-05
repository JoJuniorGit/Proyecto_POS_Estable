using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Retiros Pendientes exposes a single row action ("Ver detalle", eye icon) and moves the
/// custody operations (partial delivery, full delivery and copy phone) into the detail drawer.
/// </summary>
public sealed class PendingPickupsActionsTests
{
    [Fact]
    public void ListRows_ExposeOnlyTheEyeDetailAction()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("AutomationProperties.AutomationId=\"PendingPickups_ViewButton\"", source, StringComparison.Ordinal);
        Assert.Contains("Kind=\"EyeOutline\"", source, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Ver detalle\"", source, StringComparison.Ordinal);
        Assert.Matches(
            new Regex("AutomationProperties\\.AutomationId=\"PendingPickups_ViewButton\"[\\s\\S]{0,400}Margin=\"0,0,8,0\""),
            source);

        Assert.DoesNotContain("PendingPickups_RowDeliverButton", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingPickups_MoreActions", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PickupContextMenuStyle", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Grid_UnifiesOrderAndDateAndRemovesTheValueColumn()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("Header=\"PEDIDO / FECHA\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ShortInvoiceLabel}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding DateShortDisplay}\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("Header=\"N° FACTURA\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"FECHA PAGO\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"VALOR\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding AgeLabel}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Text=\"{Binding TimeShortDisplay}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingValueBsS", source, StringComparison.Ordinal);
    }

    [Fact]
    public void DetailDrawer_ExposesEveryCustodyAction()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("DetailPartialDeliveryCommand", source, StringComparison.Ordinal);
        Assert.Contains("DetailDeliverAllCommand", source, StringComparison.Ordinal);
        Assert.Contains("CopyDetailPhoneCommand", source, StringComparison.Ordinal);
    }

    private static string ResolveViewPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "PendingPickupsView.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/PendingPickupsView.xaml.");
    }
}
