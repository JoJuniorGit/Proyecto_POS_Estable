using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Desktop.Client.ViewModels;

namespace Desktop.Client.Views;

public partial class LoginView : UserControl
{
    // PERF-05 (8.156): LoginView no dispone el LoginViewModel (singleton de DI, 8.149-W11);
    // solo se desenganchan los eventos al desalojar la vista.
    private LoginViewModel? _boundViewModel;

    public LoginView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        HookViewModel(DataContext as LoginViewModel);

        // Sin foco inicial el primer keystroke del cajero se pierde hasta que hace clic.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => UsernameInput.Focus()));
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UnhookViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is LoginViewModel oldVm)
        {
            if (ReferenceEquals(_boundViewModel, oldVm))
            {
                UnhookViewModel();
            }
        }

        if (e.NewValue is LoginViewModel newVm)
        {
            HookViewModel(newVm);
        }
    }

    private void HookViewModel(LoginViewModel? vm)
    {
        if (vm == null || ReferenceEquals(_boundViewModel, vm)) return;

        UnhookViewModel();
        _boundViewModel = vm;
        _boundViewModel.PropertyChanged += Vm_PropertyChanged;
    }

    private void UnhookViewModel()
    {
        if (_boundViewModel != null)
        {
            _boundViewModel.PropertyChanged -= Vm_PropertyChanged;
            _boundViewModel = null;
        }
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not LoginViewModel vm) return;

        if (e.PropertyName == nameof(LoginViewModel.Password))
        {
            if (PasswordInput != null && PasswordInput.Password != (vm.Password ?? string.Empty))
            {
                PasswordInput.Password = vm.Password ?? string.Empty;
            }

            return;
        }

        if (e.PropertyName == nameof(LoginViewModel.ErrorMessage) && !string.IsNullOrWhiteSpace(vm.ErrorMessage))
        {
            // Diferido: primero la vista debe reflejar el mensaje (visibilidad incluida)
            // antes de anunciarlo y de mover el foco al campo que falló.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (string.IsNullOrWhiteSpace(vm.Cedula))
                {
                    UsernameInput.Focus();
                }
                else
                {
                    PasswordInput.Focus();
                    PasswordInput.SelectAll();
                }

                var peer = UIElementAutomationPeer.FromElement(ErrorMessageText)
                           ?? UIElementAutomationPeer.CreatePeerForElement(ErrorMessageText);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }));
        }
    }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is LoginViewModel vm && sender is PasswordBox pb)
        {
            vm.Password = pb.Password;
        }
    }
}
