using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Enterprise layout contract for the product picker (26-selector-producto): four-row shell with an
/// anchored footer, responsive filter/content columns and the blind-count copy preserved.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public sealed class ProductPickerDialogLayoutUiTests
{
    [Fact]
    public void Dialog_DeclaresFourRowShellWithAnchoredFooterAndResponsiveColumns()
    {
        var source = File.ReadAllText(ResolveFile("ProductPickerDialog.xaml"));

        Assert.Contains("Width=\"1040\"", source, StringComparison.Ordinal);
        Assert.Contains("Height=\"660\"", source, StringComparison.Ordinal);
        Assert.Contains("MinWidth=\"900\"", source, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"560\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStartupLocation=\"CenterOwner\"", source, StringComparison.Ordinal);

        // La fila del footer es Auto y vive en Grid.Row="3": nunca se recorta.
        Assert.Contains("Grid.Row=\"3\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,1,0,0\"", source, StringComparison.Ordinal);

        // Filtros: buscador flexible + categoría fija de 190px + acciones compactas.
        Assert.Contains("MinWidth=\"240\"", source, StringComparison.Ordinal);
        Assert.Contains("Width=\"190\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Agregar categoría\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Buscar\"", source, StringComparison.Ordinal);

        // Contenido: 2.2* / separador / 1* sin panel fijo de 320px.
        Assert.Contains("Width=\"2.2*\"", source, StringComparison.Ordinal);
        Assert.Contains("Width=\"1*\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Width=\"320\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Width=\"960\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
    }

    [Fact]
    public void HeaderCounterAndFooter_PreserveExistingBindingsAndCommands()
    {
        var source = File.ReadAllText(ResolveFile("ProductPickerDialog.xaml"));

        Assert.Contains("Text=\"{Binding SelectionCounterText}\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"12,4\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"13\"", source, StringComparison.Ordinal);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);

        Assert.Contains("{Binding ConfirmButtonText}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding ConfirmCommand}", source, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanConfirm}\"", source, StringComparison.Ordinal);
        Assert.Contains("{Binding CancelCommand}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding SearchCommand}", source, StringComparison.Ordinal);
        Assert.Contains("{Binding AddCategoryProductsCommand}", source, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptySelectionState_UsesFormalImperativeAndWraps()
    {
        var source = File.ReadAllText(ResolveFile("ProductPickerDialog.xaml"));

        Assert.Contains(
            "Haga clic en los artículos de la izquierda para agregarlos al conteo.",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Haz clic en los artículos", source, StringComparison.Ordinal);
        Assert.Contains("TextWrapping=\"Wrap\"", source, StringComparison.Ordinal);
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
