using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Static contract for the WPF "Comisiones de Medios de Pago" redesign: the 2x3 enterprise form,
/// editable method combo, boxed DatePickers without Material underline/purple text, the composite
/// value suffix, the single-primary CTA rule, and the eight-column table with stadium pills.
/// </summary>
public class SettingsPaymentMethodFeesUiTests
{
    private const string SectionStart = "<!-- FEE-RULES-SECTION:START -->";
    private const string SectionEnd = "<!-- FEE-RULES-SECTION:END -->";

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

    private static string FeeSection()
    {
        var xaml = ResolveView("SettingsView.xaml");
        var start = xaml.IndexOf(SectionStart, StringComparison.Ordinal);
        var end = xaml.IndexOf(SectionEnd, StringComparison.Ordinal);

        Assert.True(start >= 0 && end > start, "La sección de comisiones debe estar delimitada por sus marcadores.");
        return xaml[(start + SectionStart.Length)..end];
    }

    [Fact]
    public void FeeForm_UsesTheTwoRowEnterpriseCard()
    {
        var section = FeeSection();

        Assert.Contains("Background=\"#F8FAFC\"", section, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", section, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"1\"", section, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"10\"", section, StringComparison.Ordinal);
        Assert.Contains("Padding=\"18,16\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding FeeRuleFormTitle}\"", section, StringComparison.Ordinal);

        Assert.Contains("Text=\"Método de pago\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"Tipo de comisión\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding FeeValueLabel}\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"Moneda\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"Vigente desde\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"Vigente hasta (opcional)\"", section, StringComparison.Ordinal);

