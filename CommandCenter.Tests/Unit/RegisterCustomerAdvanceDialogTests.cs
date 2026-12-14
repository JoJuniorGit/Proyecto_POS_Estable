using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 27-registrar-anticipo: el monto recibe el placeholder 0,00 (#94A3B8) con la misma mecánica que
/// cierre de caja y devolución de avance. Es una regla de layout sin runner propio; se fija por
/// estructura y se conservan los bindings existentes del monto y del símbolo de moneda.
/// </summary>
public class RegisterCustomerAdvanceDialogTests
{
    [Fact]
    public void AmountInput_ShowsZeroPlaceholderOnlyWhileEmpty()
    {
        var source = File.ReadAllText(ResolveFile("RegisterCustomerAdvanceDialog.xaml"));

        Assert.Contains("Text=\"0,00\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#94A3B8\"", source, StringComparison.Ordinal);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);
        Assert.Contains("<DataTrigger Binding=\"{Binding AmountText}\" Value=\"\">", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding AmountText, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding SelectedMethodSymbol}\"", source, StringComparison.Ordinal);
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
