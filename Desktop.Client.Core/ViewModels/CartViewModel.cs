using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Core.Common;
using Core.DTOs;
using Core.Logging;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.Validation;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

/// <summary>
/// ViewModel dedicated to managing the shopping cart state and operations.
/// Subscribes to exchange rate changes to provide real-time price updates.
/// </summary>
public partial class CartViewModel : ObservableObject, System.IDisposable
{
    // 8.149 / CLEAN-02: mensajes exactos del spec para el resultado del rollback de cantidades.
    private const string QuantityRollbackMessage = "No se pudo actualizar la cantidad. Se restauró el valor del servidor.";
    private const string QuantityStaleWarningMessage = "No se pudo actualizar la cantidad y no se pudo restaurar el estado. Verifique el carrito antes de cobrar.";

    private readonly ISalesService _salesService;
    private readonly IExchangeRateService _exchangeRateService;
    private readonly IDialogService? _dialogService;
    private readonly IDispatcherInvoker _dispatcherInvoker;
    private readonly ISaleRecoveryStore? _recoveryStore;
    private readonly ISettingsService? _settingsService;
    private bool _preserveRecoveryClearOnce;
    private readonly List<Task> _pendingQuantityCommits = new();

    // 8.185-T5 (S1/S2): toggle nunca-hacia-abajo vigente para el Bs.S efectivo de las líneas.
    // Una lectura al iniciar y refresco por mensaje: 0 consultas por recálculo.
    private bool _neverRoundDownCashBs = true;

    public CartViewModel(ISalesService salesService, IExchangeRateService exchangeRateService, IDialogService? dialogService = null, IDispatcherInvoker? dispatcherInvoker = null, ISaleRecoveryStore? recoveryStore = null, ISettingsService? settingsService = null)
    {
        _salesService = salesService;
        _exchangeRateService = exchangeRateService;
        _dialogService = dialogService;
        _dispatcherInvoker = dispatcherInvoker ?? new InlineDispatcherInvoker();
        _recoveryStore = recoveryStore;
        // 8.185-T5 (S1): política global opcional (sin servicio rigen los defaults del sistema).
        _settingsService = settingsService;

        // Reactive sync: When the rate changes, update all items and totals at once.
        WeakReferenceMessenger.Default.Register<ExchangeRateChangedMessage>(this, (r, m) =>
        {
            UpdateAllPrices(m.Value);
        });

        // 8.185-T5 (S2b): políticas globales guardadas en Ajustes → aplicar en memoria el toggle
        // y recomputar el Bs.S efectivo de las líneas vivas (la regla por línea es snapshot).
        WeakReferenceMessenger.Default.Register<PricingPoliciesChangedMessage>(this, (r, m) =>
        {
            ((CartViewModel)r).ApplyPricingPolicies(m.Value);
        });

        // 8.185-T5 (S1): lectura única de la política global al iniciar.
        if (_settingsService != null)
        {
            LoadPricingPoliciesAsync().SafeFireAndForget("CartViewModel.LoadPricingPolicies");
        }

        // Reactive sync: When active sale changes in SalesService, update Cart state.
        // A same-instance customer-only update still needs header property notifications.
        WeakReferenceMessenger.Default.Register<CurrentSaleChangedMessage>(this, (r, m) =>
        {
            var cart = (CartViewModel)r;
            if (m.Value != null && ReferenceEquals(cart.CurrentSale, m.Value))
            {
                cart.NotifyCustomerIdentityChanged();
                return;
            }

            cart.CurrentSale = m.Value;
        });

        // Reactive sync: When OnHold sales are recalculated on server, refresh if current sale is OnHold
        WeakReferenceMessenger.Default.Register<OnHoldSalesRefreshMessage>(this, async (r, m) =>
        {
            if (CurrentSale != null && CurrentSale.Status == "OnHold")
            {
                try
                {
                    var updated = await _salesService.GetSaleAsync(CurrentSale.Id);
                    CurrentSale = updated;
                }
                catch (System.Exception ex)
                {
                    // Best-effort: refresco de fondo; se registra para diagnóstico sin interrumpir el flujo.
                    ClientStateLogger.LogError($"Fallo al refrescar la venta en espera #{CurrentSale?.Id}: {ex.Message}", nameof(CartViewModel));
                }
            }
        });
    }

