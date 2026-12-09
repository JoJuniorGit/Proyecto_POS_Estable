using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual de Configuración → Métodos de Pago y Caja: campos de comisión con
/// respiración interna, validación inline, tabla con encabezados alineados y píldoras centradas.
/// </summary>
public class SettingsPaymentsUiTests
{
    private static string ResolveView(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }

    [Fact]
    public void CommissionFields_UseTheDedicatedStrictEditorAndInlineErrors()
    {
        var xaml = ResolveView("SettingsView.xaml");
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Equal(2, CountOccurrences(xaml, "behaviors:PercentageInputBehavior.IsEnabled=\"True\""));
        Assert.Contains("Tag=\"{Binding HasTransferCommissionError}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Tag=\"{Binding HasCashCommissionError}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding TransferCommissionError}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding CashCommissionError}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"✓ Guardado\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsCashAdvanceCommissionSaved", xaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"18,0\"", xaml, StringComparison.Ordinal);

        Assert.Contains("x:Key=\"SettingsCommissionFieldFrameStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("Height\" Value=\"40\"", styles, StringComparison.Ordinal);
        Assert.Contains("BorderBrush\" Value=\"#94A3B8\"", styles, StringComparison.Ordinal);
        Assert.Contains("BorderThickness\" Value=\"1.2\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"#6D28D9\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"#DC2626\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SettingsCommissionTextBoxStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"12,0,10,0\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"14\"", styles, StringComparison.Ordinal);
        Assert.Contains("Property=\"Typography.NumeralAlignment\" Value=\"Tabular\"", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void PaymentMethodsTable_UsesTheCompactCenteredHeaderAndRowContract()
    {
        var xaml = ResolveView("SettingsView.xaml");
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Contains("ColumnHeaderHeight=\"36\"", xaml, StringComparison.Ordinal);
        Assert.Contains("RowHeight=\"44\" MinRowHeight=\"44\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ColumnHeaderStyle=\"{StaticResource SettingsPaymentsTableHeaderStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("HeaderStyle=\"{StaticResource SettingsPaymentsTableHeaderLeftStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"ACCIONES\"", xaml, StringComparison.Ordinal);

        Assert.Contains("x:Key=\"SettingsPaymentsTableHeaderStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("FontSize\" Value=\"11\"", styles, StringComparison.Ordinal);
        Assert.Contains("FontWeight\" Value=\"Bold\"", styles, StringComparison.Ordinal);
        Assert.Contains("Foreground\" Value=\"#475569\"", styles, StringComparison.Ordinal);
        Assert.Contains("HorizontalContentAlignment\" Value=\"Center\"", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void PaymentMethodPills_UseTheSharedStadiumGeometryAndPalette()
    {
        var xaml = ResolveView("SettingsView.xaml");
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Contains("x:Key=\"SettingsPillStyle\" TargetType=\"Border\"", styles, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Height\" Value=\"26\"/>", styles, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"CornerRadius\" Value=\"13\"/>", styles, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Padding\" Value=\"12,0\"/>", styles, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SettingsPillTextStyle\" TargetType=\"TextBlock\"", styles, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"FontSize\" Value=\"11.5\"/>", styles, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"TextAlignment\" Value=\"Center\"/>", styles, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"LineStackingStrategy\" Value=\"BlockLineHeight\"/>", styles, StringComparison.Ordinal);

        Assert.Contains("BasedOn=\"{StaticResource SettingsPillStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BasedOn=\"{StaticResource SettingsPillTextStyle}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CornerRadius=\"999\"", xaml, StringComparison.Ordinal);

        Assert.Contains("Value=\"#F1F5F9\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#CBD5E1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#334155\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#DCFCE7\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#BBF7D0\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#15803D\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#F5F3FF\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#DDD6FE\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#6D28D9\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#EFF6FF\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#BFDBFE\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#1D4ED8\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void PaymentMethodRows_UseTheLightweightToggleAndCompactActionButtons()
    {
        var xaml = ResolveView("SettingsView.xaml");
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Contains("Style=\"{StaticResource SettingsPosToggleSwitchStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BasedOn=\"{StaticResource SettingsOrderIconButtonStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource SettingsEditIconButtonStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource SettingsDeleteIconButtonStyle}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Editar método\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Eliminar método\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"6,0,0,0\"", xaml, StringComparison.Ordinal);

        Assert.Contains("Width\" Value=\"40\"", styles, StringComparison.Ordinal);
        Assert.Contains("Height\" Value=\"22\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"Track\" Background=\"#CBD5E1\"", styles, StringComparison.Ordinal);
        Assert.Contains("TargetName=\"Track\" Property=\"Background\" Value=\"#6D28D9\"", styles, StringComparison.Ordinal);
        Assert.Contains("Width=\"16\" Height=\"16\" Background=\"#FFFFFF\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SettingsEditIconButtonStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SettingsDeleteIconButtonStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"#FEF2F2\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"#DC2626\"", styles, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
