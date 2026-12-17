using System;
using System.Windows;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.DTOs;
using Core.Logging;
using Desktop.Client.Messages;
using Desktop.Client.Views;
using Desktop.Client.ViewModels;
using Microsoft.Extensions.Logging;

namespace Desktop.Client.Services;

public partial class WpfDialogService
{
    public async System.Threading.Tasks.Task<string?> ShowTextInputAsync(string prompt, string hint)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        var inputDialog = new TextInputDialog(prompt, hint);
        var result = await MaterialDesignThemes.Wpf.DialogHost.Show(inputDialog, "RootDialog");
        return result as string;
    }

    /// <summary>
    /// P0 (S1): alta de método de pago con nombre, tipo, referencia y comisión opcional. La
    /// ventana valida localmente y devuelve el DTO; el backend crea la regla en la misma operación.
    /// </summary>
    public System.Threading.Tasks.Task<PaymentMethodDto?> ShowPaymentMethodCreationDialogAsync()
    {
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<PaymentMethodDto?>(null);
        }

        PaymentMethodDto? result = null;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new PaymentMethodCreationDialog
            {
                Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            if (dialog.ShowDialog() == true)
            {
                result = dialog.Result;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task<(bool success, string currentPassword, string newPassword)?> ShowChangePasswordDialogAsync()
    {
        if (Application.Current == null)
            return System.Threading.Tasks.Task.FromResult<(bool, string, string)?>(null);

        (bool success, string currentPassword, string newPassword)? result = null;

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new ChangePasswordDialog
            {
                Owner = Application.Current.MainWindow
            };
            if (dialog.ShowDialog() == true)
            {
                result = (true, dialog.CurrentPassword, dialog.NewPassword);
            }
            else
            {
                result = (false, string.Empty, string.Empty);
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public decimal? ShowCashAdvanceDialog()
    {
        if (Application.Current == null) return null;

        decimal? resultAmount = null;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new CashAdvanceDialog();
            dialog.Owner = Application.Current.MainWindow;
            var res = dialog.ShowDialog();
            if (res == true && dialog.RequestedAmountBsS > 0)
            {
                resultAmount = dialog.RequestedAmountBsS;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess())
        {
            openDialog();
        }
        else
        {
            Application.Current.Dispatcher.Invoke(openDialog);
        }

        return resultAmount;
    }

    /// <summary>
    /// 8.151 (W4, R8/design D7): captura de precio manual (USD/Bs.S) para el alta de un producto
    /// normal. La moneda omitida se deriva dentro del ViewModel con la tasa recibida.
    /// </summary>
    public ManualPriceDialogResult? ShowManualPriceDialog(decimal exchangeRate)
        => ShowManualPriceDialog(exchangeRate, product: null);

    public ManualPriceDialogResult? ShowManualPriceDialog(decimal exchangeRate, Core.DTOs.ProductQuickInfoDto? product, decimal? initialQuantity = null)
    {
        if (Application.Current == null) return null;

        var viewModel = new ManualPriceDialogViewModel(exchangeRate, product, initialQuantity: initialQuantity);
        ManualPriceDialogResult? result = null;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new ManualPriceDialog
            {
                DataContext = viewModel,
                Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() == true)
            {
                result = viewModel.Result;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return result;
    }

    public bool ShowSuccessDialog(string message, string? secondaryActionLabel = null)
    {
        if (Application.Current == null) return false;
        using var _ = TrackModal();
        bool secondaryClicked = false;
        Action openDialog = () =>
        {
            var dialog = new SuccessDialogWindow(message, secondaryActionLabel)
            {
                Owner = Application.Current.MainWindow
            };
            dialog.ShowDialog();
            secondaryClicked = dialog.SecondaryActionClicked;
        };

        if (Application.Current.Dispatcher.CheckAccess())
        {
            openDialog();
        }
        else
        {
            Application.Current.Dispatcher.Invoke(openDialog);
        }

        return secondaryClicked;
    }

    public async System.Threading.Tasks.Task<(bool success, decimal amount, string reason)?> ShowCashTransactionDialogAsync(string title)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        var dialog = new CashTransactionDialog(title);
        var result = await MaterialDesignThemes.Wpf.DialogHost.Show(dialog, "RootDialog");
        if (result is bool success && success)
        {
            return (true, dialog.Amount, dialog.Reason);
        }
        return null;
    }

    public async System.Threading.Tasks.Task<CashTransactionDialogResult?> ShowCashTransactionDialogAsync(
        string title,
        string? paymentMethodName,
        bool requiresReference,
        int? paymentMethodId)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        var dialog = new CashTransactionDialog(title, paymentMethodName, requiresReference);
        var result = await MaterialDesignThemes.Wpf.DialogHost.Show(dialog, "RootDialog");
        if (result is bool success && success)
        {
            return new CashTransactionDialogResult(
                true,
                dialog.Amount,
                dialog.Reason,
                dialog.ReferenceNumber,
                paymentMethodId);
        }
        return null;
    }

    public bool SupportsReferenceAwareCashTransactionDialog => true;

    public bool? ShowProductDialog(ViewModels.ProductDialogViewModel dialogVm)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        bool? res = null;

        // 8.179-T2 (S3): la tarjeta "Categorías" necesita el cliente del árbol; se adjunta aquí
        // porque el ViewModel se construye fuera del contenedor DI.
        dialogVm.CategoryClient = CategoryClient;
        Action openDialog = () =>
        {
            var dialog = new ProductDialog(dialogVm);
            dialog.Owner = Application.Current.MainWindow;
            res = dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return res;
    }

    public bool? ShowCreateInvoiceProductDialog(ViewModels.CreateInvoiceProductDialogViewModel dialogVm)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        bool? res = null;
        Action openDialog = () =>
        {
            var dialog = new CreateInvoiceProductDialog(dialogVm);
            dialog.Owner = Application.Current.MainWindow;
            res = dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return res;
    }

    public bool? ShowRegisterSupplierDialog(ViewModels.RegisterSupplierDialogViewModel dialogVm)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        bool? res = null;
        Action openDialog = () =>
        {
            var dialog = new RegisterSupplierDialog(dialogVm);
            dialog.Owner = Application.Current.MainWindow;
            res = dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return res;
    }

    public bool? ShowOcrScannerConfigDialog(ViewModels.OcrScannerConfigDialogViewModel dialogVm)
    {
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        bool? res = null;
        Action openDialog = () =>
        {
            var dialog = new OcrScannerConfigDialog(dialogVm)
            {
                Owner = Application.Current.MainWindow
            };
            res = dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return res;
    }

    public (bool success, decimal quantityChange, string reason) ShowAdjustStockDialog(Core.DTOs.ProductDto product)
    {
        if (Application.Current == null) return (false, 0m, string.Empty);
        using var _ = TrackModal();
        bool success = false;
        decimal qtyChange = 0m;
        string reason = string.Empty;

        Action openDialog = () =>
        {
            var dialog = new AdjustStockDialog(product);
            dialog.Owner = Application.Current.MainWindow;
            if (dialog.ShowDialog() == true)
            {
                success = true;
                qtyChange = dialog.QuantityChange;
                reason = dialog.Reason;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return (success, qtyChange, reason);
    }

    /// <summary>
    /// 8.177-T3 (S1/S4): variante auditada del ajuste manual. El diálogo exige motivo
    /// estandarizado y observación antes de habilitar el OK; el resultado viaja completo.
    /// </summary>
    public AdjustStockDialogResult ShowAdjustStockDialogWithAudit(Core.DTOs.ProductDto product)
    {
        if (Application.Current == null) return AdjustStockDialogResult.Cancelled;
        using var _ = TrackModal();
        var result = AdjustStockDialogResult.Cancelled;

        Action openDialog = () =>
        {
            var dialog = new AdjustStockDialog(product);
            dialog.Owner = Application.Current.MainWindow;
            if (dialog.ShowDialog() == true)
            {
                result = new AdjustStockDialogResult(
                    true,
                    dialog.QuantityChange,
                    dialog.Reason,
                    dialog.ReasonCode,
                    dialog.Observation);
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return result;
    }

    public void ShowInterruptedTransactionDialog(string title, string message)
    {
        // ResolveUiDispatcher() returns null when Application.Current is absent, preserving the no-op guard.
        var dispatcher = ResolveUiDispatcher();
        if (dispatcher == null) return;

        Action openDialog = () =>
        {
            using var _ = TrackModal();
            PresentInterruptedTransactionDialog(title, message);
        };

        if (dispatcher.CheckAccess()) openDialog();
        else dispatcher.InvokeAsync(openDialog).Task.SafeFireAndForget("WpfDialogService.ShowInterruptedTransactionDialog");
    }

    // Test seam: lets UI tests observe modal tracking across ShowDialog without opening a real window.
    protected virtual void PresentInterruptedTransactionDialog(string title, string message)
    {
        var vm = new ViewModels.InterruptedTransactionViewModel(title, message);
        var dialog = new InterruptedTransactionDialog(vm);
        dialog.Owner = Application.Current.MainWindow;
        dialog.ShowDialog();
    }

    public async System.Threading.Tasks.Task<CustomerDto?> ShowCustomerPickerAsync()
        => await ShowCustomerPickerAsync(null);

    public System.Threading.Tasks.Task<CustomerDto?> ShowCustomerPickerAsync(int? currentCustomerId)
        => ShowCustomerPickerAsync(currentCustomerId, owner: null);

    private async System.Threading.Tasks.Task<CustomerDto?> ShowCustomerPickerAsync(int? currentCustomerId, Window? owner)
    {
        if (Application.Current == null) return null;

        using var vm = new ViewModels.CustomerPickerViewModel(_salesService, currentCustomerId);
        await vm.InitializeAsync();

        CustomerDto? result = null;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new CustomerPickerDialog(vm);
            var targetOwner = owner is { IsVisible: true }
                ? owner
                : (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible
                    ? Application.Current.MainWindow
                    : null);
            if (targetOwner != null)
            {
                dialog.Owner = targetOwner;
            }

            if (dialog.ShowDialog() == true)
                result = dialog.SelectedCustomer;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return result;
    }

    /// <summary>
    /// Confirmación previa al hold: muestra cliente y total, permite cambiar el cliente con el
    /// selector existente y solo devuelve un cliente real cuando el operador confirma.
    /// </summary>
    public System.Threading.Tasks.Task<CustomerDto?> ShowHoldSaleDialogAsync(
        CustomerDto? currentCustomer,
        decimal totalLocal,
        decimal totalPrimary)
    {
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<CustomerDto?>(null);
        }

        using var _ = TrackModal();
        Window? holdDialog = null;
        var viewModel = new ViewModels.HoldSaleDialogViewModel(
            currentCustomer,
            totalLocal,
            totalPrimary,
            currentCustomerId => ShowCustomerPickerAsync(currentCustomerId, holdDialog));

        CustomerDto? result = null;
        Action openDialog = () =>
        {
            holdDialog = new HoldSaleDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                holdDialog.Owner = Application.Current.MainWindow;
            }

            if (holdDialog.ShowDialog() == true)
            {
                result = viewModel.Result;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public async System.Threading.Tasks.Task<(bool success, decimal requestedAmount, decimal commissionAmount, int paymentMethodId, string paymentMethodName, bool isTransfer)?> ShowCashAdvanceRegisterDialogAsync(
        System.Collections.Generic.List<PaymentMethodDto> paymentMethods, 
        decimal? availableCashLocal)
    {
        if (Application.Current == null) 
            return null;

        (bool success, decimal requestedAmount, decimal commissionAmount, int paymentMethodId, string paymentMethodName, bool isTransfer)? result = null;

        using var _ = TrackModal();

        var vm = new ViewModels.CashAdvanceRegisterViewModel(paymentMethods, availableCashLocal, _exchangeRateService?.CurrentRate ?? 1.0m, _cashDrawerService);
        await vm.RefreshCommissionAsync();

        Action openDialog = () =>
        {
            var dialog = new CashAdvanceRegisterDialog(vm);
            dialog.ShowDialog();
            if (vm.DialogResult && vm.SelectedPaymentMethod != null)
            {
                result = (true, vm.RequestedAmountBsS, vm.CommissionAmountBsS ?? 0m, vm.SelectedPaymentMethod.Id, vm.SelectedPaymentMethod.Name, vm.IsTransfer);
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return result;
    }

    public bool SupportsMethodAwareCashAdvanceDialog => true;

    public async System.Threading.Tasks.Task<CashAdvanceRegisterDialogResult?> ShowCashAdvanceRegisterDialogWithMethodsAsync(
        System.Collections.Generic.List<PaymentMethodDto> paymentMethods,
        decimal? availableCashLocal,
        System.Collections.Generic.IReadOnlyList<PhysicalMethodBalanceClientDto> physicalCashMethods)
    {
        if (Application.Current == null)
            return null;

        CashAdvanceRegisterDialogResult? result = null;

        using var _ = TrackModal();

        var vm = new ViewModels.CashAdvanceRegisterViewModel(
            paymentMethods,
            availableCashLocal,
            _exchangeRateService?.CurrentRate ?? 1.0m,
            _cashDrawerService,
            physicalCashMethods);
        await vm.RefreshCommissionAsync();

        Action openDialog = () =>
        {
            var dialog = new CashAdvanceRegisterDialog(vm);
            dialog.ShowDialog();
            if (vm.DialogResult && vm.SelectedPaymentMethod != null)
            {
                result = new CashAdvanceRegisterDialogResult(
                    true,
                    vm.RequestedAmountBsS,
                    vm.CommissionAmountBsS ?? 0m,
                    vm.SelectedPaymentMethod.Id,
                    vm.SelectedPaymentMethod.Name,
                    vm.IsTransfer,
                    vm.SelectedDispensedCashMethod?.PaymentMethodId,
                    vm.SelectedDispensedCashMethod is null ? null : vm.RequestedAmountBsS,
                    vm.SelectedPaymentMethod.Id,
                    vm.ReferenceNumber);
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return result;
    }

    public System.Threading.Tasks.Task<(bool confirmed, System.Collections.Generic.IEnumerable<UpdateSaleItemDto>? modifiedItems)> ShowEditSaleDialogAsync(
        SaleDto sale, decimal exchangeRate)
    {
        if (Application.Current == null)
            return System.Threading.Tasks.Task.FromResult<(bool, System.Collections.Generic.IEnumerable<UpdateSaleItemDto>?)>((false, null));

        bool confirmed = false;
        System.Collections.Generic.IEnumerable<UpdateSaleItemDto>? modifiedItems = null;

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new EditSaleDialog();
            dialog.LoadSale(sale, exchangeRate, _productService);
            dialog.Owner = Application.Current.MainWindow;
            if (dialog.ShowDialog() == true && dialog.HasChanges)
            {
                confirmed = true;
                modifiedItems = dialog.ModifiedItems;
            }

            // El POS recupera el buscador (y sus atajos) apenas se cierra el modal de edición.
            WeakReferenceMessenger.Default.Send(new EditSaleDialogClosedMessage());
        };


        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult((confirmed, modifiedItems));
    }

    public System.Threading.Tasks.Task<PartialDeliveryDialogResult?> ShowPartialDeliveryDialogAsync(PendingPickupClientDto pickup)
    {
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<PartialDeliveryDialogResult?>(null);
        }

        ArgumentNullException.ThrowIfNull(pickup);
        PartialDeliveryDialogResult? result = null;
        using var viewModel = new PartialDeliveryDialogViewModel(pickup);

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new PartialDeliveryDialog
            {
                DataContext = viewModel,
                Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() == true)
            {
                result = viewModel.Result;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task ShowPairingQrDialogAsync()
    {
        if (Application.Current == null)
            return System.Threading.Tasks.Task.CompletedTask;

        // 8.9-M13: sin dependencias inyectadas no se crean fallbacks crudos (HttpClient suelto sin
        // ciclo de vida); el diálogo se deniega y se registra, en lugar de operar fuera de DI.
        if (_httpClientFactory == null || _connectionManager == null)
        {
            string logMessage = "[NO-OP DIALOG SUPPRESSED] ShowPairingQrDialogAsync denegado: faltan dependencias inyectadas (IHttpClientFactory / IConnectionManager).";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var serverAddr = _connectionManager.CurrentServerAddress ?? "https://localhost:5001/";
            var httpClient = _httpClientFactory.CreateClient("SalesApi");
            httpClient.BaseAddress = new Uri(serverAddr);

            using var vm = new ViewModels.PairingQrViewModel(httpClient);
            var dialog = new PairingQrDialog(vm);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.CompletedTask;
    }

    public System.Threading.Tasks.Task<bool> ShowServerConnectionDialogAsync()
    {
        if (Application.Current == null)
            return System.Threading.Tasks.Task.FromResult(false);

        // 8.9-M13: sin dependencias inyectadas no se construyen ConnectionManager/SubnetScanner
        // ad-hoc; el diálogo se deniega y se registra.
        if (_connectionManager == null || _scannerService == null)
        {
            string logMessage = "[NO-OP DIALOG SUPPRESSED] ShowServerConnectionDialogAsync denegado: faltan dependencias inyectadas (IConnectionManager / ISubnetScannerService).";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return System.Threading.Tasks.Task.FromResult(false);
        }

        bool result = false;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            using var vm = new ViewModels.ServerConnectionViewModel(_connectionManager, _scannerService);
            var dialog = new ServerConnectionDialog(vm);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            var dr = dialog.ShowDialog();
            result = dr == true;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task<ProductDto?> ShowVariantSelectionDialogAsync(ProductQuickInfoDto parentProduct)
    {
        if (Application.Current == null || _productService == null)
            return System.Threading.Tasks.Task.FromResult<ProductDto?>(null);

        // 8.9-M13: el ExchangeRateService lo provee DI; si falta, se deniega el diálogo.
        if (_exchangeRateService == null)
        {
            string logMessage = "[NO-OP DIALOG SUPPRESSED] ShowVariantSelectionDialogAsync denegado: falta dependencia inyectada (IExchangeRateService).";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return System.Threading.Tasks.Task.FromResult<ProductDto?>(null);
        }

        ProductDto? result = null;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var vm = new ViewModels.VariantSelectionViewModel(_productService, _exchangeRateService, parentProduct);
            var dialog = new VariantSelectionDialog(vm);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            var dr = dialog.ShowDialog();
            if (dr == true)
            {
                result = vm.SelectedVariant;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task ShowVariantManagementDialogAsync(ProductDto parentProduct)
    {
        if (Application.Current == null || _productService == null)
            return System.Threading.Tasks.Task.CompletedTask;

        // 8.9-M13: el ExchangeRateService lo provee DI; si falta, se deniega el diálogo.
        if (_exchangeRateService == null)
        {
            string logMessage = "[NO-OP DIALOG SUPPRESSED] ShowVariantManagementDialogAsync denegado: falta dependencia inyectada (IExchangeRateService).";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            using var vm = new ViewModels.VariantManagementViewModel(_productService, _exchangeRateService, this, parentProduct);
            var dialog = new VariantManagementDialog(vm);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            dialog.ShowDialog();

            // Frente 2: si el modal persistió cambios (variante creada), el catálogo del POS se
            // refresca al cerrar; InventoryViewModel ya escucha este mensaje.
            vm.NotifyCatalogRefreshIfNeeded();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>
    /// Frente 2: abre el editor de producto en modo "creación de variante" con el contexto del
    /// padre congelado. El editor persiste de inmediato con <c>POST api/products</c> y cierra; el
    /// ViewModel solo se construye en el hilo de UI y el resultado es la variante creada, o null
    /// cuando se cancela/falla o faltan dependencias.
    /// </summary>
    public System.Threading.Tasks.Task<ProductDto?> ShowVariantCreationDialogAsync(VariantCreationContext context)
    {
        if (Application.Current == null || _productService == null || _exchangeRateService == null)
            return System.Threading.Tasks.Task.FromResult<ProductDto?>(null);

        ProductDto? result = null;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var vm = new ViewModels.ProductDialogViewModel(
                _productService,
                _exchangeRateService,
                product: null,
                userSession: null,
                dialogService: this,
                dispatcherInvoker: _dispatcherInvoker,
                settingsService: null,
                variantContext: context);
            var dialog = new ProductDialog(vm)
            {
                Owner = Application.Current.MainWindow
            };
            dialog.ShowDialog();
            result = vm.CreatedVariant;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    /// <summary>
    /// 8.150 (T10, design D7): flujo de espera bloqueante del cajero para una accion protegida.
    /// Construye el ViewModel con la dependencia inyectada, dispara StartCommand ANTES de
    /// ShowDialog (contrato T9), abre el dialogo y mapea la fase final a un resultado tipado. Un
    /// fallo de creacion degrada a Failed con mensaje visible (residual T9 cubierto por T10).
    /// </summary>
    public System.Threading.Tasks.Task<AuthorizationWaitResult?> ShowAuthorizationWaitAsync(
        AuthorizationRequestContext context,
        Func<string, System.Threading.Tasks.Task> retry)
        => ShowAuthorizationWaitCoreAsync(context, retry);

    /// <summary>
    /// T4 (F3, S4): flujo de espera para acciones protegidas con contexto genérico (sobregiro de
    /// crédito). Comparte exactamente el mismo ciclo de vida y mapeo de fases que el precio manual.
    /// </summary>
    public System.Threading.Tasks.Task<AuthorizationWaitResult?> ShowAuthorizationWaitAsync(
        IAuthorizationRequestContext context,
        Func<string, System.Threading.Tasks.Task> retry)
        => ShowAuthorizationWaitCoreAsync(context, retry);

    private async System.Threading.Tasks.Task<AuthorizationWaitResult?> ShowAuthorizationWaitCoreAsync(
        IAuthorizationRequestContext context,
        Func<string, System.Threading.Tasks.Task> retry)
    {
        if (Application.Current == null || _authorizationHubService == null || context == null || retry == null)
        {
            return null;
        }

        var viewModel = new AuthorizationWaitViewModel(_authorizationHubService, context, retry, _dispatcherInvoker);
        try
        {
            await viewModel.StartCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            viewModel.Dispose();
            return new AuthorizationWaitResult(
                AuthorizationWaitOutcome.Failed,
                string.IsNullOrWhiteSpace(ex.Message) ? AuthorizationWaitViewModel.ExecutionFailedMessage : ex.Message);
        }

        if (viewModel.Phase != AuthorizationWaitPhase.Waiting)
        {
            viewModel.Dispose();
            return new AuthorizationWaitResult(
                AuthorizationWaitOutcome.Failed,
                AuthorizationWaitViewModel.ExecutionFailedMessage);
        }

        bool? dialogResult = null;
        string? rejectionReason = null;
        // Cancel() del VM vuelve a Idle ANTES de cerrar; se retiene la ultima fase no-idle para
        // mapear Rejected/Expired despues de que ShowDialog retorne.
        var lastNonIdlePhase = AuthorizationWaitPhase.Idle;
        void OnPhaseChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AuthorizationWaitViewModel.Phase)
                && viewModel.Phase != AuthorizationWaitPhase.Idle)
            {
                lastNonIdlePhase = viewModel.Phase;
            }
        }

        viewModel.PropertyChanged += OnPhaseChanged;
        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new AuthorizationWaitDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            dialogResult = dialog.ShowDialog();
        };

        try
        {
            if (Application.Current.Dispatcher.CheckAccess()) openDialog();
            else Application.Current.Dispatcher.Invoke(openDialog);
        }
        finally
        {
            viewModel.PropertyChanged -= OnPhaseChanged;
            rejectionReason = viewModel.RejectionReason;
            viewModel.Dispose();
        }

        if (dialogResult == true)
        {
            return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
        }

        return lastNonIdlePhase switch
        {
            AuthorizationWaitPhase.Rejected => new AuthorizationWaitResult(
                AuthorizationWaitOutcome.Rejected, null, rejectionReason),
            AuthorizationWaitPhase.Expired => new AuthorizationWaitResult(AuthorizationWaitOutcome.Expired),
            _ => new AuthorizationWaitResult(AuthorizationWaitOutcome.Cancelled)
        };
    }

    /// <summary>
    /// 8.150 (T10, design D7): modal interrumpente de notificaciones admin bindeado a la cola del
    /// ViewModel singleton. No lo dispone: el ciclo de vida pertenece a la sesion.
    /// </summary>
    public System.Threading.Tasks.Task ShowAuthorizationNotificationAsync(AuthorizationNotificationViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.CompletedTask;
        }

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new AuthorizationNotificationDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }
            dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>
    /// 8.179-T2 (S3): cliente del árbol de categorías para los diálogos del catálogo. Se construye
    /// una única vez desde el cliente nombrado "Categories" del pipeline DI (patrón equivalente al
    /// <c>CreateClient("SalesApi")</c> de PairingQrDialog); sin <c>IHttpClientFactory</c> inyectado
    /// degrada a null y la tarjeta de categorías queda deshabilitada.
    /// </summary>
    public ICategoryService? CategoryClient => _categoryClient ??= CreateCategoryClient();

    private ICategoryService? _categoryClient;

    private ICategoryService? CreateCategoryClient() =>
        _httpClientFactory is null ? null : new CategoryService(_httpClientFactory.CreateClient("Categories"));

    /// <summary>
    /// WU3: selector modal reutilizable de productos para el alcance Products del conteo. Devuelve
    /// true solo cuando el operador confirma una selección no vacía.
    /// </summary>
    public bool ShowProductPickerDialog(ProductPickerDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null) return false;
        using var _ = TrackModal();
        bool confirmed = false;

        Action openDialog = () =>
        {
            var dialog = new ProductPickerDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }

            viewModel.InitializeAsync().SafeFireAndForget("WpfDialogService.ProductPicker");
            confirmed = dialog.ShowDialog() == true;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return confirmed && viewModel.CanConfirm;
    }

    /// <summary>
    /// 8.179-T2 (S3): abre el diálogo modal de gestión de categorías y devuelve si hubo cambios
    /// persistidos (para que ProductDialog refresque su tarjeta preservando la selección).
    /// </summary>
    public bool ShowCategoryManagementDialog(ViewModels.CategoryManagementDialogViewModel viewModel)
    {
        if (Application.Current == null) return false;
        using var _ = TrackModal();
        bool changed = false;

        Action openDialog = () =>
        {
            var dialog = new CategoryManagementDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }

            dialog.ShowDialog();
            changed = viewModel.HasChanges;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return changed;
    }

    /// <summary>
    /// V0.15 (S1): abre el modal dedicado de creación. El explorador de categorías es la ventana
    /// activa, así que el modal queda owned por ella (ResolveActiveOwnerWindow) y se cierra con su
    /// padre. Devuelve la categoría creada o null si el operador cancela.
    /// </summary>
    public CategoryDto? ShowCreateCategoryDialog(ViewModels.CreateCategoryDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        CategoryDto? created = null;

        Action openDialog = () =>
        {
            var dialog = new CreateCategoryDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            if (dialog.ShowDialog() == true)
            {
                created = viewModel.CreatedCategory;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return created;
    }

    /// <summary>
    /// V0.15 (S1): abre el modal dedicado de edición/eliminación. Devuelve null al cancelar o el
    /// resultado tipado cuando el operador guarda o confirma el borrado.
    /// </summary>
    public CategoryEditResult? ShowEditCategoryDialog(ViewModels.EditCategoryDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null) return null;
        using var _ = TrackModal();
        CategoryEditResult? result = null;

        Action openDialog = () =>
        {
            var dialog = new EditCategoryDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            if (dialog.ShowDialog() == true)
            {
                result = new CategoryEditResult(viewModel.SavedCategory, viewModel.WasDeleted);
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return result;
    }

    /// <summary>
    /// 8.181-T2 (S5): abre el diálogo modal de edición masiva de precios (configuración de
    /// operaciones, vista previa y aplicación con confirmación) y devuelve true cuando la
    /// actualización se aplicó, para que el catálogo se recargue.
    /// </summary>
    public bool ShowBulkPriceEditDialog(ViewModels.BulkPriceEditDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null) return false;
        using var _ = TrackModal();
        bool applied = false;

        Action openDialog = () =>
        {
            var dialog = new BulkPriceEditDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null)
            {
                dialog.Owner = owner;
            }

            applied = dialog.ShowDialog() == true;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return applied;
    }

    /// <summary>
    /// T4 (Paso 13 / 8.188, S1/S4): modal de registro de caja chica. La ventana se cierra desde el
    /// ViewModel al completar el registro (o al cancelar) y se devuelve el gasto confirmado.
    /// </summary>
    public System.Threading.Tasks.Task<PettyCashExpenseClientDto?> ShowPettyCashExpenseDialogAsync(
        PettyCashExpenseDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<PettyCashExpenseClientDto?>(null);
        }

        using var _ = TrackModal();
        PettyCashExpenseClientDto? result = null;
        Action openDialog = () =>
        {
            var dialog = new PettyCashExpenseDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }

            dialog.ShowDialog();
            result = viewModel.Result;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    /// <summary>T4 (S5): modal de anulación con motivo obligatorio y autorización jerárquica.</summary>
    public System.Threading.Tasks.Task<PettyCashExpenseClientDto?> ShowPettyCashCancelDialogAsync(
        PettyCashCancelDialogViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<PettyCashExpenseClientDto?>(null);
        }

        using var _ = TrackModal();
        PettyCashExpenseClientDto? result = null;
        Action openDialog = () =>
        {
            var dialog = new PettyCashCancelDialog(viewModel);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }

            dialog.ShowDialog();
            result = viewModel.Result;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    /// <summary>
    /// T4 (S2): arqueo de cierre de la sesión de caja con conteo USD opcional. Devuelve null si el
    /// operador cancela; sin USD informado el servidor conserva el comportamiento previo.
    /// </summary>
    public System.Threading.Tasks.Task<CashDrawerCloseResult?> ShowCashDrawerCloseDialogAsync(
        decimal exchangeRate,
        decimal currentBalanceBsS,
        decimal? currentBalanceUsd,
        bool showExpectedBalances = true)
    {
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<CashDrawerCloseResult?>(null);
        }

        using var _ = TrackModal();
        CashDrawerCloseResult? result = null;
        Action openDialog = () =>
        {
            var dialog = new CashDrawerCloseDialog(exchangeRate, currentBalanceBsS, currentBalanceUsd, showExpectedBalances);
            if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
            {
                dialog.Owner = Application.Current.MainWindow;
            }

            if (dialog.ShowDialog() == true)
            {
                result = new CashDrawerCloseResult(
                    dialog.ActualClosingBalanceLocal,
                    dialog.ActualClosingBalanceUsd,
                    dialog.NextOpeningFundLocal,
                    dialog.NextOpeningFundUsd);
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    /// <summary>
    /// Los modales anidados (reporte de inventario -> Paso 9) deben quedar owned por la ventana
    /// activa; MainWindow esta deshabilitada mientras el primer modal esta abierto.
    /// </summary>
    public System.Threading.Tasks.Task<RegisterCustomerAdvanceResultDto?> ShowRegisterCustomerAdvanceDialogAsync(
        ViewModels.RegisterCustomerAdvanceViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<RegisterCustomerAdvanceResultDto?>(null);
        }

        using var _ = TrackModal();
        RegisterCustomerAdvanceResultDto? result = null;
        Action openDialog = () =>
        {
            var dialog = new RegisterCustomerAdvanceDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
            result = viewModel.Result;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task<RefundCustomerAdvanceResultDto?> ShowCashRefundAdvanceDialogAsync(
        ViewModels.CashRefundAdvanceViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<RefundCustomerAdvanceResultDto?>(null);
        }

        using var _ = TrackModal();
        RefundCustomerAdvanceResultDto? result = null;
        Action openDialog = () =>
        {
            var dialog = new CashRefundAdvanceDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
            result = viewModel.Result;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task ShowCustomerAdvanceTicketDialogAsync(
        ViewModels.CustomerAdvanceTicketViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.CompletedTask;
        }

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new CustomerAdvanceTicketDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.CompletedTask;
    }

    public System.Threading.Tasks.Task<ViewModels.RegisterReturnDialogResult?> ShowRegisterReturnDialogAsync(
        ViewModels.RegisterReturnViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<ViewModels.RegisterReturnDialogResult?>(null);
        }

        using var _ = TrackModal();
        ViewModels.RegisterReturnDialogResult? result = null;
        Action openDialog = () =>
        {
            var dialog = new RegisterReturnDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
            result = viewModel.DialogResult;
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    public System.Threading.Tasks.Task ShowReturnReceiptDialogAsync(
        ViewModels.ReturnReceiptViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.CompletedTask;
        }

        using var _ = TrackModal();
        Action openDialog = () =>
        {
            var dialog = new ReturnReceiptDialog(viewModel);
            var owner = ResolveActiveOwnerWindow();
            if (owner != null && owner != dialog)
            {
                dialog.Owner = owner;
            }

            dialog.ShowDialog();
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>
    /// S7: distribución multi-leg del vuelto. La ventana se abre modal (owner MainWindow) y
    /// devuelve null si el operador cancela o cierra sin confirmar.
    /// </summary>
    public System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<ChangeLegRequestDto>?> ShowChangeDistributionDialogAsync(
        ViewModels.ChangeDistributionViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        if (Application.Current == null)
        {
            return System.Threading.Tasks.Task.FromResult<System.Collections.Generic.IReadOnlyList<ChangeLegRequestDto>?>(null);
        }

        using var _ = TrackModal();
        System.Collections.Generic.IReadOnlyList<ChangeLegRequestDto>? result = null;
        Action openDialog = () =>
        {
            var dialog = new ChangeDistributionDialog(viewModel)
            {
                Owner = Application.Current.MainWindow,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            if (dialog.ShowDialog() == true)
            {
                result = viewModel.Result;
            }
        };

        if (Application.Current.Dispatcher.CheckAccess()) openDialog();
        else Application.Current.Dispatcher.Invoke(openDialog);

        return System.Threading.Tasks.Task.FromResult(result);
    }

    private static Window? ResolveActiveOwnerWindow()
    {
        if (Application.Current == null)
        {
            return null;
        }

        foreach (Window window in Application.Current.Windows)
        {
            if (window.IsActive && window.IsVisible)
            {
                return window;
            }
        }

        return Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible
            ? Application.Current.MainWindow
            : null;
    }
}

