using System.Windows;
using Desktop.Client.Services;

namespace Desktop.Client.Views;

/// <summary>
/// 15C/S8: confirmación explícita del primer contacto TLS con un servidor de la LAN.
/// Solo un clic en "Confiar y conectar" autoriza el pin DPAPI; cancelar no persiste nada.
/// </summary>
public partial class CertificateTrustDialog : Window
{
    public CertificateTrustDialog(CertificatePromptInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        InitializeComponent();
        DataContext = info;
    }

    private void Trust_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
