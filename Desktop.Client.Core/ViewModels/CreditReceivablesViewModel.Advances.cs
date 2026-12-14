using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Helpers;
using Desktop.Client.Presentation;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Fase 1 (Anticipos y Saldo a Favor): subsección de Billeteras Multimonedas (Bs.S / USD),
/// registro de anticipos, anulación de lotes intactos, devolución controlada por Administrador
/// y visualización de lotes + kardex en slide-over.
/// </summary>
public partial class CreditReceivablesViewModel
{
    private int _advancesLoadGeneration;
    private int _advanceDrawerGeneration;
    private readonly IdempotentAttemptKey _voidAdvanceAttempt = new();
    private bool _hasServerAdvancesKpis;
    private (bool IsDual, string LocalCode, string LocalSymbol, string PrimaryCode, string PrimarySymbol)? _advancesCurrencyOptionsKey;
    private IReadOnlyList<AdvanceFilterChoice>? _advancesCurrencyOptions;

    public ObservableCollection<CustomerCreditSummaryItemDto> CustomerAdvances { get; } = new();
    public ObservableCollection<CustomerCreditLotDto> AdvanceDrawerLots { get; } = new();
    public ObservableCollection<CustomerCreditMovementDto> AdvanceDrawerMovements { get; } = new();
    public ObservableCollection<PageNumberItem> AdvancesPageNumbers { get; } = new();

    public IReadOnlyList<AdvanceFilterChoice> AdvancesStatusOptions { get; } = new[]
    {
        new AdvanceFilterChoice("WithActiveBalance", "Con saldo activo"),
        new AdvanceFilterChoice("ExpiringSoon", "Próximos a vencer"),
        new AdvanceFilterChoice("Expired", "Con lotes vencidos"),
        new AdvanceFilterChoice("Voided", "Con anulaciones"),
        new AdvanceFilterChoice("All", "Todos los clientes")
    };

