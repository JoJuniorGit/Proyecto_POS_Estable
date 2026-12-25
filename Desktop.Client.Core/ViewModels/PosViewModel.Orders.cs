using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.DTOs;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class PosViewModel
{
    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand]
    private async Task ChangeCustomerAsync()
    {
        if (Cart.CurrentSale == null) return;
        if (_dialogService == null) return;

        var customer = await _dialogService.ShowCustomerPickerAsync(Cart.CurrentSale.CustomerId);
        if (customer == null) return;

        try
        {
            var updatedSale = await _salesService.UpdateSaleCustomerAsync(Cart.CurrentSale.Id, customer.Id);
            Cart.CurrentSale = updatedSale;
        }
        catch (Exception ex)
        {
            if (_dialogService != null) _dialogService.ShowError("Error", $"Error al asignar cliente: {ex.Message}");
        }
    }

    partial void OnSelectedSuggestionChanged(ProductQuickInfoDto? value)
    {
        AddManualPriceSuggestionCommand.NotifyCanExecuteChanged();
        ShowSupplierPricesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Muestra los precios registrados de las distribuidoras para el producto seleccionado en
    /// las sugerencias de búsqueda. Solo lectura; las listas se cargan desde Importación.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanShowSupplierPrices))]
    private async Task ShowSupplierPricesAsync()
    {
        var product = SelectedSuggestion;
        if (product == null || product.Id <= 0 || _dialogService == null) return;

        var dialogVm = new SupplierPricesDialogViewModel(_productService, product.Id, product.Name, product.SKU);
        await dialogVm.LoadAsync();
        _dialogService.ShowSupplierPricesDialog(dialogVm);
    }

    private bool CanShowSupplierPrices()
        => SelectedSuggestion is { Id: > 0 }
           && (_userSession == null || _userSession.CanMutateCatalog);

    [RelayCommand]
    private async Task AddSelectedSuggestionAsync(ProductQuickInfoDto? value)
    {
        if (IsProcessing) return;

        var product = value ?? SelectedSuggestion;
        if (product == null || product.Id <= 0) return;

        await _scannerLock.WaitAsync();
        try
        {
            await AddSelectedSuggestionCoreAsync(product);
        }
        finally
        {
            _scannerLock.Release();
        }
    }

    /// <summary>
    /// 8.151 (W4, R8/design D7): alta de un producto normal con precio manual capturado en el
    /// dialogo (USD/Bs.S validados, moneda faltante derivada). Reusa el alta protegida y el flujo
    /// T10; la rama de adelanto de efectivo queda intacta.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddManualPrice))]
    private async Task AddManualPriceSuggestionAsync()
    {
        if (IsProcessing) return;

        var product = SelectedSuggestion;
        if (product == null || product.Id <= 0 || product.IsGroupHeader || product.IsCashAdvance) return;
        if (_dialogService == null) return;

        var manualPrice = _dialogService.ShowManualPriceDialog(CurrentExchangeRate);
        if (manualPrice == null) return;

        await _scannerLock.WaitAsync();
        try
        {
            await AddSelectedSuggestionCoreAsync(product, manualPrice.UnitPriceUsd, manualPrice.UnitPriceLocal);
        }
        finally
        {
            _scannerLock.Release();
        }
    }

    private bool CanAddManualPrice()
        => !IsProcessing
           && SelectedSuggestion is { Id: > 0, IsGroupHeader: false, IsCashAdvance: false };

    private async Task AddSelectedSuggestionCoreAsync(ProductQuickInfoDto? value, decimal? manualPriceUsd = null, decimal? manualPriceLocal = null)
    {
        // Lazy-start: If sale is null, start one now
        if (Cart.CurrentSale == null)
        {
            await StartNewSaleAsync();

            // If still null after the attempt, the API is unreachable — abort with visible error
            if (Cart.CurrentSale == null)
            {
                if (_dialogService != null) _dialogService.ShowError("Connection Error", "Could not start a sale session. Please check that the server is running and try again.");
                return;
            }
        }

        if (value != null && value.Id > 0 && Cart.CurrentSale != null)
        {
            // ANEXO XIV: antes de agregar una línea, commitear las ediciones de cantidad
            // pendientes (tipeadas sin Enter) para que la reconstrucción del carrito no las
            // descarte — bug de sincronización UI/Modelo reportado por el mantenedor.
            await Cart.FlushAllQuantitiesAsync();

            if (value.IsGroupHeader)
            {
                var variant = await (_dialogService?.ShowVariantSelectionDialogAsync(value) ?? Task.FromResult<ProductDto?>(null));
                if (variant == null)
                {
                    SelectedSuggestion = null;
                    return;
                }

                value = new ProductQuickInfoDto
                {
                    Id = variant.Id,
                    Name = variant.Name,
                    SKU = variant.SKU,
                    PriceUSD = variant.PriceUSD,
                    PriceRetailUSD = variant.PriceRetailUSD,
                    PriceWholesaleUSD = variant.PriceWholesaleUSD,
                    PriceBsS = variant.PriceBsS,
                    StockQuantity = variant.StockQuantity,
                    IsActive = variant.IsActive
                };
            }

            decimal? customPriceUsd = manualPriceUsd;
            decimal? customPriceLocal = manualPriceLocal;

            if (value.IsCashAdvance)
            {
                if (CurrentExchangeRate <= 0)
                {
                    if (_dialogService != null) _dialogService.ShowWarning("Missing Rate", "Please set a valid Exchange Rate in the top header before requesting a cash advance.");
                    SelectedSuggestion = null;
                    return;
                }

                decimal? requestedBsS = _dialogService?.ShowCashAdvanceDialog();

                if (requestedBsS.HasValue && requestedBsS.Value > 0)
                {
                    decimal totalBsS = requestedBsS.Value * (1 + (value.ProfitPercentage / 100m));
                    customPriceUsd = totalBsS / CurrentExchangeRate;
                    customPriceLocal = totalBsS;
                }
                else
                {
                    SelectedSuggestion = null;
                    return;
                }
            }

            IsProcessing = true;
            try
            {
                Cart.CurrentSale = await _salesService.AddItemAsync(Cart.CurrentSale.Id, value.Id, 1, CurrentExchangeRate, customPriceUsd, customPriceLocal);
            }
            catch (AuthorizationRequiredException)
            {
                // 8.150 (T10, design D5/D7): el gate zero-trust rechazo el precio manual; el POS
                // arranca el flujo de espera bloqueante y reintenta con el token aprobado.
                await RunAuthorizationWaitFlowAsync(value, customPriceUsd, customPriceLocal);
            }
            catch (Exception ex)
            {
                if (_dialogService != null) _dialogService.ShowError("Error", $"Error adding item: {ex.Message}");
            }
            finally
            {
                IsProcessing = false;
                SearchText = string.Empty;
                SelectedSuggestion = null;
                Suggestions.Clear();
                HasSuggestions = false;
            }
        }
    }

    /// <summary>
    /// 8.150 (T10, design D7): arranca el dialogo de espera desde un alta con precio manual
    /// rechazada por el gate y traduce el desenlace a feedback del operador. El retry reejecuta
    /// AddItemAsync con el token aprobado; si la creacion del flujo falla, el POS queda usable con
    /// error visible (residual T9).
    /// </summary>
    private async Task RunAuthorizationWaitFlowAsync(ProductQuickInfoDto product, decimal? customPriceUsd, decimal? customPriceLocal)
    {
        var dialogService = _dialogService;
        var sale = Cart.CurrentSale;
        if (dialogService == null || sale == null)
        {
            return;
        }

        var context = new AuthorizationRequestContext
        {
            SaleId = sale.Id,
            ProductId = product.Id,
            ProductName = product.Name,
            Quantity = 1m,
            CustomUnitPriceUsd = customPriceUsd,
            CustomUnitPriceLocal = customPriceLocal,
            Terminal = Environment.MachineName
        };

        AuthorizationWaitResult? result;
        try
        {
            result = await dialogService.ShowAuthorizationWaitAsync(context, async token =>
            {
                var updatedSale = await _salesService.AddItemAsync(
                    sale.Id, product.Id, 1m, CurrentExchangeRate, customPriceUsd, customPriceLocal, token);
                Cart.CurrentSale = updatedSale;
            });
        }
        catch (Exception ex)
        {
            dialogService.ShowError("Autorización", string.IsNullOrWhiteSpace(ex.Message)
                ? "No se pudo iniciar la autorización remota."
                : $"No se pudo iniciar la autorización remota: {ex.Message}");
            return;
        }

        switch (result?.Outcome)
        {
            case AuthorizationWaitOutcome.Rejected:
                dialogService.ShowError("Autorización", string.IsNullOrWhiteSpace(result.RejectionReason)
                    ? AuthorizationWaitViewModel.RejectedMessage
                    : $"{AuthorizationWaitViewModel.RejectedMessage} {result.RejectionReason}");
                break;

            case AuthorizationWaitOutcome.Expired:
                dialogService.ShowWarning("Autorización", AuthorizationWaitViewModel.ExpiredMessage);
                break;

            case AuthorizationWaitOutcome.Failed:
                dialogService.ShowError("Autorización", string.IsNullOrWhiteSpace(result.Message)
                    ? "No se pudo iniciar la autorización remota."
                    : result.Message);
                break;
        }
    }

    [RelayCommand]
    private async Task CheckoutAsync()
    {
        if (IsProcessing) return;
        if (Cart.CurrentSale == null) return;

        await Cart.FlushAllQuantitiesAsync();

        if (!Cart.CartItems.Any())
        {
            if (_dialogService != null)
                _dialogService.ShowWarning("Validación", "El carrito está vacío. Por favor agregue productos antes de cobrar.");
            return;
        }

        if (CurrentExchangeRate <= 0)
        {
            if (_dialogService != null)
                _dialogService.ShowWarning("Tasa Requerida", "No se puede proceder al cobro. Por favor establezca una tasa de cambio válida en el encabezado.");
            return;
        }

        var checkoutVm = new CheckoutViewModel(Cart.CurrentSale, ActivePaymentMethods, _salesService, CurrentExchangeRate, _userSession, overrideSale: null, dialogService: _dialogService);
        object? result = null;
        bool wasPendingPickup = false;
        if (_dialogService != null)
        {
            result = await _dialogService.ShowModalAsync(checkoutVm, "RootDialog");
            wasPendingPickup = checkoutVm.IsPendingPickup;
        }
        checkoutVm.Dispose();

        if (result is int realInvoice)
        {
            if (realInvoice <= 0)
            {
                // 04-B: venta local sin número de factura ni impresión. El hub la aplicará una sola
                // vez al sincronizar y asignará el número interno.
                _dialogService?.ShowSuccessDialog(
                    "Venta registrada offline. Queda pendiente de sincronizar; el comprobante se emitirá al conectar con el hub.");
                WeakReferenceMessenger.Default.Send(new SaleCompletedNotificationMessage(0));
                StartNewSaleAsync().SafeFireAndForget("PosViewModel.Orders.PostOfflineCheckoutStartNewSale");
                return;
            }

            bool invoicingEnabled = _settingsService is null || await _settingsService.GetInvoicingEnabledAsync();
            string documentLabel = invoicingEnabled ? "Factura" : "Comprobante";
            string formattedMessage = wasPendingPickup
                ? $"{documentLabel} N° {realInvoice:D5}: Cuenta liquidada, stock descontado y enviada a Mercancía en Custodia."
                : (invoicingEnabled
                    ? $"¡Factura N° {realInvoice:D5} completada con éxito!"
                    : $"¡Comprobante N° {realInvoice:D5} generado con éxito!");
            string receiptActionLabel = "Guardar Recibo";

            var completedSaleId = Cart.CurrentSale?.Id;
            bool wantsReceipt = _dialogService?.ShowSuccessDialog(formattedMessage, receiptActionLabel) == true;

            if (wantsReceipt && completedSaleId.HasValue)
            {
                await OpenSaleReceiptAsync(completedSaleId.Value);
            }

            StartNewSaleAsync().SafeFireAndForget("PosViewModel.Orders.PostCheckoutStartNewSale");
        }
    }

    /// <summary>
    /// 8.254 (S4): elige una deuda abierta del cliente de la venta (total o parcial) y la agrega
    /// como línea cobrable del carrito. Requiere hub y cliente registrado.
    /// </summary>
    [RelayCommand]
    private async Task AddReceivableLineAsync()
    {
        if (IsProcessing) return;
        var sale = Cart.CurrentSale;
        if (sale == null) return;

        if (Desktop.Client.Sync.OfflineSalesService.IsLocalSaleId(sale.Id))
        {
            _dialogService?.ShowWarning("Deuda CxC", "Agregar una deuda al carrito requiere conexión con el hub.");
            return;
        }

        bool isDefaultCustomer = !sale.CustomerId.HasValue
            || sale.Customer?.IsDefault == true
            || string.IsNullOrWhiteSpace(sale.CustomerName)
            || sale.CustomerName.Contains("Consumidor Final", StringComparison.OrdinalIgnoreCase)
            || sale.CustomerName.Contains("Cliente General", StringComparison.OrdinalIgnoreCase)
            || sale.CustomerName.Contains("general", StringComparison.OrdinalIgnoreCase);
        if (isDefaultCustomer)
        {
            _dialogService?.ShowWarning("Deuda CxC", "Seleccione un cliente registrado en la venta para agregar una deuda.");
            return;
        }

        if (CurrentExchangeRate <= 0)
        {
            _dialogService?.ShowWarning("Tasa Requerida", "No se puede agregar la deuda sin una tasa de cambio válida.");
            return;
        }

        if (_dialogService == null) return;

        try
        {
            var book = await _salesService.GetCreditReceivablesAsync(new CreditReceivablesFilterClientDto
            {
                CustomerId = sale.CustomerId!.Value,
                Page = 1,
                PageSize = 200
            });
            var openReceivables = book.Items.Where(item => item.IsOpen).ToList();
            if (openReceivables.Count == 0)
            {
                _dialogService.ShowWarning("Deuda CxC", "El cliente no posee deudas abiertas con saldo pendiente.");
                return;
            }

            var dialogVm = new AddReceivableLineDialogViewModel(
                _salesService,
                _dialogService,
                sale.Id,
                sale.CustomerId!.Value,
                sale.CustomerName ?? "Cliente",
                CurrentExchangeRate,
                openReceivables);
            var updatedSale = await _dialogService.ShowModalAsync(dialogVm, "RootDialog") as SaleDto;
            if (updatedSale != null)
            {
                Cart.CurrentSale = updatedSale;
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Deuda CxC", $"No se pudo agregar la deuda al carrito: {ex.Message}");
        }
    }

    private async Task OpenSaleReceiptAsync(int saleId)
    {
        try
        {
            var bytes = await _salesService.GetReceiptAsync(saleId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService?.ShowWarning("Recibo", "El recibo aún no está disponible para esta venta.");
                return;
            }

            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CommandCenterReceipts");
            System.IO.Directory.CreateDirectory(dir);
            var filePath = System.IO.Path.Combine(dir, $"Recibo_{saleId}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf");
            System.IO.File.WriteAllBytes(filePath, bytes);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (System.Exception ex)
        {
            _dialogService?.ShowError("Recibo", $"No se pudo abrir el recibo: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task HoldOrderAsync()
    {
        if (IsProcessing) return;
        if (Cart.CurrentSale == null) return;

        await Cart.FlushAllQuantitiesAsync();

        if (!Cart.CartItems.Any())
        {
            if (_dialogService != null) _dialogService.ShowWarning("Validación", "El carrito está vacío. Agregue productos antes de guardar en espera.");
            return;
        }

        if (CurrentExchangeRate <= 0)
        {
            if (_dialogService != null) _dialogService.ShowWarning("Tasa Requerida", "No se puede guardar en espera. Por favor establezca una tasa de cambio válida.");
            return;
        }

        if (_dialogService == null) return;

        var sale = Cart.CurrentSale;

        // El hold nunca se ejecuta sin confirmación explícita del operador en el modal.
        var selectedCustomer = await _dialogService.ShowHoldSaleDialogAsync(
            sale.Customer,
            Cart.TotalAmountLocal,
            Cart.TotalUsdEffective);

        if (selectedCustomer == null)
        {
            return;
        }

        if (selectedCustomer.IsDefault || selectedCustomer.CedulaOrRif == "V-00000000")
        {
            _dialogService.ShowWarning(
                "Cliente Inválido",
                "No se puede guardar en espera a nombre del Consumidor Final.");
            return;
        }

        IsProcessing = true;
        try
        {
            if (sale.CustomerId != selectedCustomer.Id)
            {
                try
                {
                    Cart.CurrentSale = await _salesService.UpdateSaleCustomerAsync(sale.Id, selectedCustomer.Id);
                }
                catch (Exception ex)
                {
                    _dialogService.ShowError("Error", $"Error al asignar cliente: {ex.Message}");
                    return;
                }
            }

            var request = new HoldSaleRequestDto
            {
                CustomerId = selectedCustomer.Id,
                ExchangeRate = CurrentExchangeRate,
                IsProductDelivered = false,
                InitialPayments = null
            };

            var heldSale = await _salesService.HoldSaleAsync(sale.Id, request);

            string customerName = heldSale.CustomerName ?? selectedCustomer.Name ?? "Cliente";
            string successMsg = $"¡Pedido #{heldSale.Id} guardado exitosamente en Pedidos Guardados para {customerName}!";

            _dialogService.ShowSuccessDialog(successMsg);

            await StartNewSaleAsync();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error", $"Error al guardar pedido en espera: {ex.Message}");
        }
        finally
        {
            IsProcessing = false;
        }
    }

    [RelayCommand]
    private async Task TogglePriceListAsync()
    {
        if (Cart.CurrentSale == null || IsProcessing) return;
        string nextType = Cart.IsWholesalePriceList ? "Retail" : "Wholesale";
        await Cart.SetPriceListAsync(nextType);
    }

    [RelayCommand]
    private async Task ClearCartAsync()
    {
        if (Cart.CurrentSale == null || !Cart.CartItems.Any() || IsProcessing) return;

        bool confirmed = _dialogService != null
            ? _dialogService.ShowConfirm("Cancelar Venta (F8)", "¿Está seguro de que desea cancelar la venta actual y limpiar el carrito?")
            : false;

        if (confirmed)
        {
            await StartNewSaleAsync();
        }
    }

    [RelayCommand]
    private void CancelOrClear()
    {
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            SearchText = string.Empty;
            Suggestions.Clear();
            HasSuggestions = false;
        }
    }

    [RelayCommand]
    private async Task SyncExchangeRateAsync()
    {
        try
        {
            await _exchangeRateService.SyncBcvAsync();
            OnPropertyChanged(nameof(CurrentExchangeRate));
            OnPropertyChanged(nameof(IsRateOutdated));
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogWarn($"[PosViewModel] Error al sincronizar tasa BCV: {ex.Message}", "PosSync");
            _dialogService?.ShowError("Error de Sincronización", $"No se pudo sincronizar la tasa BCV oficial: {ex.Message}");
        }
    }
}