        Assert.Contains("Width=\"1.5*\"", section, StringComparison.Ordinal);
        Assert.Contains("Width=\"0.9*\"", section, StringComparison.Ordinal);
        Assert.True(
            CountOccurrences(section, "Width=\"1*\"") >= 3,
            "Las filas deben exponer las columnas 1.5*/1*/0.9* y 1*/1*/1*.");
    }

    [Fact]
    public void MethodField_IsAnEditableSuggestionComboAndReadOnlyOnEdit()
    {
        var section = FeeSection();
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Contains("ItemsSource=\"{Binding FeeMethodSuggestions}\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding FeePaymentMethodName, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}\"", section, StringComparison.Ordinal);
        Assert.Contains("IsEditable=\"True\"", section, StringComparison.Ordinal);
        Assert.Contains("StaysOpenOnEdit=\"True\"", section, StringComparison.Ordinal);
        Assert.Contains("Converter={StaticResource InverseBooleanToVisibilityConverter}", section, StringComparison.Ordinal);
        Assert.Contains("El método no se puede cambiar mientras se edita la regla.", section, StringComparison.Ordinal);

        Assert.Contains("x:Key=\"SettingsFeeEditableComboBoxStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PART_EditableTextBox\"", styles, StringComparison.Ordinal);
        Assert.Contains("Seleccione o escriba un método nuevo", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void DatePickers_UseTheEnterpriseBoxWithoutMaterialUnderlineOrPurpleText()
    {
        var section = FeeSection();
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Equal(2, CountOccurrences(section, "Style=\"{StaticResource SettingsFeeDatePickerStyle}\""));
        Assert.Contains("Tag=\"Sin vencimiento\"", section, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlinedDatePicker", section, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignFloatingHintDatePicker", section, StringComparison.Ordinal);

        Assert.Contains("x:Key=\"SettingsFeeDatePickerStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Key=\"SettingsFeeDatePickerTextBoxStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PART_TextBox\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PART_Popup\"", styles, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PART_Calendar\"", styles, StringComparison.Ordinal);
        Assert.Contains("Kind=\"CalendarOutline\"", styles, StringComparison.Ordinal);
        Assert.Contains("RelativeSource AncestorType=DatePicker", styles, StringComparison.Ordinal);
    }

    [Fact]
    public void ValueField_IsACompositeSuffixBoxWithStrictDecimalInput()
    {
        var section = FeeSection();

        Assert.DoesNotContain("<UniformGrid Rows=\"1\">", section, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(section, "Property=\"Grid.ColumnSpan\" Value=\"2\""));
        Assert.Contains("Width=\"44\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding FeeValueSuffix}\"", section, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding FeeFixedSuffix}\"", section, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(section, "behaviors:StrictDecimalInputBehavior.IsEnabled=\"True\""));
        Assert.Contains("Tag=\"{Binding FeeValueHasError}\"", section, StringComparison.Ordinal);
        Assert.Contains("Tag=\"{Binding FeeMethodNameHasError}\"", section, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(section, "Tag=\"{Binding FeeDateHasError}\""));
        Assert.Contains("Text=\"{Binding FeeRuleValidationMessage}\"", section, StringComparison.Ordinal);
    }

    [Fact]
    public void HeaderCta_LeavesGuardarReglaAsTheOnlySolidPrimaryWhenOpen()
    {
        var section = FeeSection();

        Assert.Contains("AutomationProperties.AutomationId=\"Settings_NewPaymentMethodFeeButton\"", section, StringComparison.Ordinal);
        Assert.Contains("Height=\"36\"", section, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cerrar formulario\"", section, StringComparison.Ordinal);
        Assert.Contains("Content=\"Guardar Regla\"", section, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cancelar\"", section, StringComparison.Ordinal);

        Assert.Equal(2, CountOccurrences(section, "SettingsPrimaryButtonStyle"));
        Assert.Equal(2, CountOccurrences(section, "SettingsSecondaryButtonStyle"));
        Assert.Contains(
            "Visibility=\"{Binding IsFeeRuleFormVisible, Converter={StaticResource InverseBooleanToVisibilityConverter}}\"",
            section,
            StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanSaveFeeRule}\"", section, StringComparison.Ordinal);
    }

    [Fact]
    public void RulesTable_ExposesTheEightColumnsPillsAndCompactActions()
    {
        var section = FeeSection();
        var xaml = ResolveView("SettingsView.xaml");
        var styles = ResolveView("SettingsStyles.xaml");

        Assert.Contains("CanUserAddRows=\"False\"", section, StringComparison.Ordinal);
        Assert.Contains("ColumnHeaderHeight=\"36\"", section, StringComparison.Ordinal);
        Assert.Contains("RowHeight=\"40\"", section, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"0\"", section, StringComparison.Ordinal);
        Assert.Contains("VerticalAlignment=\"Top\"", section, StringComparison.Ordinal);

        foreach (var header in new[] { "MÉTODO", "TIPO", "VALOR", "MONEDA", "DESDE", "HASTA", "ESTADO", "ACCIONES" })
        {
            Assert.Contains($"Header=\"{header}\"", section, StringComparison.Ordinal);
        }

        Assert.Contains("Width=\"1.8*\"", section, StringComparison.Ordinal);
        Assert.Contains("Width=\"0.8*\"", section, StringComparison.Ordinal);
        Assert.Contains("Width=\"0.95*\"", section, StringComparison.Ordinal);
        Assert.Contains("MinWidth=\"92\"", section, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource SettingsEditIconButtonStyle}\"", section, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource SettingsDeleteIconButtonStyle}\"", section, StringComparison.Ordinal);
        Assert.True(CountOccurrences(section, "SettingsPillStyle") >= 2);
        Assert.True(CountOccurrences(section, "SettingsPillTextStyle") >= 2);
        Assert.True(CountOccurrences(section, "Typography.NumeralAlignment=\"Tabular\"") >= 3);

        Assert.Contains("x:Key=\"SettingsPaymentsTableHeaderRightStyle\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"#FEF2F2\"", styles, StringComparison.Ordinal);
        Assert.Contains("Value=\"#DC2626\"", styles, StringComparison.Ordinal);
        Assert.DoesNotContain("CornerRadius=\"999\"", xaml, StringComparison.Ordinal);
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
