using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// T4 (Paso 13 / 8.188, S1/S2/S5/S7): acciones de caja chica dentro de la vista de caja. El
/// listado y los saldos físicos pertenecen al turno activo; el registro y la anulación se
/// delegan a sus modales, que orquestan la autorización jerárquica. No recalcula políticas ni
/// tasas: solo refleja los snapshots que devuelve el servidor.
/// </summary>
public partial class CashDrawerViewModel
{
    private const string PettyCashVoucherTempFolder = "CommandCenterReceipts";

    public ObservableCollection<PettyCashExpenseRowViewModel> PettyCashExpenses { get; } = new();

    /// <summary>Vista filtrada del turno para que la grilla se comporte como Movimientos.</summary>
    public ObservableCollection<PettyCashExpenseRowViewModel> FilteredPettyCashExpenses { get; } = new();

    [ObservableProperty]
    private PettyCashSectionFilter _pettyCashFilter = PettyCashSectionFilter.All;

    [ObservableProperty]
    private string _pettyCashSearchText = string.Empty;

    [ObservableProperty]
    private bool _isPettyCashPanelOpen;

    [ObservableProperty]
    private bool _isPettyCashLoading;

    [ObservableProperty]
    private decimal _pettyCashPhysicalBalanceBsS;

    [ObservableProperty]
    private decimal _pettyCashPhysicalBalanceUsd;

    /// <summary>Roles habilitados por el contrato del endpoint (Driver queda fuera).</summary>
    public bool CanUsePettyCash => IsSessionActive
        && (_userSession?.IsAdmin == true || _userSession?.IsManager == true || _userSession?.IsCashier == true);

    /// <summary>
    /// Model A (S3) + S1: manual drawer/session close is restricted to Admin/Manager with an
    /// active session; Cashier is never allowed even if a stale CanCloseCashDrawer flag is true.
    /// Legacy null-session direct constructions keep the previous behavior.
    /// </summary>
    public bool CanCloseCashDrawer => IsSessionActive
        && (_userSession == null
            || _userSession.IsAdmin
            || _userSession.IsManager);

    /// <summary>S1: Cashier's active session exposes the unified blind "Cerrar turno" action.</summary>
    public bool CanStartBlindShiftClose => IsSessionActive && _userSession?.IsCashier == true;

    /// <summary>S1: single visible close action; Cashier routes to Daily Closure, others use the manual dialog.</summary>
    public bool ShowCloseCashDrawerAction => CanCloseCashDrawer || CanStartBlindShiftClose;

    public string CloseCashDrawerActionLabel => _userSession?.IsCashier == true ? "Cerrar turno" : "Cerrar caja";

    public string CloseCashDrawerActionToolTip => _userSession?.IsCashier == true
        ? "Abrir el cierre de turno a ciegas en Cierre Diario"
        : "Arqueo y cierre de la sesión de caja (Administrador/Gerente)";

    /// <summary>Model A (S2): fallback headless del fondo inicial siguiente turno (la fuente real es el resultado del diálogo; vacío = legacy).</summary>
    [ObservableProperty]
    private string _nextOpeningFundLocalText = string.Empty;

    [ObservableProperty]
    private string _nextOpeningFundUsdText = string.Empty;

    private bool TryParseNextOpeningFunds(out decimal? nextOpeningFundLocal, out decimal? nextOpeningFundUsd)
    {
        nextOpeningFundLocal = null;
        nextOpeningFundUsd = null;

        if (!string.IsNullOrWhiteSpace(NextOpeningFundLocalText))
        {
            if (!DesktopMoneyParser.TryParse(NextOpeningFundLocalText, out decimal parsedLocal) || parsedLocal < 0m)
            {
                _dialogService?.ShowWarning("Cierre de Caja", "Ingrese un fondo inicial siguiente turno válido en moneda local (mayor o igual a cero) o déjelo vacío.");
                return false;
            }

            nextOpeningFundLocal = parsedLocal;
        }

        if (!string.IsNullOrWhiteSpace(NextOpeningFundUsdText))
        {
            if (!DesktopMoneyParser.TryParse(NextOpeningFundUsdText, out decimal parsedUsd) || parsedUsd < 0m)
            {
                _dialogService?.ShowWarning("Cierre de Caja", "Ingrese un fondo inicial siguiente turno válido en USD (mayor o igual a cero) o déjelo vacío.");
                return false;
            }

            nextOpeningFundUsd = parsedUsd;
        }

        return true;
    }

