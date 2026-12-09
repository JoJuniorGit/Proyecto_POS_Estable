using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using Desktop.Client.Helpers;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class PairingQrDialog : Window
{
    private readonly PairingQrViewModel _viewModel;

    public PairingQrDialog(PairingQrViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.RequestClipboardCopy += OnRequestClipboardCopy;

        Loaded += (s, e) =>
        {
            _ = InitializeAndRenderAsync();
        };

        Closed += (s, e) =>
        {
            _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
            _viewModel.RequestClipboardCopy -= OnRequestClipboardCopy;
            (DataContext as IDisposable)?.Dispose();
        };
    }

    private void OnRequestClipboardCopy(string textToCopy)
    {
        try
        {
            Clipboard.SetText(textToCopy);
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogWarning($"[PairingQrDialog] Error al copiar al portapapeles: {ex.Message}");
        }
    }

    private async Task InitializeAndRenderAsync()
    {
        try
        {
            await _viewModel.InitializeAsync();
            RenderQrCode();
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogWarning($"[PairingQrDialog] Error al inicializar el código QR de emparejamiento: {ex.Message}");
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PairingQrViewModel.QrPayload) ||
            e.PropertyName == nameof(PairingQrViewModel.FullUrl))
        {
            RenderQrCode();
        }
    }

    private void RenderQrCode()
    {
        if (!string.IsNullOrWhiteSpace(_viewModel.QrPayload))
        {
            // 220x220 coincides 1:1 with the QR card content at 96 DPI, keeping modules crisp.
            var qrImage = QrCodeHelper.GenerateQrBitmap(_viewModel.QrPayload, 220, 220);
            if (qrImage != null)
            {
                QrImageControl.Source = qrImage;
            }
        }
    }

    private async void RevokeDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ViewModels.SyncDeviceItem device })
        {
            return;
        }

        var confirmation = MessageBox.Show(
            $"¿Revocar el dispositivo '{device.Name}'? Dejará de sincronizar y necesitará un código nuevo para volver a vincularse.",
            "Revocar dispositivo",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        await _viewModel.RevokeDeviceAsync(device);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