    private ObservableCollection<CartItemViewModel> _cartItems = new();
    public ObservableCollection<CartItemViewModel> CartItems
    {
        get => _cartItems;
        private set => SetProperty(ref _cartItems, value);
    }

    private CartItemViewModel? _selectedSaleItem;
    public CartItemViewModel? SelectedSaleItem
    {
        get => _selectedSaleItem;
        set => SetProperty(ref _selectedSaleItem, value);
    }

    private decimal _totalUsd;
    public decimal TotalUSD
    {
        get => _totalUsd;
        set => SetProperty(ref _totalUsd, value);
    }

    private decimal _subtotal;
    public decimal Subtotal
    {
        get => _subtotal;
        set => SetProperty(ref _subtotal, value);
    }

    private bool _isEmpty = true;
    public bool IsEmpty
    {
        get => _isEmpty;
        set => SetProperty(ref _isEmpty, value);
    }

    public decimal SubtotalLocal => IsLivePendingSale
        ? LiveTotalBsS
        : CurrentSale?.SubtotalBsS > 0
            ? CurrentSale.SubtotalBsS
            : Core.Helpers.PricingCalculator.RoundToDigital(Subtotal * _exchangeRateService.CurrentRate);

    public decimal TotalAmountLocal => IsLivePendingSale
        ? LiveTotalBsS
        : CurrentSale?.TotalBsS > 0
            ? CurrentSale.TotalBsS
            : Core.Helpers.PricingCalculator.RoundToDigital(TotalUSD * _exchangeRateService.CurrentRate);

    /// <summary>
    /// Sincronización USD efectivo (ANEXO XII): $ mostrado = inverso del Bs.S EFECTIVO que se
    /// cobra (TotalAmountLocal / tasa), no la suma canónica de precios base. Solo display: el
    /// TotalUSD canónico sigue rigiendo gates, mensajes y recuperación. La tasa se resuelve con
    /// la misma prioridad que UpdateCollection (histórico ⇒ AppliedRate congelado; vivo ⇒ tasa
    /// vigente). Sin tasa válida cae al canónico para no mostrar un monto inventado.
    /// </summary>
    public decimal TotalUsdEffective
    {
        get
        {
            bool isHistorical = CurrentSale != null && CurrentSale.Status != "Pending";
            decimal current = _exchangeRateService.CurrentRate;
            decimal rate = isHistorical
                ? (CurrentSale!.AppliedRate > 0 ? CurrentSale.AppliedRate : current)
                : (current > 0 ? current : CurrentSale?.AppliedRate ?? 0m);
            return rate > 0m
                ? Core.Helpers.PricingCalculator.ToUSD(TotalAmountLocal, rate)
                : TotalUSD;
        }
    }

    private bool IsLivePendingSale => CurrentSale is { Status: "Pending" } && CartItems.Count > 0;

    public bool HasUncommittedItems => CurrentSale is { Status: "Pending" } && CartItems.Count > 0;

    private decimal LiveTotalBsS => Core.Helpers.PricingCalculator.RoundToDigital(CartItems.Sum(c => c.SubtotalBsS));

    private SaleDto? _currentSale;
    public SaleDto? CurrentSale
    {
        get => _currentSale;
        set
        {
            if (SetProperty(ref _currentSale, value))
            {
                OnPropertyChanged(nameof(CustomerName));
                OnPropertyChanged(nameof(CustomerCedula));
                OnPropertyChanged(nameof(PriceListType));
                OnPropertyChanged(nameof(IsWholesalePriceList));
                UpdateCollection();
            }
        }
    }

    public string CustomerName => _currentSale?.CustomerName ?? "Consumidor Final";
    public string CustomerCedula => _currentSale?.CustomerCedula ?? "V-00000000";

    /// <summary>Refresca el encabezado de cliente del POS cuando la venta activa se actualiza in-place.</summary>
    public void NotifyCustomerIdentityChanged()
    {
        OnPropertyChanged(nameof(CustomerName));
        OnPropertyChanged(nameof(CustomerCedula));
        OnPropertyChanged(nameof(CurrentSale));
        PersistRecoveryState();
    }
    public string PriceListType => _currentSale?.PriceListType ?? "Retail";
    public bool IsWholesalePriceList => PriceListType == "Wholesale";

