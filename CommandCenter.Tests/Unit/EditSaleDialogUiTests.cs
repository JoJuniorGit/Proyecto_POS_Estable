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

    [Fact]
    public void EditTable_ShowsLocalAmountsOnlyInSuggestionsAndSubtotal()
    {
        var xaml = File.ReadAllText(ResolveFile("EditSaleDialog.xaml"));

        // Sugerencias de búsqueda: solo el precio local, sin la línea USD debajo.
        Assert.DoesNotContain("{Binding PriceUSD", xaml, StringComparison.Ordinal);
        // P. UNIT. y SUBTOTAL: únicamente el monto en Bs.S de cada línea.
        Assert.Contains("{Binding UnitPriceBsS", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding SubtotalBsS", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{Binding Subtotal,", xaml, StringComparison.Ordinal);
        // El TOTAL general conserva el equivalente USD en modo Dual.
        Assert.Contains("{Binding RemainingUsd", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ManualPriceLines_LockQuantityAndKeepDeleteAvailable()
    {
        var xaml = File.ReadAllText(ResolveFile("EditSaleDialog.xaml"));

        Assert.Contains("Precio manual", xaml, StringComparison.Ordinal);
        Assert.Contains("Cantidad bloqueada por precio manual autorizado", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding IsManualPrice", xaml, StringComparison.Ordinal);
        Assert.Contains("{Binding LockedQuantityText", xaml, StringComparison.Ordinal);
        Assert.Contains("EditSale_ManualQuantityLock", xaml, StringComparison.Ordinal);
        Assert.Contains("EditSale_ManualPriceBadge", xaml, StringComparison.Ordinal);
        // Eliminar la fila sigue disponible para toda línea (incluidas las bloqueadas).
        Assert.Contains("{Binding RemoveItemCommand}", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyboardHints_AreCompactAndDoNotChangeTheTableContract()
    {
        var xaml = File.ReadAllText(ResolveFile("EditSaleDialog.xaml"));

        Assert.Contains("Buscar producto por nombre o código (F2)", xaml, StringComparison.Ordinal);
        Assert.Contains("Cancelar (F8)", xaml, StringComparison.Ordinal);
        Assert.Contains("Guardar cambios (F4)", xaml, StringComparison.Ordinal);
        Assert.Contains("↑/↓ · +/− · Supr", xaml, StringComparison.Ordinal);
        // La densidad de la tabla se conserva.
        Assert.Contains("RowHeight=\"56\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ColumnHeaderHeight=\"40\"", xaml, StringComparison.Ordinal);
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