    public IReadOnlyList<AdvanceFilterChoice> AdvancesCurrencyOptions
    {
        get
        {
            var key = ResolveAdvancesCurrencyOptionsKey();
            if (_advancesCurrencyOptions == null || _advancesCurrencyOptionsKey != key)
            {
                _advancesCurrencyOptionsKey = key;
                _advancesCurrencyOptions = BuildAdvancesCurrencyOptions(key);
            }
            return _advancesCurrencyOptions;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPendingSelected))]
    private bool _isAdvancesSelected;

    [ObservableProperty] private bool _isAdvancesLoading;
    [ObservableProperty] private string? _advancesError;
    [ObservableProperty] private string _advancesSearchQuery = string.Empty;
    [ObservableProperty] private string _advancesStatusFilter = "WithActiveBalance";
    [ObservableProperty] private string _advancesCurrencyFilter = "ALL";
    [ObservableProperty] private CustomerCreditKpiDto _advancesKpis = new();
    [ObservableProperty] private int _advancesPage = 1;
    [ObservableProperty] private int _advancesPageSize = 25;
    [ObservableProperty] private int _advancesTotalCount;
    [ObservableProperty] private int _advancesTotalPages;
    [ObservableProperty] private string _advancesPageSummary = "Página 0 de 0 (0 clientes)";
    [ObservableProperty] private string _advancesTargetPageInput = "1";

    [ObservableProperty] private CustomerCreditSummaryItemDto? _selectedCustomerAdvance;
    [ObservableProperty] private bool _isAdvanceDrawerOpen;
    [ObservableProperty] private bool _isAdvanceDrawerLoading;
    [ObservableProperty] private string? _advanceDrawerError;
    [ObservableProperty] private CustomerCreditDetailDto? _advanceDrawerDetail;
    [ObservableProperty] private int _advanceDrawerTabIndex;

    public bool IsAdvanceLotsTab => AdvanceDrawerTabIndex == 0;
    public bool IsAdvanceKardexTab => AdvanceDrawerTabIndex == 1;

    public bool CanRegisterAdvances => _customerCreditService != null;
    public bool CanVoidAdvances => _userSession?.IsAdmin == true || _userSession?.IsManager == true;

    public bool IsAdvancesDualMode => AdvancesKpis.IsDual || CurrencyDisplay.Mode == MonetaryMode.Dual;

    private string AdvancesLocalCurrencySymbol =>
        _hasServerAdvancesKpis && !string.IsNullOrWhiteSpace(AdvancesKpis.LocalCurrencySymbol)
            ? AdvancesKpis.LocalCurrencySymbol.Trim()
            : (!string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencySymbol)
                ? CurrencyDisplay.LocalCurrencySymbol.Trim()
                : "Bs.S");

    private string AdvancesPrimaryCurrencySymbol =>
        _hasServerAdvancesKpis && !string.IsNullOrWhiteSpace(AdvancesKpis.PrimaryCurrencySymbol)
            ? AdvancesKpis.PrimaryCurrencySymbol.Trim()
            : (!string.IsNullOrWhiteSpace(CurrencyDisplay.PrimaryCurrencySymbol)
                ? CurrencyDisplay.PrimaryCurrencySymbol.Trim()
                : "$");

    public string AdvancesTotalLocalDisplay =>
        $"{AdvancesLocalCurrencySymbol} {AdvancesKpis.TotalLocalActive:N2}";

    public string AdvancesTotalUsdDisplay =>
        $"{AdvancesPrimaryCurrencySymbol} {AdvancesKpis.TotalUsdActive:N2}";

    public string AdvancesCustomersCountDisplay =>
        AdvancesKpis.CustomersWithBalanceCount.ToString("N0");

    public string AdvancesExpiringSoonDisplay =>
        AdvancesKpis.ExpiringSoonCount.ToString("N0");

    public string AdvancesExpirationPolicyLabel => AdvancesKpis.AdvanceExpirationDays <= 0
        ? "Sin vencimiento"
        : $"{AdvancesKpis.AdvanceExpirationDays} días";

    public bool ShowAdvancesEmptyState => !IsAdvancesLoading && CustomerAdvances.Count == 0;

    public bool CanAdvancesFirst => !IsAdvancesLoading && AdvancesPage > 1 && AdvancesTotalPages > 1;
    public bool CanAdvancesPreviousPage => !IsAdvancesLoading && AdvancesPage > 1 && AdvancesTotalPages > 1;
    public bool CanAdvancesNextPage => !IsAdvancesLoading && AdvancesPage < AdvancesTotalPages && AdvancesTotalPages > 1;
    public bool CanAdvancesLast => !IsAdvancesLoading && AdvancesPage < AdvancesTotalPages && AdvancesTotalPages > 1;

    partial void OnAdvanceDrawerTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsAdvanceLotsTab));
        OnPropertyChanged(nameof(IsAdvanceKardexTab));
    }

    partial void OnAdvancesKpisChanged(CustomerCreditKpiDto value)
    {
        RefreshAdvancesCurrencyOptions();
        OnPropertyChanged(nameof(IsAdvancesDualMode));
        OnPropertyChanged(nameof(AdvancesTotalLocalDisplay));
        OnPropertyChanged(nameof(AdvancesTotalUsdDisplay));
        OnPropertyChanged(nameof(AdvancesCustomersCountDisplay));
        OnPropertyChanged(nameof(AdvancesExpiringSoonDisplay));
        OnPropertyChanged(nameof(AdvancesExpirationPolicyLabel));
    }

    partial void OnAdvancesSearchQueryChanged(string value)
    {
        if (AdvancesPage != 1) AdvancesPage = 1;
    }

    partial void OnAdvancesStatusFilterChanged(string value)
    {
        if (AdvancesPage != 1) AdvancesPage = 1;
    }

    partial void OnAdvancesCurrencyFilterChanged(string value)
    {
        if (AdvancesPage != 1) AdvancesPage = 1;
    }

    [RelayCommand]
    private async Task SelectAdvancesAsync()
    {
        IsPaidSelected = false;
        IsAdvancesSelected = true;
        await EnsureAdvancesLoadedAsync();
    }

    [RelayCommand]
    public async Task EnsureAdvancesLoadedAsync()
    {
        if (_customerCreditService == null) return;

        int gen = ++_advancesLoadGeneration;
        IsAdvancesLoading = true;
        AdvancesError = null;
        NotifyAdvancesNavigation();

        try
        {
            var filter = new CustomerCreditFilterDto
            {
                Search = string.IsNullOrWhiteSpace(AdvancesSearchQuery) ? null : AdvancesSearchQuery.Trim(),
                Status = string.IsNullOrWhiteSpace(AdvancesStatusFilter) ? "WithActiveBalance" : AdvancesStatusFilter,
                Currency = string.Equals(AdvancesCurrencyFilter, "ALL", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : AdvancesCurrencyFilter,
                Page = Math.Max(1, AdvancesPage),
                PageSize = Math.Clamp(AdvancesPageSize, 5, 100)
            };

            var response = await _customerCreditService.GetCustomerCreditsAsync(filter);
            if (gen != _advancesLoadGeneration) return;

            CustomerAdvances.Clear();
            foreach (var item in response.Items)
            {
                CustomerAdvances.Add(item);
            }

            _hasServerAdvancesKpis = response.Kpis != null;
            AdvancesKpis = response.Kpis ?? new CustomerCreditKpiDto();
            AdvancesTotalCount = Math.Max(0, response.TotalCount);
            AdvancesTotalPages = PaginationSupport.ComputeTotalPages(AdvancesTotalCount, AdvancesPageSize);
            AdvancesPage = PaginationSupport.ClampPage(response.Page > 0 ? response.Page : AdvancesPage, AdvancesTotalPages);
            AdvancesTargetPageInput = AdvancesPage.ToString(CultureInfo.InvariantCulture);
            AdvancesPageSummary = PaginationSupport.BuildPageSummary(
                AdvancesPage,
                AdvancesTotalPages,
                AdvancesTotalCount,
                "cliente",
                "clientes");
            PaginationSupport.UpdatePageNumbers(AdvancesPageNumbers, AdvancesPage, AdvancesTotalPages);
            OnPropertyChanged(nameof(ShowAdvancesEmptyState));
        }
        catch (Exception ex)
        {
            if (gen == _advancesLoadGeneration)
            {
                AdvancesError = $"No se pudieron cargar los anticipos: {ex.Message}";
            }
        }
        finally
        {
            if (gen == _advancesLoadGeneration)
            {
                IsAdvancesLoading = false;
                OnPropertyChanged(nameof(ShowAdvancesEmptyState));
                NotifyAdvancesNavigation();
            }
        }
    }

    [RelayCommand]
    private async Task ApplyAdvancesFiltersAsync()
    {
        AdvancesPage = 1;
        await EnsureAdvancesLoadedAsync();
    }

    [RelayCommand]
    private async Task ClearAdvancesFiltersAsync()
    {
        AdvancesSearchQuery = string.Empty;
        AdvancesStatusFilter = "WithActiveBalance";
        AdvancesCurrencyFilter = "ALL";
        AdvancesPage = 1;
        await EnsureAdvancesLoadedAsync();
    }

    [RelayCommand]
    private async Task AdvancesFirstPageAsync()
    {
        AdvancesPage = 1;
        await EnsureAdvancesLoadedAsync();
    }

    [RelayCommand]
    private async Task AdvancesPreviousPageAsync()
    {
        if (AdvancesPage > 1)
        {
            AdvancesPage--;
            await EnsureAdvancesLoadedAsync();
        }
    }

    [RelayCommand]
    private async Task AdvancesNextPageAsync()
    {
        if (AdvancesPage < AdvancesTotalPages)
        {
            AdvancesPage++;
            await EnsureAdvancesLoadedAsync();
        }
    }

    [RelayCommand]
    private async Task AdvancesLastPageAsync()
    {
        if (AdvancesTotalPages > 0)
        {
            AdvancesPage = AdvancesTotalPages;
            await EnsureAdvancesLoadedAsync();
        }
    }

    [RelayCommand]
    private async Task GoToAdvancesPageAsync(int? target)
    {
        int p = target ?? (int.TryParse(AdvancesTargetPageInput, out int parsed) ? parsed : AdvancesPage);
        p = PaginationSupport.ClampPage(p, AdvancesTotalPages);
        if (p == AdvancesPage) return;
        AdvancesPage = p;
        await EnsureAdvancesLoadedAsync();
    }

    [RelayCommand]
    public async Task OpenAdvanceDrawerAsync(CustomerCreditSummaryItemDto? item)
    {
        if (item == null || _customerCreditService == null) return;
        SelectedCustomerAdvance = item;
        await LoadAdvanceDrawerAsync(item.CustomerId);
    }

    [RelayCommand]
    private void CloseAdvanceDrawer()
    {
        IsAdvanceDrawerOpen = false;
        AdvanceDrawerDetail = null;
        AdvanceDrawerError = null;
    }

    [RelayCommand]
    private void SelectAdvanceLotsTab() => AdvanceDrawerTabIndex = 0;

    [RelayCommand]
    private void SelectAdvanceKardexTab() => AdvanceDrawerTabIndex = 1;

    private async Task LoadAdvanceDrawerAsync(int customerId)
    {
        if (_customerCreditService == null) return;
        int gen = ++_advanceDrawerGeneration;
        IsAdvanceDrawerOpen = true;
        IsAdvanceDrawerLoading = true;
        AdvanceDrawerError = null;

        try
        {
            var detail = await _customerCreditService.GetCustomerCreditDetailAsync(customerId);
            if (gen != _advanceDrawerGeneration) return;

            AdvanceDrawerDetail = detail;
            AdvanceDrawerLots.Clear();
            foreach (var lot in detail.Lots)
            {
                AdvanceDrawerLots.Add(lot);
            }

            AdvanceDrawerMovements.Clear();
            foreach (var mov in detail.Movements)
            {
                AdvanceDrawerMovements.Add(mov);
            }
        }
        catch (Exception ex)
        {
            if (gen == _advanceDrawerGeneration)
            {
                AdvanceDrawerError = $"No se pudo cargar la billetera del cliente: {ex.Message}";
            }
        }
        finally
        {
            if (gen == _advanceDrawerGeneration)
            {
                IsAdvanceDrawerLoading = false;
            }
        }
    }

    [RelayCommand]
    public async Task OpenRegisterAdvanceAsync(CustomerCreditSummaryItemDto? preselected = null)
    {
        if (_customerCreditService == null) return;

        CustomerDto? preselectedDto = preselected != null
            ? new CustomerDto
            {
                Id = preselected.CustomerId,
                Name = preselected.CustomerName,
                CedulaOrRif = preselected.CedulaOrRif,
                Phone = preselected.Phone,
                IsActive = true
            }
            : null;

        using var vm = new RegisterCustomerAdvanceViewModel(
            _salesService,
            _paymentService,
            _customerCreditService,
            _dialogService,
            preselectedDto);

        var result = await _dialogService.ShowRegisterCustomerAdvanceDialogAsync(vm);
        if (result == null) return;

        SuccessMessage = $"Anticipo {result.Lot.ReceiptNumber} registrado: {result.Lot.CurrencyDisplay} {result.Lot.OriginalAmount:N2}.";

        if (IsAdvanceDrawerOpen && AdvanceDrawerDetail?.CustomerId == result.Lot.CustomerId)
        {
            await LoadAdvanceDrawerAsync(result.Lot.CustomerId);
        }

        if (IsAdvancesSelected)
        {
            await EnsureAdvancesLoadedAsync();
        }

        if (_dialogService.ShowSuccessDialog(SuccessMessage, "Ver / Imprimir Comprobante"))
        {
            await ShowAdvanceTicketAsync(result.Lot.Id);
        }
    }

    [RelayCommand]
    public async Task VoidAdvanceLotAsync(CustomerCreditLotDto? lot)
    {
        if (lot == null || _customerCreditService == null) return;

        if (!CanVoidAdvances)
        {
            _dialogService.ShowWarning("Anular Anticipo", "Solo un Administrador o Supervisor puede anular un anticipo.");
            return;
        }

        if (!lot.CanVoid)
        {
            _dialogService.ShowWarning("Anular Anticipo", "Solo se pueden anular anticipos activos que no hayan tenido ningún consumo.");
            return;
        }

        string? reason = await _dialogService.ShowTextInputAsync(
            $"Anular anticipo {lot.ReceiptNumber}",
            "Motivo de la anulación (mínimo 5 caracteres):");

        if (string.IsNullOrWhiteSpace(reason)) return;
        if (reason.Trim().Length < 5)
        {
            _dialogService.ShowWarning("Anular Anticipo", "El motivo de anulación debe tener al menos 5 caracteres.");
            return;
        }

        if (!_dialogService.ShowConfirm(
                "Confirmar Anulación",
                $"¿Anular el anticipo {lot.ReceiptNumber} ({lot.CurrencyDisplay} {lot.OriginalAmount:N2})?\nSe registrará el egreso/reverso correspondiente en la caja abierta actual."))
        {
            return;
        }

        try
        {
            string trimmedReason = reason.Trim();
            string signature = IdempotentAttemptSignature.Build(new
            {
                LotId = lot.Id,
                Reason = trimmedReason
            });
            var result = await _customerCreditService.VoidAdvanceAsync(lot.Id, new VoidCustomerAdvanceRequest
            {
                Reason = trimmedReason,
                IdempotencyKey = _voidAdvanceAttempt.GetOrCreate(signature)
            });
            _voidAdvanceAttempt.Reset();

            SuccessMessage = result.RevertedInOriginalShift
                ? $"Anticipo {lot.ReceiptNumber} anulado en el turno de caja original."
                : $"Anticipo {lot.ReceiptNumber} anulado con movimiento de corrección en el turno abierto actual.";

            await LoadAdvanceDrawerAsync(lot.CustomerId);
            if (IsAdvancesSelected)
            {
                await EnsureAdvancesLoadedAsync();
            }
        }
        catch (Exception ex)
        {
            _voidAdvanceAttempt.ResetIfConfirmedRejection(ex);
            _dialogService.ShowError("Anular Anticipo", ex.Message);
        }
    }

    [RelayCommand]
    public async Task OpenCashRefundModalAsync(string? currency)
    {
        if (AdvanceDrawerDetail == null || _customerCreditService == null) return;

        var vm = new CashRefundAdvanceViewModel(
            _customerCreditService,
            _paymentService,
            _dialogService,
            _userSession,
            AdvanceDrawerDetail,
            currency);

        var result = await _dialogService.ShowCashRefundAdvanceDialogAsync(vm);
        if (result == null) return;

        SuccessMessage = $"Devolución en efectivo procesada: {result.CurrencyDisplay} {result.RefundedAmount:N2} (autorizada por {result.AuthorizedByAdminName}).";
        await LoadAdvanceDrawerAsync(result.CustomerId);
        if (IsAdvancesSelected)
        {
            await EnsureAdvancesLoadedAsync();
        }
    }

    [RelayCommand]
    public async Task PrintAdvanceReceiptPdfAsync(int lotId)
    {
        if (lotId <= 0 || _customerCreditService == null) return;
        try
        {
            var bytes = await _customerCreditService.DownloadAdvanceReceiptPdfAsync(lotId);
            if (bytes == null || bytes.Length == 0)
            {
                _dialogService.ShowWarning("Comprobante de Anticipo", "No se encontró el comprobante PDF solicitado.");
                return;
            }

            await ReceiptOpener(bytes, $"Comprobante_Anticipo_{lotId}.pdf");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Comprobante de Anticipo", $"No se pudo abrir el PDF: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ShowAdvanceTicketAsync(int lotId)
    {
        if (lotId <= 0 || _customerCreditService == null) return;
        try
        {
            var ticket = await _customerCreditService.GetAdvanceTicketAsync(lotId);
            if (ticket == null)
            {
                _dialogService.ShowWarning("Ticket de Anticipo", "No se encontró el ticket del anticipo.");
                return;
            }

            var vm = new CustomerAdvanceTicketViewModel(ticket, _customerCreditService, _dialogService, ReceiptOpener);
            await _dialogService.ShowCustomerAdvanceTicketDialogAsync(vm);
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Ticket de Anticipo", $"No se pudo cargar el ticket: {ex.Message}");
        }
    }

    private void NotifyAdvancesNavigation()
    {
        OnPropertyChanged(nameof(CanAdvancesFirst));
        OnPropertyChanged(nameof(CanAdvancesPreviousPage));
        OnPropertyChanged(nameof(CanAdvancesNextPage));
        OnPropertyChanged(nameof(CanAdvancesLast));
    }

    private (bool IsDual, string LocalCode, string LocalSymbol, string PrimaryCode, string PrimarySymbol) ResolveAdvancesCurrencyOptionsKey()
    {
        if (_hasServerAdvancesKpis)
        {
            bool isDual = AdvancesKpis.IsDual || CurrencyDisplay.Mode == MonetaryMode.Dual;
            string localCode = !string.IsNullOrWhiteSpace(AdvancesKpis.LocalCurrencyCode)
                ? AdvancesKpis.LocalCurrencyCode.Trim()
                : (!string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencyCode) ? CurrencyDisplay.LocalCurrencyCode.Trim() : "VES");
            string localSymbol = !string.IsNullOrWhiteSpace(AdvancesKpis.LocalCurrencySymbol)
                ? AdvancesKpis.LocalCurrencySymbol.Trim()
                : (!string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencySymbol) ? CurrencyDisplay.LocalCurrencySymbol.Trim() : "Bs.S");
            string primaryCode = !string.IsNullOrWhiteSpace(AdvancesKpis.PrimaryCurrencyCode)
                ? AdvancesKpis.PrimaryCurrencyCode.Trim()
                : (!string.IsNullOrWhiteSpace(CurrencyDisplay.PrimaryCurrencyCode) ? CurrencyDisplay.PrimaryCurrencyCode.Trim() : "USD");
            string primarySymbol = !string.IsNullOrWhiteSpace(AdvancesKpis.PrimaryCurrencySymbol)
                ? AdvancesKpis.PrimaryCurrencySymbol.Trim()
                : (!string.IsNullOrWhiteSpace(CurrencyDisplay.PrimaryCurrencySymbol) ? CurrencyDisplay.PrimaryCurrencySymbol.Trim() : "$");
            return (isDual, localCode, localSymbol, primaryCode, primarySymbol);
        }

        return (
            CurrencyDisplay.Mode == MonetaryMode.Dual,
            !string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencyCode) ? CurrencyDisplay.LocalCurrencyCode.Trim() : "VES",
            !string.IsNullOrWhiteSpace(CurrencyDisplay.LocalCurrencySymbol) ? CurrencyDisplay.LocalCurrencySymbol.Trim() : "Bs.S",
            !string.IsNullOrWhiteSpace(CurrencyDisplay.PrimaryCurrencyCode) ? CurrencyDisplay.PrimaryCurrencyCode.Trim() : "USD",
            !string.IsNullOrWhiteSpace(CurrencyDisplay.PrimaryCurrencySymbol) ? CurrencyDisplay.PrimaryCurrencySymbol.Trim() : "$");
    }

    private static IReadOnlyList<AdvanceFilterChoice> BuildAdvancesCurrencyOptions(
        (bool IsDual, string LocalCode, string LocalSymbol, string PrimaryCode, string PrimarySymbol) key)
    {
        var options = new List<AdvanceFilterChoice>
        {
            new("ALL", "Todas las monedas"),
            new(key.LocalCode, $"{key.LocalSymbol} (Local)")
        };

        if (key.IsDual && !string.Equals(key.PrimaryCode, key.LocalCode, StringComparison.OrdinalIgnoreCase))
        {
            options.Add(new(key.PrimaryCode, $"{key.PrimarySymbol} (Divisas)"));
        }

        return options;
    }

    private void RefreshAdvancesCurrencyOptions()
    {
        var key = ResolveAdvancesCurrencyOptionsKey();
        if (_advancesCurrencyOptions != null && _advancesCurrencyOptionsKey == key)
        {
            return;
        }

        _advancesCurrencyOptionsKey = key;
        _advancesCurrencyOptions = BuildAdvancesCurrencyOptions(key);
        OnPropertyChanged(nameof(AdvancesCurrencyOptions));

        if (!_advancesCurrencyOptions.Any(o => string.Equals(o.Code, AdvancesCurrencyFilter, StringComparison.OrdinalIgnoreCase)))
        {
            AdvancesCurrencyFilter = "ALL";
        }
        else
        {
            OnPropertyChanged(nameof(AdvancesCurrencyFilter));
        }
    }
}

public sealed record AdvanceFilterChoice(string Code, string Label);