    [RelayCommand]
    public async Task SetPriceListAsync(string type)
    {
        if (CurrentSale == null || string.Equals(CurrentSale.PriceListType, type, System.StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var updated = await _salesService.UpdatePriceListAsync(CurrentSale.Id, type);
            CurrentSale = updated;
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al actualizar la lista de precios de la venta #{CurrentSale?.Id}: {ex.Message}", nameof(CartViewModel));
            if (_dialogService != null) _dialogService.ShowWarning("Lista de Precios", ex.Message);
        }
    }

    public void UpdateCollection()
    {
        void DoUpdate()
        {
            if (CurrentSale != null)
            {
                var idToRestore = SelectedSaleItem?.Id;

                CartItems.Clear();
                bool isHistorical = CurrentSale.Status != "Pending";
                // Fix desincronización al recuperar pedido: en ventas Pending los Bs.S se derivan de la
                // tasa VIGENTE (rate-first), igual que UpdateAllPrices cuando la tasa cambia en runtime.
                // El AppliedRate persistido queda solo como fallback si la tasa vigente aún no está
                // cargada (arranque offline). Antes, un pedido recuperado tras un cierre inesperado
                // mostraba la tasa vieja en la tabla mientras el modal de cobro usaba la nueva.
                decimal currentRate = _exchangeRateService.CurrentRate;
                decimal rateToUse = isHistorical
                    ? (CurrentSale.AppliedRate > 0 ? CurrentSale.AppliedRate : currentRate)
                    : (currentRate > 0 ? currentRate : CurrentSale.AppliedRate);
                foreach (var item in CurrentSale.Items)
                {
                    CartItems.Add(new CartItemViewModel(item, RecalculateTotals, rateToUse, isHistorical, CommitItemQuantityAsync, _neverRoundDownCashBs));
                }

                RecalculateTotals();
                IsEmpty = !CartItems.Any();

                if (idToRestore.HasValue)
                    SelectedSaleItem = CartItems.FirstOrDefault(i => i.Id == idToRestore.Value);
            }
            else
            {
                CartItems.Clear();
                RecalculateTotals();
                IsEmpty = true;
            }

            PersistRecoveryState();
        }

        _dispatcherInvoker.Invoke(DoUpdate);
    }

    private void PersistRecoveryState()
    {
        try
        {
            if (CurrentSale is { Status: "Pending" } sale && CartItems.Count > 0)
            {
                _recoveryStore?.Save(new SaleRecoverySnapshot
                {
                    SaleId = sale.Id,
                    CustomerName = sale.CustomerName,
                    ItemCount = CartItems.Count,
                    TotalUSD = sale.TotalUSD,
                    Status = sale.Status,
                    SavedAtUtc = DateTime.UtcNow
                });
            }
            else if (_preserveRecoveryClearOnce)
            {
                _preserveRecoveryClearOnce = false;
            }
            else
            {
                _recoveryStore?.Clear();
            }
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"No se pudo persistir el snapshot de recuperación del carrito: {ex.Message}", nameof(CartViewModel));
        }
    }

    public void PreserveRecoverySnapshotOnNextClear()
    {
        _preserveRecoveryClearOnce = true;
    }

    private void RecalculateTotals()
    {
        decimal newSubtotal = CartItems.Sum(c => c.Subtotal);
        Subtotal = newSubtotal;
        TotalUSD = Subtotal;

        if (CurrentSale != null)
        {
            CurrentSale.TotalUSD = TotalUSD;
            CurrentSale.Subtotal = Subtotal;
            // We NO LONGER overwrite the backend's precise BsS calculations (CurrentSale.TotalBsS / SubtotalBsS)
            // with client-side recalculations, as this caused the price explosion bug.
        }

        OnPropertyChanged(nameof(TotalAmountLocal));
        OnPropertyChanged(nameof(SubtotalLocal));
        OnPropertyChanged(nameof(TotalUsdEffective));

        // Notify other components (like Checkout) that the cart has changed
        WeakReferenceMessenger.Default.Send(new CartUpdatedMessage(TotalUSD));
    }

