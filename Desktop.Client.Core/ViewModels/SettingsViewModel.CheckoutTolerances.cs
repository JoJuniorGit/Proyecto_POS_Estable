using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class SettingsViewModel
{
    public const decimal MinCheckoutToleranceBsS = 0.00m;
    public const decimal MaxCheckoutToleranceBsS = 50.00m;
    public const string CheckoutToleranceRangeError = "Debe estar entre 0,00 y 50,00 Bs.S.";

    private CheckoutToleranceSettingsDto _savedCheckoutTolerances = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckoutTolerancesChanges))]
    [NotifyPropertyChangedFor(nameof(CanSaveCheckoutTolerances))]
    [NotifyCanExecuteChangedFor(nameof(SaveCheckoutTolerancesCommand))]
    private string _saleUnderpaymentToleranceText = "1,00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckoutTolerancesChanges))]
    [NotifyPropertyChangedFor(nameof(CanSaveCheckoutTolerances))]
    [NotifyCanExecuteChangedFor(nameof(SaveCheckoutTolerancesCommand))]
    private string _saleOverpaymentToleranceText = "1,00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckoutTolerancesChanges))]
    [NotifyPropertyChangedFor(nameof(CanSaveCheckoutTolerances))]
    [NotifyCanExecuteChangedFor(nameof(SaveCheckoutTolerancesCommand))]
    private string _changeShortfallToleranceText = "1,00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckoutTolerancesChanges))]
    [NotifyPropertyChangedFor(nameof(CanSaveCheckoutTolerances))]
    [NotifyCanExecuteChangedFor(nameof(SaveCheckoutTolerancesCommand))]
    private string _changeOverpaymentToleranceText = "1,00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckoutTolerancesChanges))]
    [NotifyPropertyChangedFor(nameof(CanSaveCheckoutTolerances))]
    [NotifyCanExecuteChangedFor(nameof(SaveCheckoutTolerancesCommand))]
    private bool _applySaleTolerancesToElectronicMethods;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaleUnderpaymentToleranceError))]
    private string _saleUnderpaymentToleranceError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaleOverpaymentToleranceError))]
    private string _saleOverpaymentToleranceError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChangeShortfallToleranceError))]
    private string _changeShortfallToleranceError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChangeOverpaymentToleranceError))]
    private string _changeOverpaymentToleranceError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveCheckoutTolerances))]
    [NotifyCanExecuteChangedFor(nameof(SaveCheckoutTolerancesCommand))]
    private bool _isCheckoutTolerancesSaving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckoutTolerancesStatus))]
    private string _checkoutTolerancesStatus = string.Empty;

    [ObservableProperty]
    private bool _isCheckoutTolerancesSaved;

    public bool CanEditCheckoutTolerances => UserSession == null || UserSession.CanMutateSettings;

    public bool HasSaleUnderpaymentToleranceError => !string.IsNullOrEmpty(SaleUnderpaymentToleranceError);
    public bool HasSaleOverpaymentToleranceError => !string.IsNullOrEmpty(SaleOverpaymentToleranceError);
    public bool HasChangeShortfallToleranceError => !string.IsNullOrEmpty(ChangeShortfallToleranceError);
    public bool HasChangeOverpaymentToleranceError => !string.IsNullOrEmpty(ChangeOverpaymentToleranceError);
    public bool HasCheckoutTolerancesStatus => !string.IsNullOrWhiteSpace(CheckoutTolerancesStatus);

    public bool HasCheckoutTolerancesChanges
    {
        get
        {
            if (ApplySaleTolerancesToElectronicMethods != _savedCheckoutTolerances.ApplySaleTolerancesToElectronicMethods)
            {
                return true;
            }

            if (!TryParseCheckoutTolerance(SaleUnderpaymentToleranceText, out var under)
                || !TryParseCheckoutTolerance(SaleOverpaymentToleranceText, out var over)
                || !TryParseCheckoutTolerance(ChangeShortfallToleranceText, out var changeShort)
                || !TryParseCheckoutTolerance(ChangeOverpaymentToleranceText, out var changeOver))
            {
                return false;
            }

            return under != _savedCheckoutTolerances.SaleUnderpaymentToleranceBsS
                || over != _savedCheckoutTolerances.SaleOverpaymentToleranceBsS
                || changeShort != _savedCheckoutTolerances.ChangeShortfallToleranceBsS
                || changeOver != _savedCheckoutTolerances.ChangeOverpaymentToleranceBsS;
        }
    }

    public bool CanSaveCheckoutTolerances =>
        CanEditCheckoutTolerances
        && !IsCheckoutTolerancesSaving
        && TryParseCheckoutTolerance(SaleUnderpaymentToleranceText, out _)
        && TryParseCheckoutTolerance(SaleOverpaymentToleranceText, out _)
        && TryParseCheckoutTolerance(ChangeShortfallToleranceText, out _)
        && TryParseCheckoutTolerance(ChangeOverpaymentToleranceText, out _)
        && HasCheckoutTolerancesChanges;

    partial void OnSaleUnderpaymentToleranceTextChanged(string value)
    {
        SaleUnderpaymentToleranceError = ValidateCheckoutToleranceText(value);
        IsCheckoutTolerancesSaved = false;
    }

    partial void OnSaleOverpaymentToleranceTextChanged(string value)
    {
        SaleOverpaymentToleranceError = ValidateCheckoutToleranceText(value);
        IsCheckoutTolerancesSaved = false;
    }

    partial void OnChangeShortfallToleranceTextChanged(string value)
    {
        ChangeShortfallToleranceError = ValidateCheckoutToleranceText(value);
        IsCheckoutTolerancesSaved = false;
    }

    partial void OnChangeOverpaymentToleranceTextChanged(string value)
    {
        ChangeOverpaymentToleranceError = ValidateCheckoutToleranceText(value);
        IsCheckoutTolerancesSaved = false;
    }

    partial void OnApplySaleTolerancesToElectronicMethodsChanged(bool value)
    {
        _ = value;
        IsCheckoutTolerancesSaved = false;
    }

    public async Task LoadCheckoutTolerancesAsync()
    {
        var loaded = await _settingsService.GetCheckoutTolerancesAsync() ?? new CheckoutToleranceSettingsDto();
        ApplySavedCheckoutTolerances(loaded);
        CheckoutTolerancesStatus = string.Empty;
        IsCheckoutTolerancesSaved = false;
    }

    private void ApplySavedCheckoutTolerances(CheckoutToleranceSettingsDto dto)
    {
        _savedCheckoutTolerances = new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = PricingCalculator.RoundToDigital(dto.SaleUnderpaymentToleranceBsS),
            SaleOverpaymentToleranceBsS = PricingCalculator.RoundToDigital(dto.SaleOverpaymentToleranceBsS),
            ChangeShortfallToleranceBsS = PricingCalculator.RoundToDigital(dto.ChangeShortfallToleranceBsS),
            ChangeOverpaymentToleranceBsS = PricingCalculator.RoundToDigital(dto.ChangeOverpaymentToleranceBsS),
            ApplySaleTolerancesToElectronicMethods = dto.ApplySaleTolerancesToElectronicMethods
        };

        SaleUnderpaymentToleranceText = FormatTolerance(dto.SaleUnderpaymentToleranceBsS);
        SaleOverpaymentToleranceText = FormatTolerance(dto.SaleOverpaymentToleranceBsS);
        ChangeShortfallToleranceText = FormatTolerance(dto.ChangeShortfallToleranceBsS);
        ChangeOverpaymentToleranceText = FormatTolerance(dto.ChangeOverpaymentToleranceBsS);
        ApplySaleTolerancesToElectronicMethods = dto.ApplySaleTolerancesToElectronicMethods;

        SaleUnderpaymentToleranceError = string.Empty;
        SaleOverpaymentToleranceError = string.Empty;
        ChangeShortfallToleranceError = string.Empty;
        ChangeOverpaymentToleranceError = string.Empty;
        OnPropertyChanged(nameof(HasCheckoutTolerancesChanges));
        OnPropertyChanged(nameof(CanSaveCheckoutTolerances));
        SaveCheckoutTolerancesCommand.NotifyCanExecuteChanged();
    }

    private static string FormatTolerance(decimal value) => CurrencyDisplay.Number(value, 2);

    private static string ValidateCheckoutToleranceText(string text)
        => TryParseCheckoutTolerance(text, out _) ? string.Empty : CheckoutToleranceRangeError;

    public static bool TryParseCheckoutTolerance(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text) || !DesktopMoneyParser.TryParse(text, out var parsed))
        {
            return false;
        }

        var rounded = PricingCalculator.RoundToDigital(parsed);
        if (rounded < MinCheckoutToleranceBsS || rounded > MaxCheckoutToleranceBsS)
        {
            return false;
        }

        value = rounded;
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanSaveCheckoutTolerances))]
    private async Task SaveCheckoutTolerancesAsync()
    {
        if (!CanEditCheckoutTolerances || IsCheckoutTolerancesSaving)
        {
            return;
        }

        if (!TryParseCheckoutTolerance(SaleUnderpaymentToleranceText, out var under))
        {
            SaleUnderpaymentToleranceError = CheckoutToleranceRangeError;
            return;
        }

        if (!TryParseCheckoutTolerance(SaleOverpaymentToleranceText, out var over))
        {
            SaleOverpaymentToleranceError = CheckoutToleranceRangeError;
            return;
        }

        if (!TryParseCheckoutTolerance(ChangeShortfallToleranceText, out var changeShort))
        {
            ChangeShortfallToleranceError = CheckoutToleranceRangeError;
            return;
        }

        if (!TryParseCheckoutTolerance(ChangeOverpaymentToleranceText, out var changeOver))
        {
            ChangeOverpaymentToleranceError = CheckoutToleranceRangeError;
            return;
        }

        IsCheckoutTolerancesSaving = true;
        IsCheckoutTolerancesSaved = false;
        CheckoutTolerancesStatus = string.Empty;
        try
        {
            var payload = new CheckoutToleranceSettingsDto
            {
                SaleUnderpaymentToleranceBsS = under,
                SaleOverpaymentToleranceBsS = over,
                ChangeShortfallToleranceBsS = changeShort,
                ChangeOverpaymentToleranceBsS = changeOver,
                ApplySaleTolerancesToElectronicMethods = ApplySaleTolerancesToElectronicMethods
            };
            var saved = await _settingsService.SetCheckoutTolerancesAsync(payload) ?? payload;
            ApplySavedCheckoutTolerances(saved);
            IsCheckoutTolerancesSaved = true;
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError(
                $"Error al guardar las tolerancias de cobro y vuelto: {ex.Message}",
                nameof(SettingsViewModel));
            CheckoutTolerancesStatus = $"No se pudieron guardar las tolerancias: {ex.Message}";
            IsCheckoutTolerancesSaved = false;
            _dialogService?.ShowError(
                "Tolerancias de cobro y vuelto",
                "No se pudieron guardar las tolerancias. Intente nuevamente.");
        }
        finally
        {
            IsCheckoutTolerancesSaving = false;
        }
    }
}
