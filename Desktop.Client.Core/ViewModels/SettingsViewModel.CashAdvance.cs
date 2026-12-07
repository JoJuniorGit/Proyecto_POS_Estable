using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.Validation;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Comisiones del adelanto de efectivo por canal. El backend exige Admin para escribir; Manager
/// puede consultar los valores pero la UI y el comando quedan bloqueados. La entrada se valida
/// dos veces: el comportamiento WPF filtra teclado/pegado y el comando revalida el rango.
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransferCommissionValid))]
    [NotifyPropertyChangedFor(nameof(CanSaveCashAdvanceCommission))]
    [NotifyCanExecuteChangedFor(nameof(SaveCashAdvanceCommissionCommand))]
    private string _transferCommissionText = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCashCommissionValid))]
    [NotifyPropertyChangedFor(nameof(CanSaveCashAdvanceCommission))]
    [NotifyCanExecuteChangedFor(nameof(SaveCashAdvanceCommissionCommand))]
    private string _cashCommissionText = "0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransferCommissionError))]
    private string _transferCommissionError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCashCommissionError))]
    private string _cashCommissionError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveCashAdvanceCommission))]
    [NotifyCanExecuteChangedFor(nameof(SaveCashAdvanceCommissionCommand))]
    private bool _isCashAdvanceCommissionSaving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCashAdvanceCommissionStatus))]
    private string _cashAdvanceCommissionStatus = string.Empty;

    [ObservableProperty]
    private bool _isCashAdvanceCommissionSaved;

    public bool CanEditCashAdvanceCommission => UserSession == null || UserSession.CanMutateSettings;

    public bool IsTransferCommissionValid => PercentageInputParser.TryParseInRange(TransferCommissionText, out _);

    public bool IsCashCommissionValid => PercentageInputParser.TryParseInRange(CashCommissionText, out _);

    public bool CanSaveCashAdvanceCommission =>
        CanEditCashAdvanceCommission
        && !IsCashAdvanceCommissionSaving
        && IsTransferCommissionValid
        && IsCashCommissionValid;

    public bool HasTransferCommissionError => !string.IsNullOrEmpty(TransferCommissionError);

    public bool HasCashCommissionError => !string.IsNullOrEmpty(CashCommissionError);

    public bool HasCashAdvanceCommissionStatus => !string.IsNullOrWhiteSpace(CashAdvanceCommissionStatus);

    partial void OnTransferCommissionTextChanged(string value)
    {
        TransferCommissionError = ValidateCommissionText(value);
        IsCashAdvanceCommissionSaved = false;
    }

    partial void OnCashCommissionTextChanged(string value)
    {
        CashCommissionError = ValidateCommissionText(value);
        IsCashAdvanceCommissionSaved = false;
    }

    public async Task LoadCashAdvanceCommissionAsync()
    {
        var settings = await _settingsService.GetCashAdvanceCommissionAsync()
            ?? new CashAdvanceCommissionSettingsDto();
        TransferCommissionText = FormatCommission(settings.TransferCommissionPct);
        CashCommissionText = FormatCommission(settings.CashCommissionPct);
        TransferCommissionError = string.Empty;
        CashCommissionError = string.Empty;
        IsCashAdvanceCommissionSaved = false;

        CashAdvanceCommissionStatus = settings.TransferCommissionPct <= 0m || settings.CashCommissionPct <= 0m
            ? "Comisiones no configuradas. Guarde ambos valores para habilitar el adelanto de efectivo."
            : string.Empty;
    }

    /// <summary>
    /// Normaliza la presentación del campo al perder el foco (sin ceros a la izquierda ni
    /// separador colgante). El texto queda vacío si el operador borró el contenido.
    /// </summary>
    public void NormalizeTransferCommissionText()
        => TransferCommissionText = PercentageInputParser.Normalize(TransferCommissionText);

    public void NormalizeCashCommissionText()
        => CashCommissionText = PercentageInputParser.Normalize(CashCommissionText);

    private static string FormatCommission(decimal value)
    {
        // Respeta el formato numérico activo (Venezolano/Internacional) y quita los ceros
        // decimales sobrantes para que el campo muestre exactamente lo que el usuario ve.
        var formatted = CurrencyDisplay.Number(value, 4);
        return formatted.TrimEnd('0').TrimEnd('.', ',');
    }

    private static string ValidateCommissionText(string text)
        => PercentageInputParser.TryParseInRange(text, out _) ? string.Empty : PercentageInputParser.RangeErrorMessage;

    [RelayCommand(CanExecute = nameof(CanSaveCashAdvanceCommission))]
    private async Task SaveCashAdvanceCommissionAsync()
    {
        if (!CanEditCashAdvanceCommission || IsCashAdvanceCommissionSaving)
        {
            return;
        }

        // Validación defensiva: el filtro de vista no es la única barrera.
        if (!PercentageInputParser.TryParseInRange(TransferCommissionText, out var transfer))
        {
            TransferCommissionError = PercentageInputParser.RangeErrorMessage;
            CashAdvanceCommissionStatus = string.Empty;
            IsCashAdvanceCommissionSaved = false;
            return;
        }

        if (!PercentageInputParser.TryParseInRange(CashCommissionText, out var cash))
        {
            CashCommissionError = PercentageInputParser.RangeErrorMessage;
            CashAdvanceCommissionStatus = string.Empty;
            IsCashAdvanceCommissionSaved = false;
            return;
        }

        TransferCommissionError = string.Empty;
        CashCommissionError = string.Empty;
        IsCashAdvanceCommissionSaved = false;
        IsCashAdvanceCommissionSaving = true;
        CashAdvanceCommissionStatus = string.Empty;
        try
        {
            await _settingsService.SetCashAdvanceCommissionAsync(new CashAdvanceCommissionSettingsDto
            {
                TransferCommissionPct = transfer,
                CashCommissionPct = cash
            });

            TransferCommissionText = FormatCommission(transfer);
            CashCommissionText = FormatCommission(cash);
            IsCashAdvanceCommissionSaved = true;
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError(
                $"Error al guardar las comisiones de adelanto: {ex.Message}",
                nameof(SettingsViewModel));
            CashAdvanceCommissionStatus = $"No se pudieron guardar las comisiones: {ex.Message}";
            IsCashAdvanceCommissionSaved = false;
            _dialogService?.ShowError(
                "Comisiones de adelanto",
                "No se pudieron guardar las comisiones. Intente nuevamente.");
        }
        finally
        {
            IsCashAdvanceCommissionSaving = false;
        }
    }
}