    /// <summary>
    /// Mass notification pattern to refresh all prices when the exchange rate changes.
    /// Skips update if the cart is displaying a historical sale (Completed/Cancelled) with a frozen AppliedRate.
    /// Re-fetches OnHold sales from server to get accurate recalculated totals and items.
    /// </summary>
    public void UpdateAllPrices(decimal newRate)
    {
        if (CurrentSale != null)
        {
            if (CurrentSale.Status == "OnHold")
            {
                // 8.9-M14: sin Task.Run para I/O pura (GetSaleAsync es async, no bloquea);
                // se despacha en background implícito del await con fire-and-forget sancionado.
                RefreshOnHoldSaleAsync().SafeFireAndForget("CartViewModel.UpdateAllPrices");
                return;
            }

            // Guard: Do NOT overwrite completed or cancelled sale rates.
            if (CurrentSale.Status != "Pending")
                return;
        }

        foreach (var item in CartItems)
        {
            item.UpdateExchangeRate(newRate);
        }
        
        // Fire notifications for calculated totals
        OnPropertyChanged(nameof(TotalAmountLocal));
        OnPropertyChanged(nameof(SubtotalLocal));
        OnPropertyChanged(nameof(TotalUsdEffective));
    }

    private async Task LoadPricingPoliciesAsync()
    {
        try
        {
            var policies = await _settingsService!.GetPricingPoliciesAsync() ?? new PricingPoliciesDto();
            _neverRoundDownCashBs = policies.EnforceMinimumMarginFloor;
            RefreshRoundingPolicy();
        }
        catch (System.Exception ex)
        {
            // Fallback silencioso: rige el default del sistema (piso activo ⇒ neverRoundDown, S7).
            ClientStateLogger.LogError($"Fallo al cargar las políticas globales de redondeo del carrito: {ex.Message}", nameof(CartViewModel));
        }
    }

    private void ApplyPricingPolicies(PricingPoliciesDto policies)
    {
        _neverRoundDownCashBs = policies.EnforceMinimumMarginFloor;
        RefreshRoundingPolicy();
    }

    /// <summary>
    /// 8.185-T5 (S2): re-deriva en memoria el Bs.S efectivo de cada línea con el toggle vigente
    /// (la regla cash por línea es el snapshot resuelto por el servidor al agregar) y re-notifica
    /// los totales live. El total USD no cambia: no hay refetch ni mensaje de carrito.
    /// </summary>
    private void RefreshRoundingPolicy()
    {
        foreach (var item in CartItems)
        {
            item.UpdateRoundingPolicy(_neverRoundDownCashBs);
        }

        OnPropertyChanged(nameof(TotalAmountLocal));
        OnPropertyChanged(nameof(SubtotalLocal));
        OnPropertyChanged(nameof(TotalUsdEffective));
    }

    private async Task RefreshOnHoldSaleAsync()
    {
        try
        {
            var updated = await _salesService.GetSaleAsync(CurrentSale!.Id);
            _dispatcherInvoker.Invoke(() => CurrentSale = updated);
        }
        catch (System.Exception ex)
        {
            // Best-effort: misma semántica que antes (ignorar error transitorio), ahora registrado.
            ClientStateLogger.LogError($"No se pudo refrescar la venta en espera #{CurrentSale?.Id} desde el servidor: {ex.Message}", nameof(CartViewModel));
        }
    }

    [RelayCommand]
    private async Task IncreaseQuantity(CartItemViewModel? vm)
    {
        if (CurrentSale == null || vm == null) return;

        // ANEXO XIV: commitea las ediciones de cantidad pendientes de CUALQUIER fila antes de
        // mutar el carrito — la respuesta del servidor reconstruye la colección y sin esto se
        // perderían los valores tipeados sin Enter (bug de sincronización UI/Modelo del POS).
        await FlushAllQuantitiesAsync();

        try
        {
            int selectedId = vm.Id;
            decimal newQty = Math.Round(vm.Model.Quantity + vm.StepAmount, 3, MidpointRounding.AwayFromZero);
            CurrentSale = await _salesService.UpdateItemQuantityAsync(CurrentSale.Id, vm.Id, newQty, _exchangeRateService.CurrentRate);
            SelectedSaleItem = CartItems.FirstOrDefault(i => i.Id == selectedId);
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al incrementar la cantidad del item {vm.Id}: {ex.Message}", nameof(CartViewModel));
            if (_dialogService != null) _dialogService.ShowWarning("Error", ex.Message);
        }
    }