    public bool HasPettyCashExpenses => PettyCashExpenses.Count > 0;

    public bool HasFilteredPettyCashExpenses => FilteredPettyCashExpenses.Count > 0;

    public string PettyCashEmptyMessage => HasPettyCashExpenses
        ? "No hay gastos que coincidan con el filtro o la búsqueda."
        : "No hay gastos de caja chica registrados en este turno.";

    /// <summary>La subsección Caja Chica oculta movimientos/últimos ingresos mientras está activa.</summary>
    public bool IsCashMovementsSectionVisible => !IsPettyCashPanelOpen;

    private IReadOnlyList<PettyCashExpenseRowViewModel> ActivePettyCashRows => PettyCashExpenses
        .Where(row => row.Expense.Status == PettyCashStatusClient.Active)
        .ToList();

    public int PettyCashActiveCount => ActivePettyCashRows.Count;

    public int PettyCashCancelledCount => PettyCashExpenses.Count(row =>
        row.Expense.Status == PettyCashStatusClient.Cancelled);

    public string PettyCashActiveTotalBsSDisplay =>
        CurrencyDisplay.FormatSecondary(ActivePettyCashRows.Sum(row => row.Expense.AmountBsS));

    public string PettyCashActiveTotalUsdDisplay =>
        CurrencyDisplay.FormatPrimary(ActivePettyCashRows.Sum(row => row.Expense.AmountUsd));

    /// <summary>Local amount first; the primary duplicate is only rendered in Dual.</summary>
    public string PettyCashPhysicalBalanceBsSDisplay => CanViewTheoreticalBalance
        ? CurrencyDisplay.FormatSecondary(PettyCashPhysicalBalanceBsS)
        : "—";

    public string PettyCashPhysicalBalanceUsdDisplay => CanViewTheoreticalBalance
        ? CurrencyDisplay.FormatPrimary(PettyCashPhysicalBalanceUsd)
        : "—";

    public string PettyCashSummary
    {
        get
        {
            var localTotal = $"{PettyCashActiveCount} activo(s) · {PettyCashActiveTotalBsSDisplay}";
            return CurrencyDisplay.IsSingle
                ? localTotal
                : $"{localTotal} · {PettyCashActiveTotalUsdDisplay}";
        }
    }

    /// <summary>Seam de pruebas para no abrir visores PDF reales.</summary>
    public Func<byte[], string, Task> PettyCashVoucherOpener { get; set; } = OpenPettyCashVoucherPdfAsync;

    [RelayCommand]
    private async Task TogglePettyCashPanelAsync()
    {
        if (!CanUsePettyCash)
        {
            _dialogService?.ShowWarning("Caja Chica", "La caja chica requiere una sesión de caja activa y un rol Admin, Gerente o Cajero.");
            return;
        }

        IsPettyCashPanelOpen = true;
        await LoadPettyCashAsync();
    }

    /// <summary>Vuelve a la subsección Movimientos sin cerrar la sesión de caja.</summary>
    [RelayCommand]
    private void ShowCashMovementsSection() => IsPettyCashPanelOpen = false;

    [RelayCommand]
    private void SetPettyCashFilter(PettyCashSectionFilter filter) => PettyCashFilter = filter;

    [RelayCommand]
    private void ClearPettyCashSearch() => PettyCashSearchText = string.Empty;

    [RelayCommand]
    private async Task RefreshPettyCashAsync() => await LoadPettyCashAsync();

    partial void OnIsPettyCashPanelOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCashMovementsSectionVisible));
        OnPropertyChanged(nameof(CanViewCashMovements));
    }

    /// <summary>
    /// Carga los gastos del turno y, solo para supervisores, los saldos físicos por moneda. El
    /// cajero conserva el arqueo ciego: el servidor sigue validando la liquidez al registrar.
    /// </summary>
    public async Task LoadPettyCashAsync()
    {
        var session = ActiveSession;
        if (session is null)
        {
            PettyCashExpenses.Clear();
            PettyCashPhysicalBalanceBsS = 0m;
            PettyCashPhysicalBalanceUsd = 0m;
            NotifyPettyCashChanged();
            return;
        }

        // Model A (S1): el listado de movimientos de caja chica solo se consulta para Admin.
        if (!CanFetchAdminCashData)
        {
            PettyCashExpenses.Clear();
            PettyCashPhysicalBalanceBsS = 0m;
            PettyCashPhysicalBalanceUsd = 0m;
            NotifyPettyCashChanged();
            return;
        }

        IsPettyCashLoading = true;
        try
        {
            var rows = await _cashDrawerService.GetPettyCashExpensesAsync(session.Id);
            PettyCashExpenses.Clear();
            foreach (var row in rows)
            {
                PettyCashExpenses.Add(new PettyCashExpenseRowViewModel(row));
            }

            if (CanViewTheoreticalBalance)
            {
                var balances = await _cashDrawerService.GetPhysicalBalancesAsync(session.Id);
                PettyCashPhysicalBalanceBsS = balances.BsS;
                PettyCashPhysicalBalanceUsd = balances.Usd;
            }
            else
            {
                PettyCashPhysicalBalanceBsS = 0m;
                PettyCashPhysicalBalanceUsd = 0m;
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // La sesión la gestiona centralizadamente UserSessionHeaderHandler.
        }
        catch (Exception ex)
        {
            _dialogService?.ShowError("Caja Chica", $"No se pudieron cargar los gastos del turno: {ex.Message}");
        }
        finally
        {
            IsPettyCashLoading = false;
            NotifyPettyCashChanged();
        }
    }

    [RelayCommand]
    private async Task RegisterPettyCashExpenseAsync()
    {
        if (ActiveSession is null || _dialogService is null) return;
        if (!CanUsePettyCash)
        {
            _dialogService.ShowWarning("Caja Chica", "No tiene permisos para registrar gastos de caja chica en esta sesión.");
            return;
        }

        var rate = _exchangeRateService.CurrentRate;
        if (rate <= 0m)
        {
            _dialogService.ShowWarning("Caja Chica", "Configure la tasa de cambio vigente antes de registrar el gasto.");
            return;
        }

        try
        {
            var activePaymentMethods = await LoadActivePaymentMethodsSafeAsync();
            var dialogVm = new PettyCashExpenseDialogViewModel(
                _cashDrawerService,
                _dialogService,
                ActiveSession.Id,
                rate,
                activePaymentMethods);
            var result = await _dialogService.ShowPettyCashExpenseDialogAsync(dialogVm);
            if (result is null) return;

            await LoadSessionAsync();

            string amountSummary = CurrencyDisplay.IsSingle
                ? CurrencyDisplay.FormatSecondary(result.AmountBsS)
                : $"{CurrencyDisplay.FormatSecondary(result.AmountBsS)} / {CurrencyDisplay.FormatPrimary(result.AmountUsd)}";
            string message =
                $"Gasto {result.VoucherCode} registrado: {PettyCashLabels.Category(result.Category)} · {amountSummary}.";
            if (_dialogService.ShowSuccessDialog(message, "Imprimir Vale"))
            {
                await PrintVoucherAsync(result);
            }
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Caja Chica", $"No se pudo registrar el gasto: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CancelPettyCashExpenseAsync(PettyCashExpenseRowViewModel? row)
    {
        if (row is null || ActiveSession is null || _dialogService is null) return;

        if (!row.CanCancel)
        {
            _dialogService.ShowWarning("Caja Chica", "Solo los gastos activos del turno pueden anularse.");
            return;
        }

        if (!IsSessionActive)
        {
            _dialogService.ShowWarning("Caja Chica", "La anulación requiere que la sesión de caja siga abierta.");
            return;
        }

        try
        {
            var dialogVm = new PettyCashCancelDialogViewModel(_cashDrawerService, _dialogService, row.Expense);
            var result = await _dialogService.ShowPettyCashCancelDialogAsync(dialogVm);
            if (result is null) return;

            await LoadSessionAsync();
            _dialogService.ShowInfo(
                "Caja Chica",
                $"Gasto {result.VoucherCode} anulado. La reversa compensatoria restituyó la gaveta con los snapshots originales.");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Caja Chica", $"No se pudo anular el gasto: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task PrintPettyCashVoucherAsync(PettyCashExpenseRowViewModel? row)
    {
        if (row is null || _dialogService is null) return;
        await PrintVoucherAsync(row.Expense);
    }

    private async Task PrintVoucherAsync(PettyCashExpenseClientDto expense)
    {
        try
        {
            var bytes = await _cashDrawerService.GetPettyCashVoucherAsync(expense.Id);
            if (bytes is null || bytes.Length == 0)
            {
                _dialogService?.ShowWarning("Vale de Caja Chica", "El vale no está disponible para este gasto.");
                return;
            }

            await PettyCashVoucherOpener(bytes, $"{expense.VoucherCode}.pdf");
        }
        catch (Exception ex)
        {
            _dialogService?.ShowError("Vale de Caja Chica", $"No se pudo generar el vale: {ex.Message}");
        }
    }

    [RelayCommand]
    private async Task CloseCashDrawerAsync()
    {
        // S1: Cashier never opens the manual close dialog or calls /api/cashdrawer/close; its
        // close action routes to the unified blind Daily Closure flow instead.
        if (_userSession?.IsCashier == true)
        {
            if (!CanStartBlindShiftClose)
            {
                return;
            }

            WeakReferenceMessenger.Default.Send(new Desktop.Client.Messages.NavigateToDailyClosureMessage());
            return;
        }

        if (ActiveSession is null || _dialogService is null) return;

        if (!CanCloseCashDrawer)
        {
            _dialogService.ShowWarning("Cierre de Caja", "Su usuario no tiene el permiso «Puede cerrar caja de efectivo». Solicite a un Administrador que lo habilite.");
            return;
        }

        var rate = _exchangeRateService.CurrentRate;
        if (rate <= 0m)
        {
            _dialogService.ShowWarning("Cierre de Caja", "Configure la tasa de cambio vigente antes de cerrar la caja.");
            return;
        }

        if (!TryParseNextOpeningFunds(out decimal? nextOpeningFundLocal, out decimal? nextOpeningFundUsd))
        {
            return;
        }

        try
        {
            // El teórico USD del arqueo se consulta al abrir el diálogo; el panel puede estar
            // cerrado y el conteo debe reflejar la gaveta dura real del turno.
            decimal? theoreticalUsd = null;
            if (CanViewTheoreticalBalance && ActiveSession is { } session)
            {
                try
                {
                    var balances = await _cashDrawerService.GetPhysicalBalancesAsync(session.Id);
                    if (balances is not null)
                    {
                        PettyCashPhysicalBalanceBsS = balances.BsS;
                        PettyCashPhysicalBalanceUsd = balances.Usd;
                    }
                }
                catch (Exception)
                {
                    // Informativo: un fallo de lectura no bloquea el cierre; el servidor valida.
                }

                theoreticalUsd = PettyCashPhysicalBalanceUsd;
            }

            var result = await _dialogService.ShowCashDrawerCloseDialogAsync(
                rate,
                CurrentBalanceBsS,
                theoreticalUsd,
                CanViewTheoreticalBalance);
            if (result is null) return;

            // Model A (S2): the dialog result is the single source of truth for the next-shift
            // fund; the VM texts only back headless/legacy dialog doubles that return no funds.
            decimal? effectiveNextOpeningFundLocal = result.NextOpeningFundLocal ?? nextOpeningFundLocal;
            decimal? effectiveNextOpeningFundUsd = result.NextOpeningFundUsd ?? nextOpeningFundUsd;
            if (effectiveNextOpeningFundLocal < 0m || effectiveNextOpeningFundUsd < 0m)
            {
                _dialogService.ShowWarning("Cierre de Caja", "Ingrese un fondo inicial siguiente turno válido (mayor o igual a cero) o déjelo vacío.");
                return;
            }

            await _cashDrawerService.CloseSessionAsync(
                result.ActualClosingBalanceLocal,
                rate,
                result.ActualClosingBalanceUsd,
                ActiveSession?.Id,
                effectiveNextOpeningFundLocal,
                effectiveNextOpeningFundUsd);
            await LoadSessionAsync();
            _dialogService.ShowInfo("Cierre de Caja", "La sesión de caja se cerró correctamente.");
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Cierre de Caja", $"No se pudo cerrar la sesión de caja: {ex.Message}");
        }
    }

    private void NotifyPettyCashChanged()
    {
        ApplyPettyCashFilter();
        OnPropertyChanged(nameof(HasPettyCashExpenses));
        OnPropertyChanged(nameof(HasFilteredPettyCashExpenses));
        OnPropertyChanged(nameof(PettyCashEmptyMessage));
        OnPropertyChanged(nameof(PettyCashSummary));
        OnPropertyChanged(nameof(PettyCashActiveCount));
        OnPropertyChanged(nameof(PettyCashCancelledCount));
        OnPropertyChanged(nameof(PettyCashActiveTotalBsSDisplay));
        OnPropertyChanged(nameof(PettyCashActiveTotalUsdDisplay));
    }

    private void ApplyPettyCashFilter()
    {
        var term = (PettyCashSearchText ?? string.Empty).Trim();
        var filtered = PettyCashExpenses.Where(row =>
        {
            if (PettyCashFilter == PettyCashSectionFilter.Active
                && row.Expense.Status != PettyCashStatusClient.Active)
            {
                return false;
            }

            if (PettyCashFilter == PettyCashSectionFilter.Cancelled
                && row.Expense.Status != PettyCashStatusClient.Cancelled)
            {
                return false;
            }

            if (term.Length == 0)
            {
                return true;
            }

            var searchable = $"{row.VoucherCode} {row.CategoryLabel} {row.ConceptDisplay} {row.BeneficiaryDisplay} {row.ReferenceDisplay}";
            return searchable.Contains(term, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        FilteredPettyCashExpenses.Clear();
        foreach (var row in filtered)
        {
            FilteredPettyCashExpenses.Add(row);
        }

        OnPropertyChanged(nameof(HasFilteredPettyCashExpenses));
        OnPropertyChanged(nameof(PettyCashEmptyMessage));
    }

    partial void OnPettyCashFilterChanged(PettyCashSectionFilter value) => ApplyPettyCashFilter();

    partial void OnPettyCashSearchTextChanged(string value) => ApplyPettyCashFilter();

    partial void OnPettyCashPhysicalBalanceBsSChanged(decimal value) =>
        OnPropertyChanged(nameof(PettyCashPhysicalBalanceBsSDisplay));

    partial void OnPettyCashPhysicalBalanceUsdChanged(decimal value) =>
        OnPropertyChanged(nameof(PettyCashPhysicalBalanceUsdDisplay));

    private static async Task OpenPettyCashVoucherPdfAsync(byte[] bytes, string fileName)
    {
        await Task.Yield();

        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), PettyCashVoucherTempFolder);
        System.IO.Directory.CreateDirectory(dir);
        string safeName = string.IsNullOrWhiteSpace(fileName)
            ? $"Vale_Caja_Chica_{DateTime.Now:yyyyMMdd_HHmmss}.pdf"
            : fileName;
        string path = System.IO.Path.Combine(dir, safeName);
        await System.IO.File.WriteAllBytesAsync(path, bytes);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }
}

/// <summary>Filtro de la subsección Caja Chica (misma semántica que los chips de Movimientos).</summary>
public enum PettyCashSectionFilter
{
    All = 0,
    Active = 1,
    Cancelled = 2
}
