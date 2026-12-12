using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Resumen del modal de edición de pedidos guardados: un único Total equivalente al saldo
/// restante, sin "Total anterior" ni badges de delta.
/// </summary>
public class EditSaleDialogUiTests
{
    [Fact]
    public void Summary_HasOnlyTotalBoundToRemainingBalance()
    {
        var xaml = File.ReadAllText(ResolveFile("EditSaleDialog.xaml"));

        Assert.Contains("<TextBlock Text=\"TOTAL\"", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding RemainingBsS", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding RemainingUsd", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TOTAL ANTERIOR", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SALDO RESTANTE", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{Binding OriginalTotalBsS", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{Binding OriginalTotalUsd", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("YA ABONADO", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TotalPaidBsS", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TotalPaidUsd", xaml, StringComparison.Ordinal);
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
