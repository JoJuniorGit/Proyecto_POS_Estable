using System;
using System.IO;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual del modal WPF "35-bloqueo-version": marco neutro, cabecera roja suave,
/// tarjeta comparativa de versiones y pie anclado con la acción secundaria a la izquierda.
/// Los tests de URL segura viven en <see cref="VersionLockoutUrlGuardTests"/>.
/// </summary>
public class VersionLockoutDialogUiTests
{
    [Fact]
    public void Dialog_DeclaresEnterpriseShellAndPreservesVersionBindings()
    {
        var source = File.ReadAllText(ResolveView("VersionLockoutDialog.xaml"));

        Assert.Contains("Width=\"520\"", source, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"Height\"", source, StringComparison.Ordinal);
        Assert.Contains("ResizeMode=\"NoResize\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStartupLocation=\"CenterOwner\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,16\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F1F5F9\"", source, StringComparison.Ordinal);

        // Los valores de versión y el mensaje principal provienen del ViewModel, no del XAML.
        Assert.Contains("Text=\"{Binding StatusMessage}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding CurrentVersion}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding MinimumClientVersion}\"", source, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding StartUpdateCommand}\"", source, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ExitAppCommand}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("0.1.0", source, StringComparison.Ordinal);
        Assert.DoesNotContain("0.2.0", source, StringComparison.Ordinal);

        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);
        Assert.Contains("Property=\"FocusVisualStyle\" Value=\"{x:Null}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_DeclaresRedSoftHeaderAndVersionComparisonCard()
    {
        var source = File.ReadAllText(ResolveView("VersionLockoutDialog.xaml"));

        Assert.Contains("Text=\"Actualización obligatoria\"", source, StringComparison.Ordinal);
        Assert.Contains("Esta terminal requiere actualizarse para conectarse de forma segura al servidor.", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#FEF2F2\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#FECACA\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#FEE2E2\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#FCA5A5\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#DC2626\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"VERSIÓN INSTALADA\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"VERSIÓN MÍNIMA REQUERIDA\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"→\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F8FAFC\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#047857\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_FooterPutsSecondaryActionLeftOfPrimaryCta()
    {
        var source = File.ReadAllText(ResolveView("VersionLockoutDialog.xaml"));

        var secondaryIndex = source.IndexOf("Content=\"Cerrar aplicación\"", StringComparison.Ordinal);
        var primaryIndex = source.IndexOf("Content=\"Descargar actualización\"", StringComparison.Ordinal);

        Assert.True(secondaryIndex >= 0, "Falta la acción secundaria 'Cerrar aplicación'.");
        Assert.True(primaryIndex > secondaryIndex, "El CTA principal debe ir a la derecha de la acción secundaria.");
    }

    [Fact]
    public void ViewModel_FormatsInstalledAndRequiredVersionsInStatusMessage()
    {
        var vm = new VersionLockoutViewModel("0.1.0", "0.2.0", "https://updates.example.com/pos/");

        Assert.Equal(
            "Su versión instalada (0.1.0) es inferior a la requerida (0.2.0). Por favor actualice el sistema.",
            vm.StatusMessage);
    }

    private static string ResolveView(string fileName)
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
