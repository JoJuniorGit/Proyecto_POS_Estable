using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual del diálogo Configuración de Servidor POS: shell Enterprise,
/// visibilidad por modo y bindings/comandos existentes.
/// </summary>
public class ServerConnectionDialogUiTests
{
    private static string ResolveDialog()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "ServerConnectionDialog.xaml");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/ServerConnectionDialog.xaml.");
    }

    [Fact]
    public void Dialog_UsesTheEnterpriseShellWithoutFixedHeight()
    {
        var xaml = ResolveDialog();

        Assert.Contains("Width=\"580\" MinWidth=\"540\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"Height\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Height=\"610\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#5E35B1", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("#673AB7", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"#FFFFFF\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"12\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Margin=\"24,18,24,12\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F8FAFC\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,0,0,1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"24,16\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Padding=\"24,14\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_PreservesBindingsAndCommands()
    {
        var xaml = ResolveDialog();

        Assert.Contains("Command=\"{Binding TestConnectionCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding ScanNetworkCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding SaveAndConnectCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ServerAddress, UpdateSourceTrigger=PropertyChanged}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding DiscoveredServers}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SelectedItem=\"{Binding SelectedServer}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsLocalServerMode, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("IsChecked=\"{Binding IsRemoteServerMode, Mode=TwoWay}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding TestResultMessage}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding StatusMessage}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding ErrorMessage}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"Cancel_Click\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_AdaptsDiscoveryControlsToTheSelectedMode()
    {
        var xaml = ResolveDialog();

        Assert.Contains("Visibility=\"{Binding IsLocalServerMode, Converter={StaticResource InverseBooleanToVisibilityConverter}}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"{Binding IsRemoteServerMode, Converter={StaticResource BooleanToVisibilityConverter}}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Esta máquina operará como servidor local.\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Servidores detectados en la red\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"No se han detectado servidores en la red\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Pulse «Buscar en Red» para escanear cajas principales activas.\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Caja Principal / Esta Máquina\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Terminal Secundaria / Satélite\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#F5F3FF\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#6D28D9\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Value=\"#C4B5FD\"", xaml, StringComparison.Ordinal);
    }
}
