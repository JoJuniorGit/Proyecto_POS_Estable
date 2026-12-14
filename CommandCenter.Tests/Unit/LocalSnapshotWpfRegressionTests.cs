using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Regresión WPF del caso 1000,00 Bs.S @ 937,36: el diálogo conserva la pata local exacta que
/// digitó el operador, el POS la despacha sin recalcular y el carrito muestra el snapshot
/// persistido en lugar de re-derivar 999,98 desde 1,0668 USD.
/// </summary>
public class LocalSnapshotWpfRegressionTests
{
    private const decimal Rate = 937.36m;
    private const decimal ExactLocal = 1000m;
    private const decimal DerivedUsd = 1.0668m;

    [Fact]
    public void ManualPriceDialog_WithLocalText1000At93736_ReturnsExactLocalAndDerivedUsd()
    {
        var dialog = new ManualPriceDialogViewModel(Rate) { PriceLocalText = "1000" };

        dialog.AcceptCommand.Execute(null);

        Assert.NotNull(dialog.Result);
        Assert.Equal(ExactLocal, dialog.Result!.UnitPriceLocal);
        Assert.Equal(DerivedUsd, dialog.Result.UnitPriceUsd);
    }

    [Fact]
    public async Task PosViewModel_ManualPriceFromLocal1000At93736_DispatchesExactCustomLocal()
    {
        var mockSales = new Mock<ISalesService>();
        var mockProducts = new Mock<IProductService>();
        var mockPayments = new Mock<IPaymentService>();
        var mockRate = new Mock<IExchangeRateService>();
        mockRate.Setup(r => r.CurrentRate).Returns(Rate);
        var mockDialog = new Mock<IDialogService>();

        var cartVm = new CartViewModel(mockSales.Object, mockRate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cartVm);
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

        var product = new ProductQuickInfoDto { Id = 42, Name = "Harina PAN", SKU = "12345670", IsActive = true };
        vm.SelectedSuggestion = product;

        var dialog = new ManualPriceDialogViewModel(Rate) { PriceLocalText = "1000" };
        dialog.AcceptCommand.Execute(null);
        Assert.NotNull(dialog.Result);
        mockDialog.Setup(d => d.ShowManualPriceDialog(Rate, product)).Returns(dialog.Result);
        mockSales
            .Setup(s => s.AddItemAsync(1, 42, 1m, Rate, DerivedUsd, ExactLocal))
            .ReturnsAsync(new SaleDto { Id = 1, Items = new List<SaleItemDto>() });

        await vm.AddManualPriceSuggestionCommand.ExecuteAsync(null);

        mockSales.Verify(s => s.AddItemAsync(1, 42, 1m, Rate, DerivedUsd, ExactLocal), Times.Once);
    }

    [Fact]
    public void CartItemViewModel_WithCustomLocalSnapshotAt93736_Preserves1000AndNot999_98()
    {
        var item = new SaleItemDto
        {
            Id = 1,
            ProductId = 42,
            ProductName = "Harina PAN",
            Quantity = 1m,
            UnitPrice = DerivedUsd,
            UnitPriceBsS = ExactLocal,
            Subtotal = 1.07m,
            SubtotalBsS = ExactLocal,
            IsCustomPrice = true
        };

        var vm = new CartItemViewModel(item, () => { }, Rate, isHistorical: false);

        Assert.Equal(ExactLocal, vm.UnitPriceBsS);
        Assert.Equal(ExactLocal, vm.SubtotalBsS);
        Assert.NotEqual(999.98m, vm.SubtotalBsS);

        vm.QuantityText = "2";

        Assert.Equal(ExactLocal, vm.UnitPriceBsS);
        Assert.Equal(2000m, vm.SubtotalBsS);
    }
}
