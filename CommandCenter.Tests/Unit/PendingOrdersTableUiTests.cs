using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato de la tabla WPF de Pedidos Guardados: una sola acción por fila (ojo) y ningún
/// disparador de detalle por clic de fila o expansión inline.
/// </summary>
public class PendingOrdersTableUiTests
{
    [Fact]
    public void Table_HasOnlyTheEyeActionPerRow()
    {
        var xaml = File.ReadAllText(ResolveFile("PendingOrdersView.xaml"));

        Assert.Contains("AutomationProperties.AutomationId=\"PendingOrders_ViewButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Kind=\"EyeOutline\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Ver detalle del pedido\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"0,0,14,0\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"ACCIONES\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItem=\"{Binding DetailSale, Mode=OneWay}\"", xaml, StringComparison.Ordinal);

        Assert.DoesNotContain("PendingOrders_CheckoutButton", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingOrders_MoreActions", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingOrders_EditAction", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingOrders_CancelAction", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("RowDetailsVisibilityMode=\"Visible\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("PreviewMouseLeftButtonUp", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeBehind_HasNoRowClickOrOverflowMenuHandler()
    {
        var codeBehind = File.ReadAllText(ResolveFile("PendingOrdersView.xaml.cs"));

        Assert.DoesNotContain("PendingOrdersGrid_PreviewMouseLeftButtonUp", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("MoreActionsButton_Click", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("OpenDetailCommand", codeBehind, StringComparison.Ordinal);
    }

    private static string ResolveFile(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
