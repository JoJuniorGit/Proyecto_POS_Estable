using System.Collections.Generic;
using System.Linq;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T4 (F3, S5/S7): la devolución de venta a crédito solo puede confirmarse con una cantidad
/// solicitada, y el total reacciona a cada cambio de línea sin recalcular la aritmética.
/// </summary>
public class CreditReturnDialogTests
{
    private static CreditReceivableClientItemDto Receivable() => new()
    {
        ReceivableId = 3,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        SaleId = 11,
        InvoiceNumber = 21,
        OriginalUSD = 100m,
        BalanceUSD = 40m,
        BalanceTodayBsS = 1600m,
        Status = "Parcial"
    };

    private static SaleItemDto UnitItem(decimal quantity = 2m, decimal unitPrice = 50m) => new()
    {
        Id = 4,
        ProductId = 1,
        ProductName = "Producto A",
        Quantity = quantity,
        IsFractional = false,
        UnitPrice = unitPrice,
        Subtotal = quantity * unitPrice
    };

    private static SaleItemDto FractionalItem(decimal quantity = 1.5m, decimal unitPrice = 10m) => new()
    {
        Id = 5,
        ProductId = 2,
        ProductName = "Producto a granel",
        Quantity = quantity,
        IsFractional = true,
        UnitOfMeasure = UnitOfMeasureType.Kg,
        UnitPrice = unitPrice,
        Subtotal = quantity * unitPrice
    };

    private static CreditReturnDialogViewModel CreateViewModel(params SaleItemDto[] items) => new(
        new Mock<ISalesService>().Object,
        new Mock<IDialogService>().Object,
        Receivable(),
        new SaleDto { Id = 11, Items = items.ToList() });

    [Fact]
    public void CanConfirm_WhenNothingRequested_IsFalse()
    {
        var vm = CreateViewModel(UnitItem());

        Assert.Equal(0m, vm.RequestedReturnUSD);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public void CanConfirm_WhenQuantityRequested_IsTrue()
    {
        var vm = CreateViewModel(UnitItem());

        vm.Lines[0].QuantityText = "1";

        Assert.Equal(50m, vm.RequestedReturnUSD);
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public void QuantityChange_RefreshesRequestedTotalDisplayAndCanConfirm()
    {
        var vm = CreateViewModel(UnitItem(quantity: 2m, unitPrice: 25m));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        vm.Lines[0].QuantityText = "2";

        Assert.Equal(50m, vm.RequestedReturnUSD);
        Assert.Contains(nameof(CreditReturnDialogViewModel.RequestedReturnUSD), changed);
        Assert.Contains(nameof(CreditReturnDialogViewModel.RequestedReturnDisplay), changed);
        Assert.Contains(nameof(CreditReturnDialogViewModel.CanConfirm), changed);
    }

    [Fact]
    public void QuantityAndUnitPrice_KeepTheSubtotalContract()
    {
        var line = CreateViewModel(UnitItem(quantity: 3m, unitPrice: 12.5m)).Lines[0];

        line.QuantityText = "2";

        Assert.Equal(2m, line.Quantity);
        Assert.Equal(25m, line.SubtotalUSD);
    }
}
