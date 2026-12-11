using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 44-checkout: el KPI RESTANTE no puede mostrar "Cubierto" con pagos en cero. Un preview
/// fresco con total cero no puede fijar el saldo: el TOTAL cae al snapshot local y el
/// RESTANTE debe caer con él (regresión del estado verde con PAGADO Bs.S 0,00).
/// </summary>
public class CheckoutRemainingCoverageTests
{
    private static readonly PaymentMethodDto CashMethod = new()
    {
        Id = 1,
        Name = "Efectivo Bs.S",
        IsCash = true,
        RequiresReference = false,
        IsActive = true,
        Currency = "Bs.S"
    };

    private static CheckoutViewModel CreateViewModel(Mock<ISalesService> salesService, SaleDto sale)
    {
        var vm = new CheckoutViewModel(
            sale: sale,
            availableMethods: new ObservableCollection<PaymentMethodDto> { CashMethod },
            salesService: salesService.Object,
            currentExchangeRate: 50m);

        // Aislamiento del bus global compartido entre pruebas.
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static async Task AwaitPreviewAsync(CheckoutViewModel vm)
    {
        var pending = vm.PendingPreview;
        if (pending != null) await pending;
    }

    /// <summary>Espejo mínimo del preview: deriva el saldo de los pagos del request.</summary>
    private static CheckoutPreviewClientDto BuildPreview(decimal totalUsd, decimal rate, IEnumerable<SalePaymentDto> payments)
    {
        var list = payments.ToList();
        decimal totalBsS = Math.Round(totalUsd * rate, 2, MidpointRounding.AwayFromZero);
        decimal paidUsd = list.Sum(p => p.Amount);
        decimal paidBsS = list.Sum(p => p.AmountBsS > 0m ? p.AmountBsS : p.AmountLocal);

        return new CheckoutPreviewClientDto
        {
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            TotalPaidUSD = paidUsd,
            TotalPaidBsS = paidBsS,
            RemainingBalanceUSD = Math.Max(0m, totalUsd - paidUsd),
            RemainingBalanceBsS = Math.Max(0m, totalBsS - paidBsS),
            IsFullyPaid = totalUsd - paidUsd <= 0.05m
        };
    }

    [Fact]
    public async Task OpenWithZeroPayments_ZeroTotalPreview_ShowsFullRemaining_AndIsNotCovered()
    {
        // El harness E2E responde un preview sin líneas (0/0) mientras la venta mostrada
        // conserva su total: el RESTANTE no puede quedar "Cubierto Bs.S 0,00".
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = 0m,
                TotalBsS = 0m,
                RemainingBalanceUSD = 0m,
                RemainingBalanceBsS = 0m,
                IsFullyPaid = true
            });

        var sale = new SaleDto
        {
            Id = 1,
            TotalUSD = 4.30m,
            TotalBsS = 215m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Consumidor Final"
        };

        using var vm = CreateViewModel(salesService, sale);
        await AwaitPreviewAsync(vm);

        Assert.Equal(0m, vm.PaidAmountLocal);
        Assert.Equal(215m, vm.TotalAmountLocal);
        Assert.Equal(215m, vm.RemainingBalanceLocal);
        Assert.Equal(4.30m, vm.RemainingUsdEffective);
        Assert.Equal("RESTANTE", vm.RemainingLabel);
        Assert.False(vm.IsRemainingCovered);
    }

    [Fact]
    public async Task FullPayment_OverPositiveTotal_IsCovered()
    {
        var salesService = new Mock<ISalesService>();
        salesService
            .Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal rate, IEnumerable<SalePaymentDto> payments) => BuildPreview(100m, rate, payments));

        var sale = new SaleDto
        {
            Id = 1,
            TotalUSD = 100m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "Maria Perez"
        };

        using var vm = CreateViewModel(salesService, sale);
        vm.SelectedMethod = CashMethod;
        vm.AmountBsSText = "5000,00";
        vm.AddPaymentCommand.Execute(null);
        await AwaitPreviewAsync(vm);

        Assert.True(vm.TotalAmountLocal > 0m);
        Assert.True(vm.PaidAmountLocal >= vm.TotalAmountLocal);
        Assert.Equal(0m, vm.RemainingBalanceLocal);
        Assert.True(vm.IsRemainingCovered);
    }
}
