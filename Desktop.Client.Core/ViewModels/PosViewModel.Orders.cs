using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class PosViewModel
{
    private readonly IdempotentAttemptKey _itemAttemptKey = new();
    private readonly IdempotentAttemptKey _holdAttemptKey = new();
    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
        Suggestions.Clear();
        HasSuggestions = false;
        HasSearchNotFound = false;
        SearchNotFoundMessage = string.Empty;
    }

    [RelayCommand]
    private async Task ChangeCustomerAsync()
    {
        if (Cart.CurrentSale == null) return;
        if (_dialogService == null) return;

        CustomerDto? customer;
        try
        {
            customer = await _dialogService.ShowCustomerPickerAsync(Cart.CurrentSale.CustomerId);
        }
        finally
        {
            // El selector es una ventana hija: al cerrarse (selección, cancelación o fallo) el POS
            // recupera el foco de teclado y sus atajos sin exigir un clic previo.
            WeakReferenceMessenger.Default.Send(new CustomerPickerDialogClosedMessage());
        }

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
    }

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
    /// Enter contract shared with the edit-order modal: the popup's active/first item wins;
    /// without a selectable suggestion the typed value is treated as a scanned code. The wedge
    /// listener already handles physical scanners before this command runs.
    /// </summary>
    [RelayCommand]
    private async Task SubmitSearchOrScanAsync(ProductQuickInfoDto? selected)
    {
        if (IsProcessing) return;

        if (selected is { Id: > 0 })
        {
            SelectedSuggestion = selected;
            await AddSelectedSuggestionAsync(selected);
            return;
        }

        if (SelectedSuggestion is { Id: > 0 } current)
        {
            await AddSelectedSuggestionAsync(current);
            return;
        }

        if (Suggestions.Count > 0)
        {
            var query = SearchText?.Trim();
            var exact = Suggestions.FirstOrDefault(item =>
                item.Id > 0
                && !string.IsNullOrWhiteSpace(item.SKU)
                && string.Equals(item.SKU.Trim(), query, StringComparison.OrdinalIgnoreCase));
            var target = exact ?? Suggestions.FirstOrDefault(item => item.Id > 0);

            if (target != null)
            {
                SelectedSuggestion = target;
                await AddSelectedSuggestionAsync(target);
                return;
            }
        }

        var typedCode = SearchText?.Trim();
        if (!string.IsNullOrWhiteSpace(typedCode) && BarcodeValidator.IsValidBarcode(typedCode))
        {
            await AddProductByCodeAsync(typedCode);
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
        if (IsSalesLocked)
        {
            _dialogService?.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

        var (target, cartLine) = ResolveManualPriceTargetWithLine();
        if (target == null) return;
        if (_dialogService == null) return;

        var product = target;
        int? replaceSaleItemId = null;
        decimal? initialQuantity = null;

        if (cartLine?.Model is { } line)
        {
            replaceSaleItemId = cartLine.Id;
            initialQuantity = line.Quantity;
            product = await TryBuildCatalogProductAsync(line);
        }

        var manualPrice = initialQuantity.HasValue
            ? _dialogService.ShowManualPriceDialog(CurrentExchangeRate, product, initialQuantity)
            : _dialogService.ShowManualPriceDialog(CurrentExchangeRate, product);
        if (manualPrice == null) return;

        await _scannerLock.WaitAsync();
        try
        {
            await AddSelectedSuggestionCoreAsync(product, manualPrice.UnitPriceUsd, manualPrice.UnitPriceLocal, manualPrice.Quantity, replaceSaleItemId);
        }
        finally
        {
            _scannerLock.Release();
        }
    }

    [RelayCommand]
    public async Task HandleManualPriceShortcutAsync()
    {
        if (IsProcessing) return;

        if (AddManualPriceSuggestionCommand.CanExecute(null))
        {
            await AddManualPriceSuggestionCommand.ExecuteAsync(null);
            return;
        }

        _dialogService?.ShowWarning("Precio manual (F6)", "Seleccione un producto para fijar precio manual (F6).");
    }

    private (ProductQuickInfoDto? Product, CartItemViewModel? CartLine) ResolveManualPriceTargetWithLine()
    {
        if (SelectedSuggestion is { Id: > 0, IsGroupHeader: false, IsCashAdvance: false } selected)
        {
            return (selected, null);
        }

        if (Suggestions.Count == 1 && Suggestions[0] is { Id: > 0, IsGroupHeader: false, IsCashAdvance: false } single)
        {
            return (single, null);
        }

        if (Cart.SelectedSaleItem is { Model: { ProductId: > 0 } lineModel } line)
        {
            return (new ProductQuickInfoDto
            {
                Id = lineModel.ProductId,
                Name = lineModel.ProductName,
                PriceUSD = lineModel.UnitPrice,
                PriceBsS = lineModel.UnitPriceBsS,
                IsFractional = lineModel.IsFractional,
                UnitOfMeasure = lineModel.UnitOfMeasure,
                IsActive = true
            }, line);
        }

        return (null, null);
    }

    private ProductQuickInfoDto? ResolveManualPriceTarget() => ResolveManualPriceTargetWithLine().Product;

    /// <summary>
    /// Al editar una fila del carrito se usa el precio base de catálogo para la comparativa; si el
    /// catálogo no responde, cae al snapshot de la línea para no bloquear el flujo.
    /// </summary>
    private async Task<ProductQuickInfoDto> TryBuildCatalogProductAsync(SaleItemDto line)
    {
        try
        {
            var catalog = await _productService.GetByIdAsync(line.ProductId);
            if (catalog is not null)
            {
                return new ProductQuickInfoDto
                {
                    Id = catalog.Id,
                    Name = catalog.Name,
                    SKU = catalog.SKU,
                    PriceUSD = catalog.PriceRetailUSD > 0m ? catalog.PriceRetailUSD : catalog.PriceUSD,
                    PriceRetailUSD = catalog.PriceRetailUSD,
                    PriceWholesaleUSD = catalog.PriceWholesaleUSD,
                    PriceBsS = catalog.PriceBsS,
                    IsFractional = catalog.IsFractional,
                    UnitOfMeasure = catalog.UnitOfMeasure,
                    StockQuantity = catalog.StockQuantity,
                    IsCashAdvance = catalog.IsCashAdvance,
                    IsGroupHeader = catalog.IsGroupHeader,
                    IsActive = catalog.IsActive,
                    RoundingRuleCashBs = catalog.RoundingRuleCashBs
                };
            }
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogWarning(
                $"No se pudo cargar el precio base del producto {line.ProductId}: {ex.Message}",
                nameof(PosViewModel));
        }

        return new ProductQuickInfoDto
        {
            Id = line.ProductId,
            Name = line.ProductName,
            PriceUSD = line.UnitPrice,
            PriceBsS = line.UnitPriceBsS,
            IsFractional = line.IsFractional,
            UnitOfMeasure = line.UnitOfMeasure,
            IsActive = true
        };
    }

    private bool CanAddManualPrice()
        => !IsProcessing && ResolveManualPriceTarget() != null;

    private async Task AddSelectedSuggestionCoreAsync(ProductQuickInfoDto? value, decimal? manualPriceUsd = null, decimal? manualPriceLocal = null, decimal quantity = 1m, int? replaceSaleItemId = null)
    {
        if (IsSalesLocked)
        {
            _dialogService?.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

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
                string attemptSignature = BuildItemAttemptSignature(Cart.CurrentSale.Id, value.Id, quantity, customPriceUsd, customPriceLocal, replaceSaleItemId);
                string attemptKey = _itemAttemptKey.GetOrCreate(attemptSignature);
                Cart.CurrentSale = await AddItemForAttemptAsync(
                    Cart.CurrentSale.Id, value.Id, quantity, CurrentExchangeRate, customPriceUsd, customPriceLocal, null, attemptKey, replaceSaleItemId);
                _itemAttemptKey.Reset();
            }
            catch (AuthorizationRequiredException)
            {
                // 8.150 (T10, design D5/D7): el gate zero-trust rechazo el precio manual; el POS
                // arranca el flujo de espera bloqueante y reintenta con el token aprobado.
                await RunAuthorizationWaitFlowAsync(value, customPriceUsd, customPriceLocal, quantity, replaceSaleItemId);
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
                HasSearchNotFound = false;
                SearchNotFoundMessage = string.Empty;
            }
        }
    }

    /// <summary>
    /// 8.150 (T10, design D7): arranca el dialogo de espera desde un alta con precio manual
    /// rechazada por el gate y traduce el desenlace a feedback del operador. El retry reejecuta
    /// AddItemAsync con el token aprobado; si la creacion del flujo falla, el POS queda usable con
    /// error visible (residual T9).
    /// </summary>
    private async Task RunAuthorizationWaitFlowAsync(ProductQuickInfoDto product, decimal? customPriceUsd, decimal? customPriceLocal, decimal quantity = 1m, int? replaceSaleItemId = null)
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
            Quantity = quantity,
            CustomUnitPriceUsd = customPriceUsd,
            CustomUnitPriceLocal = customPriceLocal,
            BasePriceUsd = product.PriceUSD,
            BasePriceLocal = product.PriceBsS > 0m
                ? product.PriceBsS
                : PricingCalculator.ToBsSCeiling(product.PriceUSD, CurrentExchangeRate),
            Terminal = Environment.MachineName
        };

        AuthorizationWaitResult? result;
        try
        {
            string attemptKey = _itemAttemptKey.GetOrCreate(
                BuildItemAttemptSignature(sale.Id, product.Id, quantity, customPriceUsd, customPriceLocal, replaceSaleItemId));
            result = await dialogService.ShowAuthorizationWaitAsync(context, async token =>
            {
                var updatedSale = await AddItemForAttemptAsync(
                    sale.Id, product.Id, quantity, CurrentExchangeRate, customPriceUsd, customPriceLocal, token, attemptKey, replaceSaleItemId);
                _itemAttemptKey.Reset();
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

    private async Task<SaleDto> AddItemForAttemptAsync(
        int saleId,
        int productId,
        decimal quantity,
        decimal exchangeRate,
        decimal? customPriceUsd,
        decimal? customPriceLocal,
        string? authorizationToken,
        string idempotencyKey,
        int? replaceSaleItemId = null)
    {
        if (_salesService is IIdempotentSalesAttempts attempts)
        {
            return await attempts.AddItemWithIdempotencyKeyAsync(
                saleId, productId, quantity, exchangeRate, customPriceUsd, customPriceLocal, authorizationToken, idempotencyKey, replaceSaleItemId: replaceSaleItemId);
        }

        // Legacy test doubles keep their 6/7-argument contract; the production service owns the key.
        return await _salesService.AddItemAsync(
            saleId, productId, quantity, exchangeRate, customPriceUsd, customPriceLocal, authorizationToken, replaceSaleItemId: replaceSaleItemId);
    }

    private static string BuildItemAttemptSignature(int saleId, int productId, decimal quantity, decimal? customPriceUsd, decimal? customPriceLocal, int? replaceSaleItemId = null)
        => IdempotentAttemptSignature.Build(new
        {
            SaleId = saleId,
            ProductId = productId,
            Quantity = quantity,
            CustomUnitPriceUsd = customPriceUsd,
            CustomUnitPriceLocal = customPriceLocal,
            ReplaceSaleItemId = replaceSaleItemId
        });

    private async Task<SaleDto> HoldSaleForAttemptAsync(int saleId, HoldSaleRequestDto request, string idempotencyKey)
    {
        if (_salesService is IIdempotentSalesAttempts attempts)
        {
            return await attempts.HoldSaleWithIdempotencyKeyAsync(saleId, request, idempotencyKey);
        }

        return await _salesService.HoldSaleAsync(saleId, request);
    }

    private string BuildHoldAttemptSignature(int saleId, int customerId, HoldSaleRequestDto request)
        => IdempotentAttemptSignature.Build(new
        {
            SaleId = saleId,
            CustomerId = customerId,
            request.ExchangeRate,
            request.IsProductDelivered,
            request.InitialPayments,
            Items = Cart.CartItems.Select(item => new
            {
                item.Id,
                item.UnitPrice,
                Quantity = item.Model.Quantity
            })
        });

    [RelayCommand]
    private async Task CheckoutAsync()
    {
        if (IsProcessing) return;
        if (IsSalesLocked)
        {
            _dialogService?.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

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

        var checkoutVm = new CheckoutViewModel(
            Cart.CurrentSale,
            ActivePaymentMethods,
            _salesService,
            CurrentExchangeRate,
            _userSession,
            overrideSale: null,
            dialogService: _dialogService,
            customerCreditService: _customerCreditService,
            exchangeContext: ActiveExchangeContext,
            salesReturnService: _salesReturnService,
            lockService: _lockService,
            isSalesLocked: IsSalesLocked,
            isCashOperationsLocked: IsCashOperationsLocked);
        object? result = null;
        bool wasCreditSale = false;
        bool wasPendingPickup = false;
        decimal financedUsd = 0m;
        if (_dialogService != null)
        {
            result = await _dialogService.ShowModalAsync(checkoutVm, "RootDialog");
            wasCreditSale = checkoutVm.IsCreditMode;
            wasPendingPickup = checkoutVm.IsPendingPickup;
            financedUsd = checkoutVm.FinancedUSD;
        }
        checkoutVm.Dispose();
        WeakReferenceMessenger.Default.Send(new CheckoutDialogClosedMessage());

        if (result is SalesReturnResultDto exchangeReturn)
        {
            CancelExchangeMode();
            WeakReferenceMessenger.Default.Send(new Desktop.Client.Messages.SalesReturnCompletedMessage(exchangeReturn));
            await ReturnFlowHelper.OpenReturnTicketByIdAsync(exchangeReturn.Id, _salesReturnService, _dialogService);
            StartNewSaleAsync().SafeFireAndForget("PosViewModel.Orders.PostExchangeStartNewSale");
            return;
        }

        if (result is int realInvoice)
        {
            string formattedMessage;
            string receiptActionLabel;

            if (wasCreditSale)
            {
                formattedMessage = $"¡Venta a crédito completada! Factura N° {realInvoice:D5} emitida; " +
                    $"saldo financiado USD {financedUsd:N2}.";
                receiptActionLabel = "Guardar Comprobante de Crédito";
            }
            else
            {
                formattedMessage = wasPendingPickup
                    ? $"Factura N° {realInvoice:D5}: Cuenta liquidada, stock descontado y enviada a Mercancía en Custodia."
                    : $"¡Factura N° {realInvoice:D5} completada con éxito!";
                receiptActionLabel = "Guardar Recibo";
            }

            var completedSaleId = Cart.CurrentSale?.Id;
            bool wantsReceipt = _dialogService?.ShowSuccessDialog(formattedMessage, receiptActionLabel) == true;

            if (wantsReceipt && completedSaleId.HasValue)
            {
                if (wasCreditSale)
                {
                    await OpenCreditSaleReceiptAsync(completedSaleId.Value);
                }
                else
                {
                    await OpenSaleReceiptAsync(completedSaleId.Value);
                }
            }

            StartNewSaleAsync().SafeFireAndForget("PosViewModel.Orders.PostCheckoutStartNewSale");
        }
    }

    private async Task OpenCreditSaleReceiptAsync(int saleId)
    {
        try
        {
            var bytes = await _salesService.GetCreditSaleReceiptAsync(saleId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService?.ShowWarning("Comprobante de Crédito", "El comprobante de venta a crédito aún no está disponible.");
                return;
            }

            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CommandCenterReceipts");
            System.IO.Directory.CreateDirectory(dir);
            var filePath = System.IO.Path.Combine(dir, $"Comprobante_Venta_Credito_{saleId}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf");
            System.IO.File.WriteAllBytes(filePath, bytes);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch (System.Exception ex)
        {
            _dialogService?.ShowError("Comprobante de Crédito", $"No se pudo abrir el comprobante: {ex.Message}");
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
        if (IsSalesLocked)
        {
            _dialogService?.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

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

            string attemptKey = _holdAttemptKey.GetOrCreate(
                BuildHoldAttemptSignature(sale.Id, selectedCustomer.Id, request));
            var heldSale = await HoldSaleForAttemptAsync(sale.Id, request, attemptKey);
            _holdAttemptKey.Reset();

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
        if (IsSalesLocked)
        {
            _dialogService?.ShowWarning("Ventas Cerradas", ShiftOperationalLockConstants.SalesLockedMessage);
            return;
        }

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
            HasSearchNotFound = false;
            SearchNotFoundMessage = string.Empty;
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
