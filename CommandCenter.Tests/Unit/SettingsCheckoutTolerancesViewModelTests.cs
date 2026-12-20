using System.Collections.Generic;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class SettingsCheckoutTolerancesViewModelTests
{
    private static SettingsViewModel CreateViewModel(Mock<ISettingsService> settings, UserRole role = UserRole.Admin)
    {
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetAllMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto>());
        settings.Setup(s => s.GetCurrencyFormatAsync()).ReturnsAsync("Venezuelan");
        settings.Setup(s => s.GetTimeZoneAsync()).ReturnsAsync(string.Empty);
        settings.Setup(s => s.GetAllowNegativeStockAsync()).ReturnsAsync(false);
        settings.Setup(s => s.GetPricingPoliciesAsync()).ReturnsAsync(new PricingPoliciesDto());
        settings.Setup(s => s.GetCashAdvanceCommissionAsync()).ReturnsAsync(new CashAdvanceCommissionSettingsDto());

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "User", Role = role, Cedula = "V-1", IsActive = true });
        return new SettingsViewModel(payments.Object, settings.Object, session);
    }

    [Fact]
    public async Task LoadValidateAndSave_EnforcesDirtyStateAndRange()
    {
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.GetCheckoutTolerancesAsync()).ReturnsAsync(new CheckoutToleranceSettingsDto
        {
            SaleUnderpaymentToleranceBsS = 1.00m,
            SaleOverpaymentToleranceBsS = 1.00m,
            ChangeShortfallToleranceBsS = 1.00m,
            ChangeOverpaymentToleranceBsS = 1.00m,
            ApplySaleTolerancesToElectronicMethods = false
        });
        settings.Setup(s => s.SetCheckoutTolerancesAsync(It.IsAny<CheckoutToleranceSettingsDto>()))
            .ReturnsAsync((CheckoutToleranceSettingsDto dto) => dto);

        using var vm = CreateViewModel(settings);
        await vm.EnsureLoadedAsync();

        Assert.False(vm.CanSaveCheckoutTolerances);

        vm.SaleUnderpaymentToleranceText = "50.01";
        Assert.True(vm.HasSaleUnderpaymentToleranceError);
        Assert.False(vm.CanSaveCheckoutTolerances);

        vm.SaleUnderpaymentToleranceText = "2.00";
        vm.SaleOverpaymentToleranceText = "1.50";
        vm.ChangeShortfallToleranceText = "3.00";
        vm.ChangeOverpaymentToleranceText = "0.50";
        vm.ApplySaleTolerancesToElectronicMethods = true;
        Assert.True(vm.CanSaveCheckoutTolerances);

        await vm.SaveCheckoutTolerancesCommand.ExecuteAsync(null);
        Assert.True(vm.IsCheckoutTolerancesSaved);
        Assert.False(vm.HasCheckoutTolerancesChanges);
        Assert.False(vm.CanSaveCheckoutTolerances);
        settings.Verify(s => s.SetCheckoutTolerancesAsync(It.Is<CheckoutToleranceSettingsDto>(d =>
            d.SaleUnderpaymentToleranceBsS == 2.00m
            && d.SaleOverpaymentToleranceBsS == 1.50m
            && d.ChangeShortfallToleranceBsS == 3.00m
            && d.ChangeOverpaymentToleranceBsS == 0.50m
            && d.ApplySaleTolerancesToElectronicMethods)), Times.Once);
    }

    [Fact]
    public async Task NonAdmin_CannotEditOrSaveCheckoutTolerances()
    {
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.GetCheckoutTolerancesAsync()).ReturnsAsync(new CheckoutToleranceSettingsDto());

        using var vm = CreateViewModel(settings, role: UserRole.Manager);
        await vm.EnsureLoadedAsync();

        Assert.False(vm.CanEditCheckoutTolerances);
        vm.SaleUnderpaymentToleranceText = "2.00";
        Assert.False(vm.CanSaveCheckoutTolerances);
    }
}
