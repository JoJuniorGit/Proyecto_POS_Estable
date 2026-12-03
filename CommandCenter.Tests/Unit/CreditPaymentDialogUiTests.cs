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