    [RelayCommand]
    private async Task DecreaseQuantity(CartItemViewModel? vm)
    {
        if (CurrentSale == null || vm == null) return;

        // ANEXO XIV: idem IncreaseQuantity — ningún refresco de colección debe pisar ediciones
        // pendientes de otras filas.
        await FlushAllQuantitiesAsync();

        try
        {
            decimal newQty = Math.Round(vm.Model.Quantity - vm.StepAmount, 3, MidpointRounding.AwayFromZero);

            // Piso de cantidad (paridad con el carrito web): una resta que cae por debajo de un
            // paso se ignora y NUNCA elimina. El borrado queda solo en el 🗑 o la tecla Supr.
            if (newQty < vm.StepAmount) return;

            int selectedId = vm.Id;
            CurrentSale = await _salesService.UpdateItemQuantityAsync(CurrentSale.Id, vm.Id, newQty, _exchangeRateService.CurrentRate);
            SelectedSaleItem = CartItems.FirstOrDefault(i => i.Id == selectedId);
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al decrementar la cantidad del item {vm.Id}: {ex.Message}", nameof(CartViewModel));
            if (_dialogService != null) _dialogService.ShowWarning("Error", ex.Message);
        }
    }

    [RelayCommand]
    private async Task RemoveItem(CartItemViewModel? vm)
    {
        if (CurrentSale == null || vm == null) return;

        // ANEXO XIV: el 🗑 (botón de acción dentro de la grilla) fuerza el commit de cualquier
        // edición de cantidad activa ANTES de su lógica — mismo invariante del resto de comandos.
        await FlushAllQuantitiesAsync();

        await RemoveItemCoreAsync(vm);
    }

    private async Task RemoveItemCoreAsync(CartItemViewModel vm)
    {
        try
        {
            CurrentSale = await _salesService.RemoveItemAsync(CurrentSale!.Id, vm.Id, _exchangeRateService.CurrentRate);
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al remover el item {vm.Id} de la venta: {ex.Message}", nameof(CartViewModel));
            if (_dialogService != null) _dialogService.ShowError("Error", $"Error removing item: {ex.Message}");
        }
    }

