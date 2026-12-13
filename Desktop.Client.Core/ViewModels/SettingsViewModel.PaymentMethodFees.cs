using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Desktop.Client.Services;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

/// <summary>
/// F4-WU1 (Paso 14): administración de reglas de comisión de medios de pago dentro de
/// "Métodos de Pago y Caja". El endpoint F3 es Admin-only, por lo que la tarjeta y las acciones
/// quedan ocultas/bloqueadas para Manager y Cashier. La comisión es costo del negocio y nunca se
/// agrega al checkout ni al cliente.
/// </summary>
public partial class SettingsViewModel
{
    public sealed class PaymentMethodFeeTypeOption
    {
        public PaymentMethodFeeTypeClient Value { get; init; }

        public string DisplayName { get; init; } = string.Empty;
        public override string ToString() => DisplayName;
    }

    public ObservableCollection<PaymentMethodFeeRuleClientDto> PaymentMethodFeeRules { get; } = new();

    public ObservableCollection<PaymentMethodDto> FeeEligiblePaymentMethods { get; } = new();

    /// <summary>
    /// Sugerencias del campo combinado: métodos configurados y nombres ya usados por reglas.
    /// El usuario puede ignorarlas y escribir un método nuevo.
    /// </summary>
    public ObservableCollection<string> FeeMethodSuggestions { get; } = new();

    public ObservableCollection<PaymentMethodFeeTypeOption> FeeTypeOptions { get; } = new()
    {
        new PaymentMethodFeeTypeOption
        {
            Value = PaymentMethodFeeTypeClient.Percentage,
            DisplayName = "Porcentaje (%)"
        },
        new PaymentMethodFeeTypeOption
        {
            Value = PaymentMethodFeeTypeClient.Fixed,
            DisplayName = "Monto fijo"
        },
        new PaymentMethodFeeTypeOption
        {
            Value = PaymentMethodFeeTypeClient.PercentagePlusFixed,
            DisplayName = "Porcentaje + fijo"
        }
    };

    public ObservableCollection<string> FeeCurrencyOptions { get; } = new();

    [ObservableProperty]
    private bool _isFeeRuleLoading;

    [ObservableProperty]
    private bool _isFeeRuleSaving;

    [ObservableProperty]
    private bool _isFeeRuleFormVisible;

    [ObservableProperty]
    private string _feeRuleStatus = string.Empty;

    [ObservableProperty]
    private int? _editingFeeRuleId;

    [ObservableProperty]
    private PaymentMethodDto? _selectedFeePaymentMethod;

    /// <summary>
    /// Texto libre del método de pago. En alta acepta un nombre nuevo; al editar se precarga y
    /// permanece de solo lectura porque el endpoint de actualización no admite cambiar el método.
    /// </summary>
    [ObservableProperty]
    private string _feePaymentMethodName = string.Empty;

    [ObservableProperty]
    private PaymentMethodFeeTypeOption? _selectedFeeTypeOption;

    [ObservableProperty]
    private string _feePercentageText = string.Empty;

    [ObservableProperty]
    private string _feeFixedAmountText = string.Empty;

    [ObservableProperty]
    private string _feeCurrencyCode = "USD";

    [ObservableProperty]
    private DateTime? _feeEffectiveFromDate = DateTime.Today;

    [ObservableProperty]
    private DateTime? _feeEffectiveToDate;

    [ObservableProperty]
    private bool _isFeeRuleActive = true;

    [ObservableProperty]
    private string _feeRuleValidationMessage = string.Empty;

    [ObservableProperty]
    private bool _feeMethodNameHasError;

    [ObservableProperty]
    private bool _feeValueHasError;

    [ObservableProperty]
    private bool _feeDateHasError;

    public bool CanEditPaymentMethodFeeRules => UserSession == null || UserSession.IsAdmin;

    public bool IsNewFeeRule => !EditingFeeRuleId.HasValue;

    public bool IsFeePaymentMethodEditable => IsNewFeeRule;

