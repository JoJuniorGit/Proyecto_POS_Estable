using System;
using System.IO;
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

        Assert.DoesNotContain("PendingPickups_RowDeliverButton", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PendingPickups_MoreActions", source, StringComparison.Ordinal);
        Assert.DoesNotContain("PickupContextMenuStyle", source, StringComparison.Ordinal);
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
