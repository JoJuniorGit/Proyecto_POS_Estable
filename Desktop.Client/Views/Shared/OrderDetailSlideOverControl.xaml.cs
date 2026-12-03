using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Desktop.Client.Presentation;

namespace Desktop.Client.Views.Shared;

/// <summary>
/// Shared right-side inspector used by Historial de Ventas and Pedidos Guardados. The control owns
/// the chrome, keyboard/backdrop dismissal and layout; callers own the projected model, navigation
/// commands and footer actions.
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
        new FrameworkPropertyMetadata(520d));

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

    private Window? _hostWindow;

    public OrderDetailSlideOverControl()
    {
        InitializeComponent();
        Loaded += (_, _) => SyncWindowHook();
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

    private static void OnIsOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((OrderDetailSlideOverControl)d).SyncWindowHook();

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
