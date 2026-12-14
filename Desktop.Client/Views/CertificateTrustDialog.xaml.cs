using System.Windows;
using Desktop.Client.Services;

namespace Desktop.Client.Views;

/// <summary>
/// 15C/S8: confirmación explícita del primer contacto TLS con un servidor de la LAN.
/// Solo un clic en "Confiar y conectar" autoriza el pin DPAPI; cancelar no persiste nada.
/// </summary>
public partial class CertificateTrustDialog : Window
{
    private const int ThumbprintPairsPerLine = 16;

    public CertificateTrustDialog(CertificatePromptInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        InitializeComponent();
        DataContext = info;

        // La huella no contiene espacios y el wrap de WPF depende del ancho disponible; el corte
        // explícito a 16 pares garantiza dos líneas legibles en cualquier DPI o ancho de ventana.
        ThumbprintText.Text = FormatThumbprintForDisplay(info.ThumbprintFormatted);
    }

    private static string FormatThumbprintForDisplay(string thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return string.Empty;
        }

        string[] pairs = thumbprint.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (pairs.Length != ThumbprintPairsPerLine * 2)
        {
            return thumbprint;
        }

        return string.Join(':', pairs[..ThumbprintPairsPerLine])
            + Environment.NewLine
            + string.Join(':', pairs[ThumbprintPairsPerLine..]);
    }

    private void Trust_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
