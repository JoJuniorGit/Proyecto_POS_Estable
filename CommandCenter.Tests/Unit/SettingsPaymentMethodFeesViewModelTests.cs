using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// F4-WU1 (Paso 14): fee-rule management inside "Métodos de Pago y Caja". The backend endpoint is
/// Admin-only, so Managers never load or mutate rules; invalid percentages/effective windows are
/// rejected locally before touching the API.
/// </summary>
public sealed class SettingsPaymentMethodFeesViewModelTests
{
    private readonly Mock<IPaymentService> _paymentService = new();
    private readonly Mock<ISettingsService> _settingsService = new();
    private readonly Mock<IDialogService> _dialogService = new();
    private readonly Mock<IProfitabilityClientService> _profitabilityService = new();

    private SettingsViewModel CreateViewModel(UserRole role = UserRole.Admin)
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Usuario Test", Role = role, IsActive = true });
        return new SettingsViewModel(
            _paymentService.Object,
            _settingsService.Object,
            session,
            _dialogService.Object,
            profitabilityService: _profitabilityService.Object);
    }

    private void SetupEmptyFeeRules()
    {
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto>());
    }

    private async Task<SettingsViewModel> CreateLoadedViewModelAsync()
    {
        SetupEmptyFeeRules();
        var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });
        await vm.LoadPaymentMethodFeeRulesAsync();
        return vm;
    }

    private static void FillPercentageForm(SettingsViewModel vm, string methodName, string percentage)
    {
        vm.NewFeeRuleCommand.Execute(null);
        vm.FeePaymentMethodName = methodName;
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(
            option => option.Value == PaymentMethodFeeTypeClient.Percentage);
        vm.FeePercentageText = percentage;
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = new DateTime(2026, 12, 1);
        vm.FeeEffectiveToDate = null;
    }

    [Fact]
    public async Task Load_AsAdmin_MapsRulesAndEnablesEditing()
    {
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto> { BuildRule() });
        using var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });

        await vm.LoadPaymentMethodFeeRulesAsync();

        Assert.True(vm.CanEditPaymentMethodFeeRules);
        Assert.Single(vm.PaymentMethodFeeRules);
        Assert.Single(vm.FeeEligiblePaymentMethods);
        Assert.Equal("Punto de Venta", vm.PaymentMethodFeeRules[0].PaymentMethodName);
        Assert.False(vm.HasFeeRuleStatus);
    }

    [Fact]
    public async Task Load_AsManager_HidesCardAndNeverCallsApi()
    {
        using var vm = CreateViewModel(UserRole.Manager);

        await vm.LoadPaymentMethodFeeRulesAsync();

        Assert.False(vm.CanEditPaymentMethodFeeRules);
        Assert.Empty(vm.PaymentMethodFeeRules);
        _profitabilityService.Verify(service => service.GetFeeRulesAsync(
            It.IsAny<int?>(),
            It.IsAny<bool?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Save_AsAdmin_CreatesRuleWithParsedValues()
    {
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto>());
        CreatePaymentMethodFeeRuleClientRequest? captured = null;
        _profitabilityService
            .Setup(service => service.CreateFeeRuleAsync(
                It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
                It.IsAny<CancellationToken>()))
            .Callback<CreatePaymentMethodFeeRuleClientRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(BuildRule());
        using var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });
        await vm.LoadPaymentMethodFeeRulesAsync();

        vm.NewFeeRuleCommand.Execute(null);
        vm.SelectedFeePaymentMethod = vm.FeeEligiblePaymentMethods.Single();
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(option => option.Value == PaymentMethodFeeTypeClient.Percentage);
        vm.FeePercentageText = "1,5";
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = new DateTime(2026, 11, 1);
        vm.FeeEffectiveToDate = null;
        vm.IsFeeRuleActive = true;

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(2, captured!.PaymentMethodId);
        Assert.Equal(PaymentMethodFeeTypeClient.Percentage, captured.FeeType);
        Assert.Equal(1.5m, captured.Percentage);
        Assert.Null(captured.FixedAmount);
        Assert.Equal("USD", captured.CurrencyCode);
        Assert.True(captured.IsActive);
        Assert.Single(vm.PaymentMethodFeeRules);
        Assert.Contains("guardada", vm.FeeRuleStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_AsAdmin_UpdatesExistingRule()
    {
        var rule = BuildRule();
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto> { rule });
        UpdatePaymentMethodFeeRuleClientRequest? captured = null;
        _profitabilityService
            .Setup(service => service.UpdateFeeRuleAsync(
                rule.Id,
                It.IsAny<UpdatePaymentMethodFeeRuleClientRequest>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, UpdatePaymentMethodFeeRuleClientRequest, CancellationToken>((_, request, _) => captured = request)
            .ReturnsAsync(BuildRule(percentage: 2.25m));
        using var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });
        await vm.LoadPaymentMethodFeeRulesAsync();

        vm.EditFeeRuleCommand.Execute(rule);
        Assert.Equal(rule.Id, vm.EditingFeeRuleId);
        vm.FeePercentageText = "2,25";

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(PaymentMethodFeeTypeClient.Percentage, captured!.FeeType);
        Assert.Equal(2.25m, captured.Percentage);
        _profitabilityService.Verify(service => service.CreateFeeRuleAsync(
            It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_AsAdmin_ConfirmsAndSoftDeletes()
    {
        var rule = BuildRule();
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto> { rule });
        _dialogService
            .Setup(dialog => dialog.ShowConfirm(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(true);
        _profitabilityService
            .Setup(service => service.DeleteFeeRuleAsync(rule.Id, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        using var vm = CreateViewModel(UserRole.Admin);
        await vm.LoadPaymentMethodFeeRulesAsync();

        await vm.DeleteFeeRuleCommand.ExecuteAsync(rule);

        _profitabilityService.Verify(service => service.DeleteFeeRuleAsync(
            rule.Id,
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(rule.IsActive);
        Assert.Contains("desactivada", vm.FeeRuleStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_WithPercentageAboveHundred_DoesNotCallApi()
    {
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto>());
        using var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });
        await vm.LoadPaymentMethodFeeRulesAsync();

        vm.NewFeeRuleCommand.Execute(null);
        vm.SelectedFeePaymentMethod = vm.FeeEligiblePaymentMethods.Single();
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(option => option.Value == PaymentMethodFeeTypeClient.Percentage);
        vm.FeePercentageText = "120";
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = new DateTime(2026, 11, 1);

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.Contains("porcentaje", vm.FeeRuleStatus, StringComparison.OrdinalIgnoreCase);
        _profitabilityService.Verify(service => service.CreateFeeRuleAsync(
            It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Save_WithInvalidEffectiveRange_DoesNotCallApi()
    {
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(
                null,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto>());
        using var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });
        await vm.LoadPaymentMethodFeeRulesAsync();

        vm.NewFeeRuleCommand.Execute(null);
        vm.SelectedFeePaymentMethod = vm.FeeEligiblePaymentMethods.Single();
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(option => option.Value == PaymentMethodFeeTypeClient.Fixed);
        vm.FeeFixedAmountText = "0,25";
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = new DateTime(2026, 11, 10);
        vm.FeeEffectiveToDate = new DateTime(2026, 11, 1);

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.Contains("vigencia", vm.FeeRuleStatus, StringComparison.OrdinalIgnoreCase);
        _profitabilityService.Verify(service => service.CreateFeeRuleAsync(
            It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Save_AsManager_IsBlocked()
    {
        using var vm = CreateViewModel(UserRole.Manager);

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.False(vm.CanEditPaymentMethodFeeRules);
        _profitabilityService.Verify(service => service.CreateFeeRuleAsync(
            It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task NewRule_WithTypedNewMethodName_CreatesMethodAndCommissionRule()
    {
        SetupEmptyFeeRules();
        PaymentMethodDto? createdMethod = null;
        _paymentService
            .Setup(service => service.CreateAsync(It.IsAny<PaymentMethodDto>()))
            .ReturnsAsync((PaymentMethodDto method) =>
            {
                method.Id = 44;
                createdMethod = method;
                return method;
            });
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(44, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto>
            {
                BuildRule(
                    percentage: 2.7m,
                    methodId: 44,
                    methodName: "Cashea",
                    effectiveFrom: DateTime.SpecifyKind(DateTime.Today, DateTimeKind.Utc))
            });
        using var vm = await CreateLoadedViewModelAsync();

        vm.NewFeeRuleCommand.Execute(null);
        vm.FeePaymentMethodName = "  Cashea  ";
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(
            option => option.Value == PaymentMethodFeeTypeClient.Percentage);
        vm.FeePercentageText = "2,70";
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = DateTime.Today;

        Assert.True(vm.CanSaveFeeRule);
        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.NotNull(createdMethod);
        Assert.Equal("Cashea", createdMethod!.Name);
        Assert.False(createdMethod.RequiresReference);
        Assert.Equal("USD", createdMethod.Currency);
        Assert.NotNull(createdMethod.Commission);
        Assert.Equal((int)PaymentMethodFeeTypeClient.Percentage, createdMethod.Commission!.FeeType);
        Assert.Equal(2.7m, createdMethod.Commission.Percentage);
        Assert.Equal("USD", createdMethod.Commission.CurrencyCode);
        Assert.Contains(vm.PaymentMethods, method => method.Name == "Cashea");
        Assert.Contains(vm.PaymentMethodFeeRules, rule => rule.PaymentMethodName == "Cashea");
        Assert.False(vm.IsFeeRuleFormVisible);
        Assert.Contains("guardada", vm.FeeRuleStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MethodName_BelowTwoCharacters_FlagsMethodAndDisablesSave()
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, "A", "1,5");

        Assert.True(vm.FeeMethodNameHasError);
        Assert.False(vm.CanSaveFeeRule);
        Assert.Contains("al menos 2", vm.FeeRuleValidationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MethodName_WithEightyCharacters_AllowsSave()
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, new string('M', SettingsViewModel.FeeMethodNameMaxLength), "1,5");

        Assert.False(vm.FeeMethodNameHasError);
        Assert.True(vm.CanSaveFeeRule);
        Assert.Empty(vm.FeeRuleValidationMessage);
    }

    [Fact]
    public async Task MethodName_AboveEightyCharacters_FlagsMethodAndDisablesSave()
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, new string('M', SettingsViewModel.FeeMethodNameMaxLength + 1), "1,5");

        Assert.True(vm.FeeMethodNameHasError);
        Assert.False(vm.CanSaveFeeRule);
        Assert.Contains("80", vm.FeeRuleValidationMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("120")]
    [InlineData("12,345")]
    public async Task InvalidPercentage_FlagsValueAndDisablesSave(string percentage)
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, "Zelle", percentage);

        Assert.True(vm.FeeValueHasError);
        Assert.False(vm.CanSaveFeeRule);
        Assert.NotEmpty(vm.FeeRuleValidationMessage);
    }

    [Theory]
    [InlineData("2.7")]
    [InlineData("0,75")]
    public async Task Percentage_AcceptsDotAndCommaSeparators(string percentage)
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, "Zelle", percentage);

        Assert.False(vm.FeeValueHasError);
        Assert.True(vm.CanSaveFeeRule);
        Assert.Empty(vm.FeeRuleValidationMessage);
        Assert.Equal(percentage, vm.FeePercentageText);
    }

    [Fact]
    public async Task FixedAmount_Zero_FlagsValueAndDisablesSave()
    {
        using var vm = await CreateLoadedViewModelAsync();

        vm.NewFeeRuleCommand.Execute(null);
        vm.FeePaymentMethodName = "Zelle";
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(
            option => option.Value == PaymentMethodFeeTypeClient.Fixed);
        vm.FeeFixedAmountText = "0";
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = new DateTime(2026, 12, 1);

        Assert.True(vm.FeeValueHasError);
        Assert.False(vm.CanSaveFeeRule);
        Assert.Contains("mayor que cero", vm.FeeRuleValidationMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EndDateBeforeStartDate_FlagsDateAndDisablesSave()
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, "Zelle", "1,5");
        vm.FeeEffectiveFromDate = new DateTime(2026, 12, 10);
        vm.FeeEffectiveToDate = new DateTime(2026, 12, 1);

        Assert.True(vm.FeeDateHasError);
        Assert.False(vm.CanSaveFeeRule);
        Assert.Contains("vigencia", vm.FeeRuleValidationMessage, StringComparison.OrdinalIgnoreCase);

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        _profitabilityService.Verify(service => service.CreateFeeRuleAsync(
            It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EndDateEqualToStartDate_FlagsDateAndDisablesSave()
    {
        using var vm = await CreateLoadedViewModelAsync();

        FillPercentageForm(vm, "Zelle", "1,5");
        vm.FeeEffectiveFromDate = new DateTime(2026, 12, 10);
        vm.FeeEffectiveToDate = new DateTime(2026, 12, 10);

        Assert.True(vm.FeeDateHasError);
        Assert.False(vm.CanSaveFeeRule);
    }

    [Fact]
    public async Task NewRule_WithoutMethodAndValue_KeepsSaveDisabledUntilBothAreValid()
    {
        using var vm = await CreateLoadedViewModelAsync();

        vm.NewFeeRuleCommand.Execute(null);

        Assert.False(vm.CanSaveFeeRule);
        Assert.False(vm.SaveFeeRuleCommand.CanExecute(null));
        Assert.Contains("método", vm.FeeRuleValidationMessage, StringComparison.OrdinalIgnoreCase);

        vm.FeePaymentMethodName = "Zelle";
        Assert.False(vm.CanSaveFeeRule);

        vm.FeePercentageText = "1,5";
        Assert.True(vm.CanSaveFeeRule);
        Assert.True(vm.SaveFeeRuleCommand.CanExecute(null));
    }

    [Fact]
    public async Task CombinedRule_SendsPercentageAndFixedAmount()
    {
        CreatePaymentMethodFeeRuleClientRequest? captured = null;
        _profitabilityService
            .Setup(service => service.CreateFeeRuleAsync(
                It.IsAny<CreatePaymentMethodFeeRuleClientRequest>(),
                It.IsAny<CancellationToken>()))
            .Callback<CreatePaymentMethodFeeRuleClientRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(BuildRule());
        using var vm = await CreateLoadedViewModelAsync();

        vm.NewFeeRuleCommand.Execute(null);
        vm.FeePaymentMethodName = "Punto de Venta";
        vm.SelectedFeeTypeOption = vm.FeeTypeOptions.Single(
            option => option.Value == PaymentMethodFeeTypeClient.PercentagePlusFixed);
        vm.FeePercentageText = "1,5";
        vm.FeeFixedAmountText = "0,25";
        vm.FeeCurrencyCode = "USD";
        vm.FeeEffectiveFromDate = new DateTime(2026, 12, 1);

        Assert.True(vm.ShowFeePercentage);
        Assert.True(vm.ShowFeeFixedAmount);
        Assert.Equal("%", vm.FeeValueSuffix);
        Assert.Equal("USD", vm.FeeFixedSuffix);
        Assert.True(vm.CanSaveFeeRule);

        await vm.SaveFeeRuleCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(PaymentMethodFeeTypeClient.PercentagePlusFixed, captured!.FeeType);
        Assert.Equal(1.5m, captured.Percentage);
        Assert.Equal(0.25m, captured.FixedAmount);
    }

    [Fact]
    public async Task EditingRule_UsesReadOnlyMethodAndShowsTheCurrentName()
    {
        var rule = BuildRule(methodName: "Zelle");
        _profitabilityService
            .Setup(service => service.GetFeeRulesAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PaymentMethodFeeRuleClientDto> { rule });
        using var vm = CreateViewModel(UserRole.Admin);
        vm.PaymentMethods.Add(new PaymentMethodDto { Id = 2, Name = "Punto de Venta", IsCash = false });
        await vm.LoadPaymentMethodFeeRulesAsync();

        vm.EditFeeRuleCommand.Execute(rule);

        Assert.False(vm.IsFeePaymentMethodEditable);
        Assert.Equal("Zelle", vm.FeePaymentMethodName);
        Assert.Contains("Editando regla: Zelle", vm.FeeRuleFormTitle, StringComparison.Ordinal);
        Assert.Contains("Punto de Venta", vm.FeeMethodSuggestions);
        Assert.Contains("Zelle", vm.FeeMethodSuggestions);
    }

    private static PaymentMethodFeeRuleClientDto BuildRule(
        decimal percentage = 1.5m,
        int methodId = 2,
        string methodName = "Punto de Venta",
        DateTime? effectiveFrom = null) => new()
    {
        Id = 7,
        PaymentMethodId = methodId,
        PaymentMethodName = methodName,
        FeeType = PaymentMethodFeeTypeClient.Percentage,
        Percentage = percentage,
        CurrencyCode = "USD",
        EffectiveFromUtc = effectiveFrom ?? new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        IsActive = true
    };
}