    public bool CanSaveFeeRule =>
        CanEditPaymentMethodFeeRules
        && IsFeeRuleFormVisible
        && !IsFeeRuleSaving
        && !HasFeeRuleValidationError;

    public bool HasFeeRuleStatus => !string.IsNullOrWhiteSpace(FeeRuleStatus);

    public bool HasFeeRuleValidationError => !string.IsNullOrWhiteSpace(FeeRuleValidationMessage);

    public string FeeRuleFormTitle => IsNewFeeRule
        ? "Nueva regla de comisión"
        : $"Editando regla: {FeePaymentMethodName.Trim()}";

    public string FeeValueLabel => SelectedFeeTypeOption?.Value switch
    {
        PaymentMethodFeeTypeClient.Fixed => "Monto fijo",
        PaymentMethodFeeTypeClient.PercentagePlusFixed => "Valor",
        _ => "Porcentaje"
    };

    public string FeeValueSuffix => SelectedFeeTypeOption?.Value == PaymentMethodFeeTypeClient.Fixed
        ? FeeCurrencyCode
        : "%";

    public string FeeFixedSuffix => FeeCurrencyCode;

    public bool ShowFeePercentage => SelectedFeeTypeOption?.Value != PaymentMethodFeeTypeClient.Fixed;

    public bool ShowFeeFixedAmount =>
        SelectedFeeTypeOption?.Value is PaymentMethodFeeTypeClient.Fixed
            or PaymentMethodFeeTypeClient.PercentagePlusFixed;

    partial void OnEditingFeeRuleIdChanged(int? value)
    {
        OnPropertyChanged(nameof(IsNewFeeRule));
        OnPropertyChanged(nameof(IsFeePaymentMethodEditable));
        OnPropertyChanged(nameof(FeeRuleFormTitle));
        RevalidateFeeRuleForm();
    }

    partial void OnIsFeeRuleSavingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSaveFeeRule));
        SaveFeeRuleCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsFeeRuleFormVisibleChanged(bool value)
    {
        if (value)
        {
            RefreshFeeMethodSuggestions();
        }

        RevalidateFeeRuleForm();
    }

    partial void OnFeeRuleStatusChanged(string value)
        => OnPropertyChanged(nameof(HasFeeRuleStatus));

    partial void OnFeeRuleValidationMessageChanged(string value)
        => OnPropertyChanged(nameof(HasFeeRuleValidationError));

    partial void OnSelectedFeePaymentMethodChanged(PaymentMethodDto? value)
    {
        if (value != null
            && !string.Equals(
                NormalizeFeeMethodName(FeePaymentMethodName),
                NormalizeFeeMethodName(value.Name),
                StringComparison.OrdinalIgnoreCase))
        {
            FeePaymentMethodName = value.Name;
        }

        RevalidateFeeRuleForm();
    }

    partial void OnFeePaymentMethodNameChanged(string value)
    {
        SelectedFeePaymentMethod = ResolveFeePaymentMethod(value);
        OnPropertyChanged(nameof(FeeRuleFormTitle));
        RevalidateFeeRuleForm();
    }

    partial void OnFeePercentageTextChanged(string value) => RevalidateFeeRuleForm();

    partial void OnFeeFixedAmountTextChanged(string value) => RevalidateFeeRuleForm();

    partial void OnFeeEffectiveFromDateChanged(DateTime? value) => RevalidateFeeRuleForm();

    partial void OnFeeEffectiveToDateChanged(DateTime? value) => RevalidateFeeRuleForm();

    partial void OnFeeCurrencyCodeChanged(string value)
    {
        OnPropertyChanged(nameof(FeeValueSuffix));
        OnPropertyChanged(nameof(FeeFixedSuffix));
        RevalidateFeeRuleForm();
    }

    partial void OnSelectedFeeTypeOptionChanged(PaymentMethodFeeTypeOption? value)
    {
        OnPropertyChanged(nameof(ShowFeePercentage));
        OnPropertyChanged(nameof(ShowFeeFixedAmount));
        OnPropertyChanged(nameof(FeeValueLabel));
        OnPropertyChanged(nameof(FeeValueSuffix));
        RevalidateFeeRuleForm();
    }

    [RelayCommand]
    public async Task LoadPaymentMethodFeeRulesAsync()
    {
        SyncFeeEligiblePaymentMethods();
        RefreshFeeCurrencyOptions();
        RefreshFeeMethodSuggestions();

        if (!CanEditPaymentMethodFeeRules)
        {
            PaymentMethodFeeRules.Clear();
            return;
        }

        if (_profitabilityService == null)
        {
            return;
        }

        IsFeeRuleLoading = true;
        FeeRuleStatus = string.Empty;
        try
        {
            var rules = await _profitabilityService.GetFeeRulesAsync(
                paymentMethodId: null,
                activeOnly: null);
            PaymentMethodFeeRules.Clear();
            foreach (var rule in rules)
            {
                PaymentMethodFeeRules.Add(rule);
            }

            RefreshFeeMethodSuggestions();
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError(
                $"Error al cargar las reglas de comisión: {ex.Message}",
                nameof(SettingsViewModel));
            FeeRuleStatus = "No se pudieron cargar las reglas de comisión. Inténtelo de nuevo.";
        }
        finally
        {
            IsFeeRuleLoading = false;
        }
    }

    [RelayCommand]
    private void NewFeeRule()
    {
        if (!CanEditPaymentMethodFeeRules)
        {
            return;
        }

        EditingFeeRuleId = null;
        SelectedFeePaymentMethod = null;
        FeePaymentMethodName = string.Empty;
        SelectedFeeTypeOption = FeeTypeOptions[0];
        FeePercentageText = string.Empty;
        FeeFixedAmountText = string.Empty;
        FeeCurrencyCode = FeeCurrencyOptions.FirstOrDefault() ?? "USD";
        FeeEffectiveFromDate = DateTime.Today;
        FeeEffectiveToDate = null;
        IsFeeRuleActive = true;
        FeeRuleStatus = string.Empty;
        RefreshFeeMethodSuggestions();
        IsFeeRuleFormVisible = true;
    }

    [RelayCommand]
    private void EditFeeRule(PaymentMethodFeeRuleClientDto? rule)
    {
        if (!CanEditPaymentMethodFeeRules || rule == null)
        {
            return;
        }

        EditingFeeRuleId = rule.Id;
        var method = ResolveFeePaymentMethod(rule.PaymentMethodName);
        if (method == null)
        {
            method = new PaymentMethodDto
            {
                Id = rule.PaymentMethodId,
                Name = rule.PaymentMethodName,
                IsCash = false
            };
            FeeEligiblePaymentMethods.Add(method);
        }

        SelectedFeePaymentMethod = method;
        FeePaymentMethodName = rule.PaymentMethodName;
        SelectedFeeTypeOption = FeeTypeOptions.FirstOrDefault(option => option.Value == rule.FeeType)
            ?? FeeTypeOptions[0];
        FeePercentageText = FormatFeeDecimal(rule.Percentage);
        FeeFixedAmountText = FormatFeeDecimal(rule.FixedAmount);
        FeeCurrencyCode = string.IsNullOrWhiteSpace(rule.CurrencyCode) ? "USD" : rule.CurrencyCode;
        // El backend trata las fechas de vigencia como UTC; el DatePicker conserva el día
        // almacenado para que editar y volver a guardar no desplace la regla un día.
        FeeEffectiveFromDate = rule.EffectiveFromUtc.Date;
        FeeEffectiveToDate = rule.EffectiveToUtc?.Date;
        IsFeeRuleActive = rule.IsActive;
        FeeRuleStatus = string.Empty;
        RefreshFeeMethodSuggestions();
        IsFeeRuleFormVisible = true;
    }

    [RelayCommand]
    private void CancelFeeRuleEdit()
    {
        IsFeeRuleFormVisible = false;
        FeeRuleStatus = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanSaveFeeRule))]
    private async Task SaveFeeRuleAsync()
    {
        if (!CanEditPaymentMethodFeeRules || IsFeeRuleSaving)
        {
            return;
        }

        if (_profitabilityService == null)
        {
            FeeRuleStatus = "El servicio de reglas de comisión no está disponible.";
            return;
        }

        if (!TryBuildFeeValues(
                out var normalizedMethodName,
                out var feeType,
                out var percentage,
                out var fixedAmount,
                out var effectiveFromUtc,
                out var effectiveToUtc,
                out var error))
        {
            FeeRuleStatus = error;
            RevalidateFeeRuleForm();
            return;
        }

        var isUpdate = EditingFeeRuleId.HasValue;
        var existingMethod = isUpdate ? null : ResolveFeePaymentMethod(normalizedMethodName);

        IsFeeRuleSaving = true;
        FeeRuleStatus = string.Empty;
        try
        {
            PaymentMethodFeeRuleClientDto? saved;
            if (isUpdate)
            {
                saved = await _profitabilityService.UpdateFeeRuleAsync(
                    EditingFeeRuleId!.Value,
                    new UpdatePaymentMethodFeeRuleClientRequest
                    {
                        FeeType = feeType,
                        Percentage = percentage,
                        FixedAmount = fixedAmount,
                        CurrencyCode = FeeCurrencyCode.Trim(),
                        EffectiveFromUtc = effectiveFromUtc,
                        EffectiveToUtc = effectiveToUtc,
                        IsActive = IsFeeRuleActive
                    });
            }
            else if (existingMethod != null)
            {
                saved = await _profitabilityService.CreateFeeRuleAsync(
                    new CreatePaymentMethodFeeRuleClientRequest
                    {
                        PaymentMethodId = existingMethod.Id,
                        FeeType = feeType,
                        Percentage = percentage,
                        FixedAmount = fixedAmount,
                        CurrencyCode = FeeCurrencyCode.Trim(),
                        EffectiveFromUtc = effectiveFromUtc,
                        EffectiveToUtc = effectiveToUtc,
                        IsActive = IsFeeRuleActive
                    });
            }
            else
            {
                saved = await CreateMethodWithCommissionAsync(
                    normalizedMethodName,
                    feeType,
                    percentage,
                    fixedAmount,
                    effectiveFromUtc,
                    effectiveToUtc);
            }

            if (saved == null)
            {
                IsFeeRuleFormVisible = false;
                await LoadPaymentMethodFeeRulesAsync();
                FeeRuleStatus =
                    "El método de pago se creó, pero su regla de comisión no está disponible. Actualice la lista.";
                return;
            }

            ReplaceFeeRule(saved);
            RefreshFeeMethodSuggestions();
            IsFeeRuleFormVisible = false;
            FeeRuleStatus = isUpdate
                ? "Regla de comisión actualizada correctamente."
                : "Regla de comisión guardada correctamente.";
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError(
                $"Error al guardar la regla de comisión: {ex.Message}",
                nameof(SettingsViewModel));
            FeeRuleStatus = "No se pudo guardar la regla de comisión. Verifique los valores e intente nuevamente.";
            _dialogService?.ShowError(
                "Reglas de comisión",
                "No se pudo guardar la regla de comisión. Verifique los valores e intente nuevamente.");
        }
        finally
        {
            IsFeeRuleSaving = false;
        }
    }

    /// <summary>
    /// Alta atómica método + comisión (POST /api/PaymentMethods). La regla resultante se relee
    /// para reflejar su Id y luego se ajustan las fechas elegidas: el bloque de comisión del
    /// cliente no transporta vigencia y el backend la inicializa en el día actual.
    /// </summary>
    private async Task<PaymentMethodFeeRuleClientDto?> CreateMethodWithCommissionAsync(
        string methodName,
        PaymentMethodFeeTypeClient feeType,
        decimal? percentage,
        decimal? fixedAmount,
        DateTime effectiveFromUtc,
        DateTime? effectiveToUtc)
    {
        var createdMethod = await _paymentService.CreateAsync(new PaymentMethodDto
        {
            Name = methodName,
            IsActive = true,
            IsCash = false,
            RequiresReference = false,
            Currency = FeeCurrencyCode.Trim(),
            Commission = new PaymentMethodCommissionClientDto
            {
                FeeType = (int)feeType,
                Percentage = percentage,
                FixedAmount = fixedAmount,
                CurrencyCode = FeeCurrencyCode.Trim(),
                IsActive = IsFeeRuleActive
            }
        });

        if (createdMethod.Id <= 0)
        {
            return null;
        }

        PaymentMethods.Add(createdMethod);
        FeeEligiblePaymentMethods.Add(createdMethod);

        var createdRules = await _profitabilityService!.GetFeeRulesAsync(
            createdMethod.Id,
            activeOnly: null);
        var createdRule = createdRules.FirstOrDefault();
        if (createdRule == null)
        {
            return null;
        }

        if (createdRule.EffectiveFromUtc.Date == effectiveFromUtc.Date
            && createdRule.EffectiveToUtc?.Date == effectiveToUtc?.Date)
        {
            return createdRule;
        }

        return await _profitabilityService.UpdateFeeRuleAsync(
            createdRule.Id,
            new UpdatePaymentMethodFeeRuleClientRequest
            {
                FeeType = feeType,
                Percentage = percentage,
                FixedAmount = fixedAmount,
                CurrencyCode = FeeCurrencyCode.Trim(),
                EffectiveFromUtc = effectiveFromUtc,
                EffectiveToUtc = effectiveToUtc,
                IsActive = IsFeeRuleActive
            });
    }

    [RelayCommand]
    private async Task DeleteFeeRuleAsync(PaymentMethodFeeRuleClientDto? rule)
    {
        if (!CanEditPaymentMethodFeeRules || rule == null)
        {
            return;
        }

        if (_profitabilityService == null)
        {
            FeeRuleStatus = "El servicio de reglas de comisión no está disponible.";
            return;
        }

        var confirmed = _dialogService?.ShowConfirm(
            "Desactivar regla de comisión",
            $"¿Está seguro de desactivar la regla de comisión de '{rule.PaymentMethodName}'?\n\nLa regla quedará inactiva; los cobros históricos conservan su comisión registrada.") == true;
        if (!confirmed)
        {
            return;
        }

        try
        {
            await _profitabilityService!.DeleteFeeRuleAsync(rule.Id);
            rule.IsActive = false;
            FeeRuleStatus = "Regla de comisión desactivada correctamente.";
            OnPropertyChanged(nameof(PaymentMethodFeeRules));
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError(
                $"Error al desactivar la regla de comisión: {ex.Message}",
                nameof(SettingsViewModel));
            FeeRuleStatus = "No se pudo desactivar la regla de comisión. Inténtelo de nuevo.";
            _dialogService?.ShowError(
                "Reglas de comisión",
                "No se pudo desactivar la regla de comisión. Intente nuevamente.");
        }
    }

    private PaymentMethodDto? ResolveFeePaymentMethod(string? name)
    {
        var normalized = NormalizeFeeMethodName(name);
        if (normalized.Length == 0)
        {
            return null;
        }

        return FeeEligiblePaymentMethods.FirstOrDefault(method =>
            string.Equals(
                NormalizeFeeMethodName(method.Name),
                normalized,
                StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshFeeMethodSuggestions()
    {
        var names = FeeEligiblePaymentMethods
            .Select(method => NormalizeFeeMethodName(method.Name))
            .Concat(PaymentMethodFeeRules.Select(rule => NormalizeFeeMethodName(rule.PaymentMethodName)))
            .Where(name => name.Length is >= 2 and <= 80)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        FeeMethodSuggestions.Clear();
        foreach (var name in names)
        {
            FeeMethodSuggestions.Add(name);
        }
    }
}