    /// <summary>
    /// 8.149 / CLEAN-02: re-sincroniza el carrito desde el servidor tras un fallo de commit.
    /// Devuelve true si se restauró el estado autoritativo; false si la re-sincronización también
    /// falló (el operador debe ser advertido de que el estado puede estar stale).
    /// </summary>
    private async Task<bool> TryRestoreAuthoritativeCartAsync()
    {
        try
        {
            if (CurrentSale == null)
            {
                ClientStateLogger.LogError("No se pudo restaurar el estado del carrito: no hay venta activa.", nameof(CartViewModel));
                return false;
            }

            var refreshed = await _salesService.GetSaleAsync(CurrentSale.Id);
            _dispatcherInvoker.Invoke(() => CurrentSale = refreshed);
            return true;
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"No se pudo restaurar el estado del carrito desde el servidor: {ex.Message}", nameof(CartViewModel));
            return false;
        }
    }

    public Task CommitItemQuantityFromTextAsync(int itemId, string? rawText)
    {
        var item = CurrentSale?.Items.FirstOrDefault(i => i.Id == itemId);
        bool allowDecimals = item == null || item.IsFractional || item.UnitOfMeasure != Core.Entities.UnitOfMeasureType.Und;
        decimal q = QuantityInputParser.TryParse(rawText?.Trim(), allowDecimals, QuantityInputParser.DefaultMaxDecimalPlaces, out decimal parsed, out _)
            ? parsed
            : 0m;

        // DataGrid_CellEditEnding is fire-and-forget. Keep the in-flight task so any cart
        // mutation that flushes pending edits waits for the single-item commit instead of
        // racing it with a second (and, on Pending sales, invalid) batch update.
        var commit = CommitItemQuantityAsync(itemId, q);
        _pendingQuantityCommits.RemoveAll(task => task.IsCompleted);
        _pendingQuantityCommits.Add(commit);
        return commit;
    }

    private async Task DrainPendingQuantityCommitsAsync()
    {
        if (_pendingQuantityCommits.Count == 0) return;

        var pending = _pendingQuantityCommits.ToArray();
        _pendingQuantityCommits.Clear();
        await Task.WhenAll(pending);
    }

    public async Task CommitItemQuantityAsync(int itemId, decimal newQty)
    {
        if (CurrentSale == null) return;
        try
        {
            newQty = System.Math.Round(newQty, 3, System.MidpointRounding.AwayFromZero);

            // Edicion manual protegida (paridad con el input web): un valor confirmado <= 0
            // revierte a 1 — nunca elimina la linea (el borrado es exclusivo del 🗑/Supr).
            if (newQty <= 0m) newQty = 1m;

            var updated = await _salesService.UpdateItemQuantityAsync(CurrentSale.Id, itemId, newQty, _exchangeRateService.CurrentRate);

            // 8.149 / CLEAN-02: sincronizar por el setter para que UpdateCollection reconstruya las líneas
            // desde la respuesta autoritativa y PersistRecoveryState quede coherente con la colección.
            CurrentSale = updated;
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al actualizar la cantidad del item {itemId}: {ex.Message}", nameof(CartViewModel));

            bool restored = await TryRestoreAuthoritativeCartAsync();
            _dialogService?.ShowError("Error", restored ? QuantityRollbackMessage : QuantityStaleWarningMessage);
        }
    }

    public async Task FlushAllQuantitiesAsync()
    {
        // The DataGrid commit is fire-and-forget; wait for it before inspecting dirty rows.
        // Otherwise a fast click on another cart action would race the commit and flush the
        // same line twice.
        await DrainPendingQuantityCommitsAsync();
        if (CurrentSale == null) return;

        try
        {
            var dirtyItems = CartItems.Where(i => i.IsQuantityDirty).ToList();
            if (dirtyItems.Count == 0) return;

            // Edicion manual protegida: un borrador confirmado <= 0 revierte a 1 (nunca 0 al
            // servidor y nunca eliminacion implicita por la cantidad).
            if (!string.Equals(CurrentSale.Status, "OnHold", StringComparison.Ordinal))
            {
                // PERF-10 batch is OnHold-only on the backend. A Pending POS sale must commit
                // each edited line through the regular quantity endpoint; using the batch
                // endpoint here returned "Solo se pueden modificar productos en ventas que
                // estén en estado en espera (OnHold)" on every pending edit.
                SaleDto? updated = null;
                foreach (var item in dirtyItems)
                {
                    decimal quantity = item.Model.Quantity <= 0m ? 1m : item.Model.Quantity;
                    updated = await _salesService.UpdateItemQuantityAsync(
                        CurrentSale.Id,
                        item.Id,
                        quantity,
                        _exchangeRateService.CurrentRate);
                }

                if (updated != null)
                {
                    CurrentSale = updated;
                }

                return;
            }

            // OnHold keeps the batch optimization (one PUT for every edited line).
            var updates = dirtyItems
                .Select(item => new UpdateSaleItemDto
                {
                    SaleItemId = item.Id,
                    ProductId = item.Model.ProductId,
                    Quantity = item.Model.Quantity <= 0m ? 1m : item.Model.Quantity,
                    UnitPrice = item.Model.UnitPrice
                })
                .ToList();
            await _salesService.UpdateSaleItemsAsync(CurrentSale.Id, updates, _exchangeRateService.CurrentRate);
            var reloaded = await _salesService.GetSaleAsync(CurrentSale.Id);
            CurrentSale = reloaded;
        }
        catch (System.Exception ex)
        {
            ClientStateLogger.LogError($"Fallo al sincronizar las cantidades pendientes del carrito: {ex.Message}", nameof(CartViewModel));

            bool restored = await TryRestoreAuthoritativeCartAsync();
            _dialogService?.ShowError("Error", restored ? QuantityRollbackMessage : QuantityStaleWarningMessage);
        }
    }

    public void Dispose()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }
}
