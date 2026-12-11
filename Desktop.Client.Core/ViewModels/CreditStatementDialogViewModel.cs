using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Entities;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

/// <summary>
/// T4 (F3, S6): estado de cuenta dual del cliente. Presenta el saldo USD, su equivalente Bs.S a
/// la tasa del día, la cartera y el historial de abonos con el FX realizado; no recalcula saldos.
/// </summary>
public partial class CreditStatementDialogViewModel : ObservableObject, IDisposable
{
    private readonly IDialogService _dialogService;
    private bool _disposed;

    public CreditStatementDialogViewModel(CreditStatementClientDto statement, IDialogService dialogService)
    {
        Statement = statement ?? throw new System.ArgumentNullException(nameof(statement));
        _dialogService = dialogService ?? throw new System.ArgumentNullException(nameof(dialogService));
        Receivables = new ObservableCollection<CreditStatementReceivableClientDto>(statement.Receivables);
        Payments = new ObservableCollection<CreditStatementPaymentClientDto>(statement.Payments);
    }

    public CreditStatementClientDto Statement { get; }

    public ObservableCollection<CreditStatementReceivableClientDto> Receivables { get; }

    public ObservableCollection<CreditStatementPaymentClientDto> Payments { get; }

    public string CustomerName => string.IsNullOrWhiteSpace(Statement.Profile.CustomerName)
        ? "Cliente"
        : Statement.Profile.CustomerName;

    public string CustomerCedula => Statement.Profile.CustomerId > 0
        ? $"Cliente #{Statement.Profile.CustomerId}"
        : string.Empty;

    public decimal TodayRate => Statement.TodayRate;

    /// <summary>House-formatted rate (es-VE comma decimals) for the header pill.</summary>
    public string TodayRateDisplay => CurrencyDisplay.Number(TodayRate, 2);

    public bool IsStatusActive => Statement.Profile.IsActive
        && Statement.Profile.IsCreditEnabled
        && Statement.Profile.Status == CreditStatus.Active;

    public decimal CurrentDebtUSD => Statement.Profile.CurrentDebtUSD;

    public decimal CurrentDebtBsS => Statement.CurrentDebtTodayBsS;

    public decimal AvailableCreditUSD => Statement.Profile.AvailableCreditUSD;

    public decimal UtilizationPercent => Statement.Profile.UtilizationPercent;

    public string StatusLabel => Statement.Profile.StatusLabel;

    public bool HasOverdue => Receivables.Any(row => row.IsOverdue);

    public decimal TotalPaymentsUSD => Payments.Sum(payment => payment.AmountUSD);

    public decimal TotalFxDifferenceBsS => Payments.Sum(payment => payment.FxDifferenceBsS);

    // DataGridColumn.Header is object-typed: StringFormat is ignored there, so the complete
    // labels are composed here from the active monetary profile instead of the raw symbol.
    public string ReceivablesBalanceHeader => $"SALDO {MonetaryProfilePresenter.Instance.PrimaryCurrencyCode}";

    public string ReceivablesBalanceTodayHeader => $"SALDO HOY {MonetaryProfilePresenter.Instance.LocalCurrencySymbol}";

    public string PaymentsAmountPrimaryHeader => $"MONTO {MonetaryProfilePresenter.Instance.PrimaryCurrencyCode}";

    public string PaymentsAmountLocalHeader => $"{MonetaryProfilePresenter.Instance.LocalCurrencySymbol} COBRADOS";

    public string PaymentsFxHeader => $"DIFERENCIAL {MonetaryProfilePresenter.Instance.LocalCurrencySymbol}";

    [RelayCommand]
    private void Close()
    {
        _dialogService.CloseCurrentModal(null);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            Receivables.Clear();
            Payments.Clear();
        }
        _disposed = true;
    }
}
