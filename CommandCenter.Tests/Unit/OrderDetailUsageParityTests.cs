using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contract for the five shared order-detail usages: they all keep their bindings and delegate the
/// common chrome (including the single Cerrar button) to <c>OrderDetailSlideOverControl</c>.
/// </summary>
public class OrderDetailUsageParityTests
{
    [Fact]
    public void SalesHistory_UsesSharedControlWithReturnAndCloseBindings()
    {
        var xaml = ReadView("SalesHistoryView.xaml");

        Assert.Contains("<shared:OrderDetailSlideOverControl", xaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding IsDetailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CloseCommand=\"{Binding CloseDetailCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ReturnSelectedSaleCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"SalesHistory_ReturnButton\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"Cerrar (Esc)\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void PendingOrders_UsesSharedControlWithCancelEditAndCheckoutBindings()
    {
        var xaml = ReadView("PendingOrdersView.xaml");

        Assert.Contains("<shared:OrderDetailSlideOverControl", xaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding IsDetailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DetailCancelCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DetailEditCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DetailCheckoutCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"OrderDetail_Cancel\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"OrderDetail_Checkout\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void PendingPickups_UsesSharedControlWithCustodyActions()
    {
        var xaml = ReadView("PendingPickupsView.xaml");

        Assert.Contains("<shared:OrderDetailSlideOverControl", xaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding IsDetailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ReturnDetailPickupCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DetailPartialDeliveryCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding DetailDeliverAllCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"PendingPickups_ReturnButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"PendingPickups_DeliverAllButton\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"Cerrar (Esc)\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CreditReceivables_UsesSharedControlWithPortfolioActions()
    {
        var xaml = ReadView("CreditReceivablesView.xaml");

        Assert.Contains("<shared:OrderDetailSlideOverControl", xaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding IsOrderDetailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CloseCommand=\"{Binding CloseOrderDetailCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ReturnOrderDetailCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReceivables_DetailReturnButton\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"Cerrar (Esc)\"", SharedControlBlock(xaml), StringComparison.Ordinal);
    }

    [Fact]
    public void CreditPaymentDialog_UsesSharedControlWithoutOverridingThePaymentFlow()
    {
        var xaml = ReadView("CreditPaymentDialog.xaml");

        Assert.Contains("<shared:OrderDetailSlideOverControl", xaml, StringComparison.Ordinal);
        Assert.Contains("IsOpen=\"{Binding IsOrderDetailOpen}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CloseCommand=\"{Binding CloseOrderDetailCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ConfirmCommand}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("OrderDetailSlideOverControl.FooterActions", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"Cerrar (Esc)\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedControl_OwnsFlatChromeCompactFooterAndThemeTokens()
    {
        var xaml = ReadView("Shared/OrderDetailSlideOverControl.xaml");

        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"22,16\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Esc para cerrar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"OrderDetail_CloseFooter\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsCountLabel", xaml, StringComparison.Ordinal);
        Assert.Contains("PaymentsSection", xaml, StringComparison.Ordinal);
        Assert.Contains("SecondaryTotalRow", xaml, StringComparison.Ordinal);
        Assert.Contains("OdmAccentBrush", xaml, StringComparison.Ordinal);
    }

    private static string SharedControlBlock(string xaml)
    {
        const string opening = "<shared:OrderDetailSlideOverControl";
        const string closing = "</shared:OrderDetailSlideOverControl>";
        var start = xaml.IndexOf(opening, StringComparison.Ordinal);
        Assert.True(start >= 0, "No se encontró el control compartido.");

        var end = xaml.IndexOf(closing, start, StringComparison.Ordinal);
        if (end < 0)
        {
            end = xaml.IndexOf("/>", start, StringComparison.Ordinal);
            Assert.True(end >= 0, "No se pudo delimitar el control compartido.");
            return xaml[start..(end + 2)];
        }

        return xaml[start..(end + closing.Length)];
    }

    private static string ReadView(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", relativePath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{relativePath}.");
    }
}
