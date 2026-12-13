using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Desktop.Client.Presentation;

namespace Desktop.Client.Views.Shared;

/// <summary>Paleta del detalle compartido; permite forzar el modo oscuro sin depender del shell.</summary>
public enum OrderDetailThemeVariant
{
    Light = 0,
    Dark = 1
}

/// <summary>
/// Shared centered order-detail modal used by Historial de Ventas, Pedidos Guardados, Retiros
/// Pendientes, Cuentas por Cobrar and the credit-payment dialog. The control owns the chrome, palette,
/// keyboard/backdrop dismissal, focus restoration and layout; callers own the projected model,
/// navigation commands and contextual footer actions.
/// </summary>
public partial class OrderDetailSlideOverControl : UserControl
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
        nameof(IsOpen),
        typeof(bool),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(false, OnIsOpenChanged));

    public static readonly DependencyProperty ModelProperty = DependencyProperty.Register(
        nameof(Model),
        typeof(OrderDetailDrawerModel),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty CloseCommandProperty = DependencyProperty.Register(
        nameof(CloseCommand),
        typeof(ICommand),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty PreviousCommandProperty = DependencyProperty.Register(
        nameof(PreviousCommand),
        typeof(ICommand),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty NextCommandProperty = DependencyProperty.Register(
        nameof(NextCommand),
        typeof(ICommand),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty CanGoPreviousProperty = DependencyProperty.Register(
        nameof(CanGoPrevious),
        typeof(bool),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty CanGoNextProperty = DependencyProperty.Register(
        nameof(CanGoNext),
        typeof(bool),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty FooterActionsProperty = DependencyProperty.Register(
        nameof(FooterActions),
        typeof(object),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty DrawerWidthProperty = DependencyProperty.Register(
        nameof(DrawerWidth),
        typeof(double),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(720d));

    public static readonly DependencyProperty BodyContentProperty = DependencyProperty.Register(
        nameof(BodyContent),
        typeof(object),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty OperatorActionContentProperty = DependencyProperty.Register(
        nameof(OperatorActionContent),
        typeof(object),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty BannerContentProperty = DependencyProperty.Register(
        nameof(BannerContent),
        typeof(object),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty OpenReturnReceiptCommandProperty = DependencyProperty.Register(
        nameof(OpenReturnReceiptCommand),
        typeof(ICommand),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty ThemeVariantProperty = DependencyProperty.Register(
        nameof(ThemeVariant),
        typeof(OrderDetailThemeVariant),
        typeof(OrderDetailSlideOverControl),
        new FrameworkPropertyMetadata(OrderDetailThemeVariant.Light, OnThemeVariantChanged));

    private static readonly string[] HostThemeBackgroundKeys =
    {
        "MaterialDesign.Brush.Background",
        "MaterialDesign.Brush.Card.Background",
        "MaterialDesign.Brush.Surface"
    };

    private static readonly IReadOnlyDictionary<string, Color> LightPalette =
        new Dictionary<string, Color>
        {
            ["OdmBackdropBrush"] = Color.FromArgb(0x4D, 0x0F, 0x17, 0x2A),
            ["OdmSurfaceBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["OdmSurfaceSoftBrush"] = Color.FromRgb(0xF8, 0xFA, 0xFC),
            ["OdmSurfaceMutedBrush"] = Color.FromRgb(0xF1, 0xF5, 0xF9),
            ["OdmBorderBrush"] = Color.FromRgb(0xE2, 0xE8, 0xF0),
            ["OdmTextBrush"] = Color.FromRgb(0x0F, 0x17, 0x2A),
            ["OdmTextSoftBrush"] = Color.FromRgb(0x33, 0x41, 0x55),
            ["OdmTextMutedBrush"] = Color.FromRgb(0x64, 0x74, 0x8B),
            ["OdmAccentBrush"] = Color.FromRgb(0x7C, 0x3A, 0xED),
            ["OdmAccentSoftBrush"] = Color.FromRgb(0xED, 0xE9, 0xFE),
            ["OdmAccentBorderBrush"] = Color.FromRgb(0xDD, 0xD6, 0xFE),
            ["OdmPillBgBrush"] = Color.FromRgb(0xF1, 0xF5, 0xF9),
            ["OdmPillBorderBrush"] = Color.FromRgb(0xE2, 0xE8, 0xF0),
            ["OdmPillTextBrush"] = Color.FromRgb(0x47, 0x55, 0x69),
            ["OdmSuccessBgBrush"] = Color.FromRgb(0xDC, 0xFC, 0xE7),
            ["OdmSuccessBorderBrush"] = Color.FromRgb(0xBB, 0xF7, 0xD0),
            ["OdmSuccessTextBrush"] = Color.FromRgb(0x15, 0x80, 0x3D),
            ["OdmSuccessIconBrush"] = Color.FromRgb(0x16, 0xA3, 0x4A),
            ["OdmWarningBgBrush"] = Color.FromRgb(0xFE, 0xF3, 0xC7),
            ["OdmWarningBorderBrush"] = Color.FromRgb(0xFD, 0xE6, 0x8A),
            ["OdmWarningTextBrush"] = Color.FromRgb(0x92, 0x40, 0x0E),
            ["OdmWarningIconBrush"] = Color.FromRgb(0xD9, 0x77, 0x06),
            ["OdmDangerBgBrush"] = Color.FromRgb(0xFE, 0xE2, 0xE2),
            ["OdmDangerBorderBrush"] = Color.FromRgb(0xFE, 0xCA, 0xCA),
            ["OdmDangerTextBrush"] = Color.FromRgb(0xB9, 0x1C, 0x1C),
            ["OdmDangerIconBrush"] = Color.FromRgb(0xDC, 0x26, 0x26),
            ["OdmCreditBgBrush"] = Color.FromRgb(0xE0, 0xF2, 0xFE),
            ["OdmCreditBorderBrush"] = Color.FromRgb(0x7D, 0xD3, 0xFC),
            ["OdmCreditTextBrush"] = Color.FromRgb(0x07, 0x59, 0x85),
            ["OdmReturnBgBrush"] = Color.FromRgb(0xF5, 0xF3, 0xFF),
            ["OdmReturnBorderBrush"] = Color.FromRgb(0xDD, 0xD6, 0xFE),
            ["OdmReturnTextBrush"] = Color.FromRgb(0x5B, 0x21, 0xB6),
            ["OdmSecondaryBgBrush"] = Color.FromRgb(0xFF, 0xFF, 0xFF),
            ["OdmSecondaryBorderBrush"] = Color.FromRgb(0xCB, 0xD5, 0xE1),
            ["OdmSecondaryTextBrush"] = Color.FromRgb(0x33, 0x41, 0x55)
        };

    private static readonly IReadOnlyDictionary<string, Color> DarkPalette =
        new Dictionary<string, Color>
        {
            ["OdmBackdropBrush"] = Color.FromArgb(0x99, 0x00, 0x00, 0x00),
            ["OdmSurfaceBrush"] = Color.FromRgb(0x15, 0x1C, 0x2C),
            ["OdmSurfaceSoftBrush"] = Color.FromRgb(0x1E, 0x29, 0x3B),
            ["OdmSurfaceMutedBrush"] = Color.FromRgb(0x28, 0x31, 0x44),
            ["OdmBorderBrush"] = Color.FromRgb(0x2A, 0x35, 0x4B),
            ["OdmTextBrush"] = Color.FromRgb(0xF8, 0xFA, 0xFC),
            ["OdmTextSoftBrush"] = Color.FromRgb(0xE2, 0xE8, 0xF0),
            ["OdmTextMutedBrush"] = Color.FromRgb(0x94, 0xA3, 0xB8),
            ["OdmAccentBrush"] = Color.FromRgb(0xA7, 0x8B, 0xFA),
            ["OdmAccentSoftBrush"] = Color.FromRgb(0x2C, 0x24, 0x45),
            ["OdmAccentBorderBrush"] = Color.FromRgb(0x4C, 0x3D, 0x7A),
            ["OdmPillBgBrush"] = Color.FromRgb(0x28, 0x31, 0x44),
            ["OdmPillBorderBrush"] = Color.FromRgb(0x33, 0x41, 0x55),
            ["OdmPillTextBrush"] = Color.FromRgb(0xCB, 0xD5, 0xE1),
            ["OdmSuccessBgBrush"] = Color.FromRgb(0x12, 0x35, 0x27),
            ["OdmSuccessBorderBrush"] = Color.FromRgb(0x1E, 0x5A, 0x3F),
            ["OdmSuccessTextBrush"] = Color.FromRgb(0x6E, 0xE7, 0xB7),
            ["OdmSuccessIconBrush"] = Color.FromRgb(0x34, 0xD3, 0x99),
            ["OdmWarningBgBrush"] = Color.FromRgb(0x3A, 0x2C, 0x10),
            ["OdmWarningBorderBrush"] = Color.FromRgb(0x6B, 0x4E, 0x16),
            ["OdmWarningTextBrush"] = Color.FromRgb(0xFC, 0xD3, 0x4D),
            ["OdmWarningIconBrush"] = Color.FromRgb(0xFB, 0xBF, 0x24),
            ["OdmDangerBgBrush"] = Color.FromRgb(0x3B, 0x17, 0x17),
            ["OdmDangerBorderBrush"] = Color.FromRgb(0x6B, 0x24, 0x24),
            ["OdmDangerTextBrush"] = Color.FromRgb(0xFC, 0xA5, 0xA5),
            ["OdmDangerIconBrush"] = Color.FromRgb(0xF8, 0x71, 0x71),
            ["OdmCreditBgBrush"] = Color.FromRgb(0x0B, 0x2B, 0x3D),
            ["OdmCreditBorderBrush"] = Color.FromRgb(0x14, 0x6A, 0x8C),
            ["OdmCreditTextBrush"] = Color.FromRgb(0x7D, 0xD3, 0xFC),
            ["OdmReturnBgBrush"] = Color.FromRgb(0x2C, 0x24, 0x45),
            ["OdmReturnBorderBrush"] = Color.FromRgb(0x4C, 0x3D, 0x7A),
            ["OdmReturnTextBrush"] = Color.FromRgb(0xC4, 0xB5, 0xFD),
            ["OdmSecondaryBgBrush"] = Color.FromRgb(0x1E, 0x29, 0x3B),
            ["OdmSecondaryBorderBrush"] = Color.FromRgb(0x33, 0x41, 0x55),
            ["OdmSecondaryTextBrush"] = Color.FromRgb(0xE2, 0xE8, 0xF0)
        };

    private Window? _hostWindow;
    private IInputElement? _focusBeforeOpen;
    private bool _wasOpen;

    public OrderDetailSlideOverControl()
    {
        InitializeComponent();
        ApplyPalette(ThemeVariant);
        SizeChanged += (_, _) => SyncModalConstraints();
        Loaded += OnLoaded;
        Unloaded += (_, _) => DetachWindowHook();
    }

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public OrderDetailDrawerModel? Model
    {
        get => (OrderDetailDrawerModel?)GetValue(ModelProperty);
        set => SetValue(ModelProperty, value);
    }

    public ICommand? CloseCommand
    {
        get => (ICommand?)GetValue(CloseCommandProperty);
        set => SetValue(CloseCommandProperty, value);
    }

    public ICommand? PreviousCommand
    {
        get => (ICommand?)GetValue(PreviousCommandProperty);
        set => SetValue(PreviousCommandProperty, value);
    }

    public ICommand? NextCommand
    {
        get => (ICommand?)GetValue(NextCommandProperty);
        set => SetValue(NextCommandProperty, value);
    }

    public bool CanGoPrevious
    {
        get => (bool)GetValue(CanGoPreviousProperty);
        set => SetValue(CanGoPreviousProperty, value);
    }

    public bool CanGoNext
    {
        get => (bool)GetValue(CanGoNextProperty);
        set => SetValue(CanGoNextProperty, value);
    }

    public object? FooterActions
    {
        get => GetValue(FooterActionsProperty);
        set => SetValue(FooterActionsProperty, value);
    }

    public double DrawerWidth
    {
        get => (double)GetValue(DrawerWidthProperty);
        set => SetValue(DrawerWidthProperty, value);
    }

    public object? BodyContent
    {
        get => GetValue(BodyContentProperty);
        set => SetValue(BodyContentProperty, value);
    }

    public object? OperatorActionContent
    {
        get => GetValue(OperatorActionContentProperty);
        set => SetValue(OperatorActionContentProperty, value);
    }

    public object? BannerContent
    {
        get => GetValue(BannerContentProperty);
        set => SetValue(BannerContentProperty, value);
    }

    public ICommand? OpenReturnReceiptCommand
    {
        get => (ICommand?)GetValue(OpenReturnReceiptCommandProperty);
        set => SetValue(OpenReturnReceiptCommandProperty, value);
    }

    public OrderDetailThemeVariant ThemeVariant
    {
        get => (OrderDetailThemeVariant)GetValue(ThemeVariantProperty);
        set => SetValue(ThemeVariantProperty, value);
    }

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (OrderDetailSlideOverControl)d;
        control.SyncWindowHook();
        control.SyncFocus((bool)e.NewValue);
    }

    private static void OnThemeVariantChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((OrderDetailSlideOverControl)d).ApplyPalette((OrderDetailThemeVariant)e.NewValue);

    // El XAML fija el valor inicial para 1366x768; al cambiar el viewport el modal mantiene una
    // altura siempre fija (MinHeight = MaxHeight = 85% del alto disponible) y nunca desborda
    // el ancho del host (p. ej. el diálogo de pago).
    private void SyncModalConstraints()
    {
        if (double.IsFinite(ActualWidth) && ActualWidth > 48d)
        {
            var maxWidth = ActualWidth - 48d;
            DrawerPanel.MaxWidth = maxWidth;
            DrawerPanel.MinWidth = Math.Min(640d, maxWidth);
        }

        if (double.IsFinite(ActualHeight) && ActualHeight > 0d)
        {
            DrawerPanel.MaxHeight = ActualHeight * 0.85d;
            DrawerPanel.MinHeight = DrawerPanel.MaxHeight;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyHostThemeIfNeeded();
        if (IsOpen && _focusBeforeOpen is null)
        {
            _focusBeforeOpen = Keyboard.FocusedElement;
        }

        SyncWindowHook();
    }

    private void ApplyHostThemeIfNeeded()
    {
        if (ReadLocalValue(ThemeVariantProperty) != DependencyProperty.UnsetValue)
        {
            return;
        }

        foreach (var key in HostThemeBackgroundKeys)
        {
            if (TryFindResource(key) is SolidColorBrush brush && IsDarkColor(brush.Color))
            {
                ThemeVariant = OrderDetailThemeVariant.Dark;
                return;
            }
        }
    }

    private static bool IsDarkColor(Color color)
        => (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255d < 0.45d;

    private void ApplyPalette(OrderDetailThemeVariant variant)
    {
        foreach (var entry in variant == OrderDetailThemeVariant.Dark ? DarkPalette : LightPalette)
        {
            var brush = new SolidColorBrush(entry.Value);
            brush.Freeze();
            Resources[entry.Key] = brush;
        }
    }

    private void SyncFocus(bool isOpen)
    {
        if (isOpen)
        {
            if (!_wasOpen)
            {
                var focused = Keyboard.FocusedElement;
                if (focused is not null && !IsWithinControl(focused))
                {
                    _focusBeforeOpen = focused;
                }
            }
        }
        else if (_wasOpen)
        {
            var target = _focusBeforeOpen;
            _focusBeforeOpen = null;
            if (target is UIElement element && element.IsVisible && element.IsEnabled && !IsWithinControl(element))
            {
                Dispatcher.BeginInvoke(
                    new Action(() => Keyboard.Focus(element)),
                    DispatcherPriority.Input);
            }
        }

        _wasOpen = isOpen;
    }

    private bool IsWithinControl(IInputElement element)
    {
        if (element is not DependencyObject current)
        {
            return false;
        }

        while (current is not null)
        {
            if (ReferenceEquals(current, this))
            {
                return true;
            }

            current = current is Visual visual
                ? VisualTreeHelper.GetParent(visual)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void SyncWindowHook()
    {
        if (IsLoaded && IsOpen)
        {
            AttachWindowHook();
        }
        else
        {
            DetachWindowHook();
        }
    }

    private void AttachWindowHook()
    {
        var window = Window.GetWindow(this);
        if (window is null || ReferenceEquals(_hostWindow, window))
        {
            return;
        }

        DetachWindowHook();
        _hostWindow = window;
        _hostWindow.PreviewKeyDown += HostWindow_PreviewKeyDown;
    }

    private void DetachWindowHook()
    {
        if (_hostWindow is null)
        {
            return;
        }

        _hostWindow.PreviewKeyDown -= HostWindow_PreviewKeyDown;
        _hostWindow = null;
    }

    private void HostWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (OrderDetailSlideOverInteraction.TryCloseOnEscape(e.Key, IsOpen, CloseCommand))
        {
            e.Handled = true;
        }
    }

    private void Backdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (OrderDetailSlideOverInteraction.TryCloseFromBackdrop(IsOpen, CloseCommand))
        {
            e.Handled = true;
        }
    }
}
