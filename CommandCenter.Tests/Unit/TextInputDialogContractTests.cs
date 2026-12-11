using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato enterprise del modal legacy 43-entrada-texto: tres bandas, cabecera con título
/// enlazado/subtítulo opcional, input Enterprise y acciones en español con Enter conectado.
/// </summary>
public class TextInputDialogContractTests
{
    [Fact]
    public void Dialog_DeclaresTheEnterpriseThreeBandContract()
    {
        var xaml = File.ReadAllText(ResolveFile("TextInputDialog.xaml"));
        var codeBehind = File.ReadAllText(ResolveFile("TextInputDialog.xaml.cs"));

        Assert.Contains("Width=\"440\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Width=\"34\" Height=\"34\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PromptText\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SubtitleText\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"Collapsed\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Valor\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cancelar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Aceptar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsDefault=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("KeyDown=\"InputTextBox_KeyDown\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Property=\"FocusVisualStyle\" Value=\"{x:Null}\"", xaml, StringComparison.Ordinal);

        Assert.Contains("PromptText.Text = prompt;", codeBehind, StringComparison.Ordinal);
        Assert.Contains("SubtitleText.Visibility", codeBehind, StringComparison.Ordinal);
        Assert.Contains("InputTextBox.Focus();", codeBehind, StringComparison.Ordinal);
        Assert.Contains("DialogHost.CloseDialogCommand.Execute(InputTextBox.Text, this);", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Key.Enter", codeBehind, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_RemovesTheLegacyEnglishActionsAndRenderingEffects()
    {
        var xaml = File.ReadAllText(ResolveFile("TextInputDialog.xaml"));

        Assert.DoesNotContain("Content=\"CANCEL\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"OK\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CANCEL", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlinedTextBox", xaml, StringComparison.Ordinal);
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
