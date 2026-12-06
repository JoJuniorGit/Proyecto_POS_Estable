using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class PosViewModelManualPriceF6AndSettingsTests
{
    private static (PosViewModel Vm, Mock<ISalesService> Sales, Mock<IDialogService> Dialog) CreatePosVm()
    {
        var mockSales = new Mock<ISalesService>();
        var mockProducts = new Mock<IProductService>();
        var mockPayments = new Mock<IPaymentService>();
        var mockRate = new Mock<IExchangeRateService>();
        mockRate.Setup(r => r.CurrentRate).Returns(50m);
        var mockDialog = new Mock<IDialogService>();

        var cartVm = new CartViewModel(mockSales.Object, mockRate.Object);
        cartVm.CurrentSale = new SaleDto { Id = 1, Items = new List<SaleItemDto>() };

        var vm = new PosViewModel(
            mockSales.Object,
            mockProducts.Object,
            mockPayments.Object,
            mockRate.Object,
            cartVm,
            new UserSession(),
            mockDialog.Object);

        WeakReferenceMessenger.Default.UnregisterAll(vm);
        WeakReferenceMessenger.Default.UnregisterAll(cartVm);
        return (vm, mockSales, mockDialog);
    }

    [Fact]
    public async Task HandleManualPriceShortcut_WithSingleSuggestion_OpensDialogAndAddsItem()
    {
        var (vm, sales, dialog) = CreatePosVm();
        var product = new ProductQuickInfoDto { Id = 42, Name = "Harina PAN", SKU = "123", IsActive = true };
        vm.Suggestions.Add(product);
        dialog.Setup(d => d.ShowManualPriceDialog(50m, product))
            .Returns(new ManualPriceDialogResult(8m, 400m));
        sales.Setup(s => s.AddItemAsync(1, 42, 1m, 50m, 8m, 400m))
            .ReturnsAsync(new SaleDto { Id = 1, Items = new List<SaleItemDto> { new() { Id = 1, ProductId = 42, Quantity = 1m } } });

        await vm.HandleManualPriceShortcutAsync();

        sales.Verify(s => s.AddItemAsync(1, 42, 1m, 50m, 8m, 400m), Times.Once);
        dialog.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task HandleManualPriceShortcut_WithoutSelection_ShowsDiscreetWarning()
    {
        var (vm, _, dialog) = CreatePosVm();

        await vm.HandleManualPriceShortcutAsync();

        dialog.Verify(
            d => d.ShowWarning("Precio manual (F6)", "Seleccione un producto para fijar precio manual (F6)."),
            Times.Once);
        dialog.Verify(d => d.ShowManualPriceDialog(It.IsAny<decimal>(), It.IsAny<ProductQuickInfoDto?>()), Times.Never);
    }

    [Fact]
    public async Task SettingsViewModel_LoadsAndSavesManualPriceOverrideRoles()
    {
        var settingsMock = new Mock<ISettingsService>();
        settingsMock.Setup(s => s.GetManualPriceOverridePolicyAsync())
            .ReturnsAsync(new ManualPriceOverridePolicyDto { AllowedRoles = new List<string> { "Admin", "Cashier" } });

        IReadOnlyList<string>? savedRoles = null;
        settingsMock.Setup(s => s.SetManualPriceOverridePolicyAsync(It.IsAny<IReadOnlyList<string>>()))
            .ReturnsAsync((IReadOnlyList<string> roles) =>
            {
                savedRoles = roles;
                return new ManualPriceOverridePolicyDto { AllowedRoles = new List<string>(roles) };
            });

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Admin", Role = UserRole.Admin, IsActive = true }, "jwt");

        var vm = new SettingsViewModel(
            Mock.Of<IPaymentService>(),
            settingsMock.Object,
            session,
            Mock.Of<IDialogService>());

        await vm.EnsureLoadedAsync();
        Assert.False(vm.ManualPriceManagerAllowed);
        Assert.True(vm.ManualPriceCashierAllowed);

        vm.ManualPriceManagerAllowed = true;
        await vm.SaveManualPriceOverridePolicyCommand.ExecuteAsync(null);

        Assert.NotNull(savedRoles);
        Assert.Contains("Admin", savedRoles!);
        Assert.Contains("Manager", savedRoles!);
        Assert.Contains("Cashier", savedRoles!);
    }
}
