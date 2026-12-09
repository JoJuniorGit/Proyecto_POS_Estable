using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Desktop.Client.Helpers;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Enterprise UI contract for the mobile pairing dialog: three bands, a non-clipped
/// enterprise ComboBox, a crisp QR frame and a fixed security footer.
/// </summary>
public sealed class PairingQrDialogUiTests
{
    [Fact]
    public void Dialog_DeclaresTheThreeBandEnterpriseLayout()
    {
        var source = File.ReadAllText(ResolveFile("PairingQrDialog.xaml"));

        Assert.Contains("Title=\"Vincular Dispositivo Móvil / Comandera\"", source, StringComparison.Ordinal);
        Assert.Contains("Width=\"820\"", source, StringComparison.Ordinal);
        Assert.Contains("MinWidth=\"760\"", source, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"WidthAndHeight\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F8FAFC\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"16,16,0,0\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"0,0,16,16\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"Escanea el código QR o comparte el código de vínculo para conectar una tablet, celular o PC desde la LAN o por internet con HTTPS.\"", source, StringComparison.Ordinal);
        Assert.Contains("Escanea el código QR", source, StringComparison.Ordinal);
        Assert.Contains("Escaneo rápido", source, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AdapterSelector_UsesTheEnterpriseComboBoxWithoutClipping()
    {
        var source = File.ReadAllText(ResolveFile("PairingQrDialog.xaml"));

        Assert.Contains("Style=\"{StaticResource EnterpriseComboBoxStyle}\"", source, StringComparison.Ordinal);
        Assert.Contains("Height=\"40\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"12,0\"", source, StringComparison.Ordinal);
        Assert.Contains("VerticalContentAlignment=\"Center\"", source, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"{Binding SelectedInterface.DisplayName}\"", source, StringComparison.Ordinal);
        Assert.Contains("<ComboBox.ItemTemplate>", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding DisplayName}\"", source, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", source, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"PairingQr_AdapterCombo\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("MaterialDesignOutlinedComboBox", source, StringComparison.Ordinal);
    }

    [Fact]
    public void QrAndManualData_UseTheCrispEnterprisePresentation()
    {
        var source = File.ReadAllText(ResolveFile("PairingQrDialog.xaml"));
        var codeBehind = File.ReadAllText(ResolveFile("PairingQrDialog.xaml.cs"));

        Assert.Contains("RenderOptions.BitmapScalingMode=\"NearestNeighbor\"", source, StringComparison.Ordinal);
        Assert.Contains("SnapsToDevicePixels=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("GenerateQrBitmap(_viewModel.QrPayload, 220, 220)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("Dirección IP local", source, StringComparison.Ordinal);
        Assert.Contains("URL completa para navegador", source, StringComparison.Ordinal);
        Assert.Contains("Copiar IP", source, StringComparison.Ordinal);
        Assert.Contains("Copiar URL", source, StringComparison.Ordinal);
        Assert.Contains("✓ Copiado", source, StringComparison.Ordinal);
        Assert.Contains("Width\" Value=\"116\"", source, StringComparison.Ordinal);
        Assert.Contains("Height\" Value=\"34\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness\" Value=\"1.2\"", source, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle\" Value=\"{x:Null}\"", source, StringComparison.Ordinal);
        Assert.Contains("PairingFooterCloseButtonStyle", source, StringComparison.Ordinal);
        Assert.Contains("En la LAN, conecta el celular o tablet a la misma red Wi-Fi que esta caja.", source, StringComparison.Ordinal);
        Assert.Contains("HttpsStatusText", source, StringComparison.Ordinal);
        Assert.Contains("IsCancel=\"True\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("DropShadowEffect BlurRadius=\"8\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect BlurRadius=\"6\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ScrollViewer", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_ShowsPairingCodeRemoteEndpointAndAdminDeviceList()
    {
        var source = File.ReadAllText(ResolveFile("PairingQrDialog.xaml"));

        Assert.Contains("PairingQr_CodeCard", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding PairingCode}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding PairingCodeStatusText}\"", source, StringComparison.Ordinal);
        Assert.Contains("PairingQr_CopyCodeButton", source, StringComparison.Ordinal);
        Assert.Contains("PairingQr_RemoteEndpointRow", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding RemoteEndpoint}\"", source, StringComparison.Ordinal);
        Assert.Contains("PairingQr_CopyEndpointButton", source, StringComparison.Ordinal);
        Assert.Contains("PairingQr_DevicesCard", source, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding Devices}\"", source, StringComparison.Ordinal);
        Assert.Contains("PairingQr_RevokeDeviceButton", source, StringComparison.Ordinal);
        Assert.Contains("Click=\"RevokeDevice_Click\"", source, StringComparison.Ordinal);
        Assert.Contains("CanManageDevices", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    public void Dialog_RendersAtTargetDpiWithoutClippingTheAdapterSelector(int dpi)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var client = new HttpClient();
                using var viewModel = new PairingQrViewModel(client);
                viewModel.AvailableInterfaces.Add(new NetworkInterfaceItem
                {
                    Name = "Wi-Fi 2",
                    Description = "Intel Wi-Fi 6 AX201",
                    IpAddress = "192.168.1.36",
                    InterfaceType = "Wi-Fi",
                    IsPrimary = true
                });
                viewModel.SelectedInterface = viewModel.AvailableInterfaces[0];
                viewModel.PairingCode = "ABCD-EFGH";
                viewModel.PairingCodeExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
                viewModel.RemoteEndpoint = "https://pos.example.com";
                viewModel.Devices.Add(new SyncDeviceItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Caja 2",
                    Platform = "Windows",
                    Status = "Active",
                    LastSeenAtUtc = DateTime.UtcNow
                });
                viewModel.CanManageDevices = true;

                var dialog = new PairingQrDialog(viewModel);
                var shell = (Border)dialog.FindName("RootShell");
                var combo = (ComboBox)dialog.FindName("AdapterComboBox");
                var qrImage = (Image)dialog.FindName("QrImageControl");
                var codeCard = (Border)dialog.FindName("PairingCodeCard");
                var devicesCard = (Border)dialog.FindName("DevicesCard");

                Assert.NotNull(shell);
                Assert.NotNull(combo);
                Assert.NotNull(codeCard);
                Assert.NotNull(devicesCard);

                // Render the shell offscreen so the test never opens a window.
                dialog.Content = null;
                shell.DataContext = viewModel;
                if (qrImage is not null)
                {
                    qrImage.Source = QrCodeHelper.GenerateQrBitmap("https://192.168.1.36:5001/?paired=true&pair=TEST", 220, 220);
                }

                shell.Measure(new Size(820, double.PositiveInfinity));
                shell.Arrange(new Rect(0, 0, shell.DesiredSize.Width, shell.DesiredSize.Height));
                shell.UpdateLayout();

                // Wrap the shell so the capture includes the ambient shadow margin.
                var captureHost = new Grid
                {
                    Width = shell.DesiredSize.Width,
                    Height = shell.DesiredSize.Height,
                    Background = Brushes.Transparent
                };
                shell.Margin = new Thickness(14);
                captureHost.Children.Add(shell);
                captureHost.Measure(new Size(captureHost.Width, captureHost.Height));
                captureHost.Arrange(new Rect(0, 0, captureHost.Width, captureHost.Height));
                captureHost.UpdateLayout();

                Assert.Equal(Visibility.Visible, codeCard.Visibility);
                Assert.Equal(Visibility.Visible, devicesCard.Visibility);

                Assert.Equal(40d, combo.ActualHeight, 1);
                Assert.Equal(VerticalAlignment.Center, combo.VerticalContentAlignment);
                Assert.Equal(new Thickness(12, 0, 12, 0), combo.Padding);
                Assert.True(combo.ActualWidth > 240);
                Assert.Contains("Wi-Fi: 192.168.1.36", combo.ToolTip?.ToString());

                combo.ApplyTemplate();
                var presenter = FindVisualChild<ContentPresenter>(combo);
                Assert.NotNull(presenter);
                Assert.True(presenter!.ActualHeight <= combo.ActualHeight);

                if (Environment.GetEnvironmentVariable("PAIRING_QR_CAPTURE") == "1")
                {
                    var artifacts = Path.Combine(ResolveRepositoryRoot(), "artifacts");
                    Directory.CreateDirectory(artifacts);
                    Capture(captureHost, dpi, Path.Combine(artifacts, $"pairing-qr-{dpi}.png"));

                    viewModel.IsIpCopied = true;
                    viewModel.IsUrlCopied = true;
                    captureHost.UpdateLayout();
                    Capture(captureHost, dpi, Path.Combine(artifacts, $"pairing-qr-copied-{dpi}.png"));
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static void Capture(FrameworkElement visual, int dpi, string filePath)
    {
        var scale = dpi / 96d;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(visual.ActualWidth * scale),
            (int)Math.Ceiling(visual.ActualHeight * scale),
            dpi,
            dpi,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(filePath);
        encoder.Save(stream);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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

    private static string ResolveRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Desktop.Client"))
                && Directory.Exists(Path.Combine(current.FullName, "CommandCenter.Tests")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("No se encontró la raíz del repositorio.");
    }
}
