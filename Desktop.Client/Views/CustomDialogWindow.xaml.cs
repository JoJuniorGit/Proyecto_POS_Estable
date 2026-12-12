using System;
using System.Windows;
using System.Windows.Media;
using MaterialDesignThemes.Wpf;

namespace Desktop.Client.Views;

public enum CustomDialogType
{
    Confirm,
    Info,
    Warning,
    Error
}

public partial class CustomDialogWindow : Window
{
    // "Anulación" se incluye además de "Anular" porque la galería y los confirm reales usan el
    // sustantivo ("Confirmar anulación"), que no contiene la subcadena del verbo.
    private static readonly string[] DestructiveConfirmKeywords = { "Anular", "Anulación", "Eliminar", "Descartar" };

    private bool _focusNoOnLoad;

    public CustomDialogWindow(string title, string message, CustomDialogType dialogType, bool isDestructive = false)
    {
        InitializeComponent();
        DataContext = new { Title = title, Message = message };

        ConfigureWindowOwner();
        ConfigureDialog(title, dialogType, isDestructive);
        Loaded += OnLoaded;
    }

    /// <summary>Indica si el diálogo se renderiza con la variante destructiva (badge rojo y CTA de peligro).</summary>
    public bool IsDestructive { get; private set; }

    private void ConfigureWindowOwner()
    {
        // Application.Current es estático por proceso: si otro huésped (tests, host secundario)
        // lo creó en un hilo distinto, leer MainWindow lanza VerifyAccess. El owner solo aplica
        // cuando este hilo tiene acceso al dispatcher de la aplicación.
        var application = Application.Current;
        if (application != null
            && application.Dispatcher.CheckAccess()
            && application.MainWindow is { IsVisible: true } mainWindow)
        {
            Owner = mainWindow;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            return;
        }

        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private void ConfigureDialog(string title, CustomDialogType dialogType, bool isDestructive)
    {
        IsDestructive = ResolveDestructive(title, dialogType, isDestructive);

        // Hook de automatización E2E: permite detectar diálogos de error por tipo sin acoplarse al título.
        System.Windows.Automation.AutomationProperties.SetAutomationId(this, $"CustomDialogWindow_{dialogType}");

        switch (dialogType)
        {
            case CustomDialogType.Confirm:
                if (IsDestructive)
                {
                    ApplyBadge("#FEF2F2", "#FECACA", PackIconKind.AlertCircleOutline, "#DC2626");
                    BtnYes.Style = (Style)FindResource("DialogDangerButtonStyle");
                    _focusNoOnLoad = true;
                }
                else
                {
                    ApplyBadge("#F5F3FF", "#DDD6FE", PackIconKind.HelpCircleOutline, "#6D28D9");
                }

                BtnYes.Content = "Sí";
                BtnYes.MinWidth = 96;
                BtnNo.MinWidth = 96;
                BtnNo.Visibility = Visibility.Visible;
                break;

            case CustomDialogType.Info:
                ApplyBadge("#EFF6FF", "#BFDBFE", PackIconKind.InformationOutline, "#2563EB");
                ConfigureSingleAction();
                break;

            case CustomDialogType.Warning:
                ApplyBadge("#FFFBEB", "#FDE68A", PackIconKind.AlertCircleOutline, "#D97706");
                ConfigureSingleAction();
                break;

            case CustomDialogType.Error:
                ApplyBadge("#FEF2F2", "#FECACA", PackIconKind.AlertCircleOutline, "#DC2626");
                ConfigureSingleAction();
                break;
        }
    }

    /// <summary>
    /// Regla explícita de peligro: <see cref="CustomDialogType.Error"/> siempre es destructivo y una
    /// confirmación lo es por el flag <c>isDestructive</c> o por título (Anular/Eliminar/Descartar,
    /// sin distinguir mayúsculas), de modo que ningún llamador existente debe cambiar.
    /// </summary>
    private static bool ResolveDestructive(string title, CustomDialogType dialogType, bool isDestructive)
    {
        if (isDestructive || dialogType == CustomDialogType.Error)
        {
            return true;
        }

        return dialogType == CustomDialogType.Confirm
            && title is not null
            && Array.Exists(DestructiveConfirmKeywords, keyword => title.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyBadge(string background, string border, PackIconKind kind, string foreground)
    {
        DialogBadge.Background = CreateBrush(background);
        DialogBadge.BorderBrush = CreateBrush(border);
        DialogIcon.Kind = kind;
        DialogIcon.Foreground = CreateBrush(foreground);
    }

    private static SolidColorBrush CreateBrush(string hex)
        => new((Color)ColorConverter.ConvertFromString(hex));

    private void ConfigureSingleAction()
    {
        BtnYes.Content = "Aceptar";
        BtnYes.MinWidth = 104;
        BtnNo.Visibility = Visibility.Collapsed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_focusNoOnLoad)
        {
            _focusNoOnLoad = false;
            BtnNo.Focus();
        }
    }

    private void BtnYes_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void BtnNo_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
