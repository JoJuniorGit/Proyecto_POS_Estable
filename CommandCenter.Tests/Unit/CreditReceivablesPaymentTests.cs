using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T4 (F3, S3/S6/S9): modal de abono CxC. La captura arranca en la moneda local (Bs.S en Dual) y
/// sólo cambia a USD con métodos de divisas; el monto exacto liquida el saldo sin residuo de
/// redondeo. La imputación sigue siendo FIFO de cartera o explícita por factura.
/// </summary>
[Xunit.Collection(CommandCenter.Tests.CurrencyDisplayStateCollection.Name)]
public class CreditReceivablesPaymentTests
{
    private static CreditReceivableClientItemDto Row(int id, decimal balance, string status = "Vigente") => new()
    {
        ReceivableId = id,
        CustomerId = 7,
        CustomerName = "Ana Pérez",
        CustomerCedulaOrRif = "V-12345678",
        SaleId = 100 + id,
        InvoiceNumber = 200 + id,
        OriginalUSD = balance,
        BalanceUSD = balance,
        BalanceTodayBsS = balance * 40m,
        DueDateUtc = DateTime.UtcNow.AddDays(10),
        Status = status
    };

    private static PaymentMethodDto Cash() => new()
    {
        Id = 1,
        Name = "Efectivo USD",
        IsCash = true,
        Currency = "USD"
    };

    private static PaymentMethodDto Transfer() => new()
    {
        Id = 2,
        Name = "Transferencia",
        IsCash = false,
        RequiresReference = true,
        Currency = "Bs.S"
    };

    private static CreditPaymentDialogViewModel Create(
        Mock<ISalesService> sales,
        Mock<IDialogService> dialog,
        IEnumerable<CreditReceivableClientItemDto>? rows = null,
        decimal rate = 40m)
    {
        return new CreditPaymentDialogViewModel(
            sales.Object,
            dialog.Object,
            7,
            "Ana Pérez",
            rows ?? new[] { Row(1, 100m), Row(2, 50m, "Parcial") },
            new[] { Cash(), Transfer() },
            rate,
            "V-12345678");
    }

    [Fact]
    public void Open_DefaultsToLocalCurrencyWithZeroAmount()
    {
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>(), rate: 40m);

        Assert.Equal("Bs.S", vm.InputCurrencyLabel);
        Assert.False(vm.IsInputUsd);
        Assert.Equal(0m, vm.AmountUSD);
        Assert.Equal(0m, vm.AmountBsS);
        Assert.Contains(vm.AmountText, new[] { "0,00", "0.00" });
        Assert.Contains("≈", vm.LiveConversionDisplay);
        Assert.Contains("0", vm.LiveConversionDisplay);
        Assert.Contains("V-12345678", vm.CustomerContextDisplay);
    }

    [Fact]
    public void SelectingUsdMethod_SwitchesCaptureCurrencyAndLocalMethodReturnsToBsS()
    {
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>(), rate: 40m);
        vm.AmountText = "780.00";

        vm.SelectedMethod = vm.AvailableMethods.First(m => m.Id == 1);

        Assert.True(vm.IsInputUsd);
        Assert.Equal("USD", vm.InputCurrencyLabel);
        Assert.Equal(19.50m, vm.AmountUSD);

        vm.SelectedMethod = vm.AvailableMethods.First(m => m.Id == 2);

        Assert.False(vm.IsInputUsd);
        Assert.Equal("Bs.S", vm.InputCurrencyLabel);
        Assert.Equal(19.50m, vm.AmountUSD);
        Assert.Equal(780.00m, vm.AmountBsS);
    }

    [Theory]
    [InlineData("Tarjeta (Punto de Venta)", true, true)]
    [InlineData("Tarjeta (Punto de Venta)", false, false)]
    [InlineData("Transferencia / Pago Móvil", false, false)]
    [InlineData("Pago Movil", false, false)]
    [InlineData("Efectivo", true, true)]
    [InlineData("", true, true)]
    [InlineData("", false, false)]
    public void ReferencePolicy_RequiresReferenceOnlyWhenFlagIsSet(string name, bool requiresReferenceFlag, bool expected)
    {
        var method = new PaymentMethodDto { Name = name, RequiresReference = requiresReferenceFlag };

        Assert.Equal(expected, CreditPaymentReferencePolicy.RequiresReference(method));
    }

    [Fact]
    public void CardMethod_RequiresReference_WhenFlagIsSet()
    {
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>());
        var card = new PaymentMethodDto
        {
            Id = 3,
            Name = "Tarjeta (Punto de Venta)",
            RequiresReference = true,
            Currency = "Bs.S"
        };
        vm.AvailableMethods.Add(card);
        vm.AmountText = "2000.00";

        vm.SelectedMethod = card;

        Assert.False(vm.CanConfirm);
        Assert.Contains("obligatorio", vm.ReferencePlaceholder);
        Assert.Contains("referencia", vm.ValidationMessage);
        Assert.Contains("Tarjeta (Punto de Venta)", vm.ValidationMessage);

        vm.Reference = "12345";
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public void MethodNamedPagoMovil_WithFlagOff_DoesNotRequireReference()
    {
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>());
        var transfer = new PaymentMethodDto
        {
            Id = 4,
            Name = "Pago Móvil",
            RequiresReference = false,
            Currency = "Bs.S"
        };
        vm.AvailableMethods.Add(transfer);
        vm.AmountText = "2000.00";

        vm.SelectedMethod = transfer;

        Assert.True(vm.CanConfirm);
        Assert.Contains("opcional", vm.ReferencePlaceholder);
        Assert.Null(vm.ValidationMessage);
    }

    [Fact]
    public void NonUsdForeignMethod_KeepsTheLocalCaptureCurrency()
    {
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>());
        var foreign = new PaymentMethodDto
        {
            Id = 5,
            Name = "Zelle",
            RequiresReference = false,
            Currency = "EUR"
        };
        vm.AvailableMethods.Add(foreign);

        vm.SelectedMethod = foreign;

        Assert.False(vm.IsInputUsd);
        Assert.Equal("Bs.S", vm.InputCurrencyLabel);
    }

    [Fact]
    public void FullLocalPayment_LiquidatesWithoutRoundingResidue()
    {
        var rows = new[] { Row(1, 19.50m) };
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>(), rows, rate: 926.36m);
        vm.AmountText = "18064.02";

        Assert.Equal(19.50m, vm.AmountUSD);
        Assert.Equal(0m, vm.RemainingAfterUSD);
        Assert.True(vm.IsRemainingZero);
        Assert.Equal(vm.PendingLocalDisplay, vm.PaymentLocalDisplay);
    }

    [Fact]
    public async Task LocalOriginPayment_SendsExactLocalLegAndKeepsLocalDisplays()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog, rows: new[] { Row(1, 19.50m) }, rate: 938.41m);
        vm.SelectedMethod = vm.AvailableMethods.First(m => m.Id == 2);
        vm.Reference = "REF-550";
        vm.AmountText = "550.00";

        Assert.Equal(0.5861m, vm.AmountUSD);
        Assert.Equal(550.00m, vm.AmountBsS);
        Assert.Equal(17749.00m, vm.RemainingBsS);
        Assert.Equal(18.9139m, vm.RemainingAfterUSD);
        Assert.Contains(CurrencyDisplay.Number(550m), vm.PaymentLocalDisplay);
        Assert.Contains(CurrencyDisplay.Number(17749m), vm.RemainingLocalDisplay);
        Assert.DoesNotContain(CurrencyDisplay.Number(553.66m), vm.PaymentLocalDisplay);

        CreditPaymentRequestClientDto? request = null;
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreditPaymentRequestClientDto, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 58, CustomerId = 7, AmountUSD = 0.5861m, AmountBsS = 550m });

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(request);
        Assert.Equal(0.5861m, request!.AmountUSD);
        Assert.Equal(550.00m, request.AmountLocal);
        Assert.Null(request.CustomerCreditCurrency);
    }

    [Fact]
    public void AllocationMode_TogglesBothFlagsAndNotifiesTheInverseProperty()
    {
        var vm = Create(
            new Mock<ISalesService>(),
            new Mock<IDialogService>(),
            rows: new[] { Row(1, 100m) },
            rate: 40m);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.True(vm.IsFifoAllocation);
        Assert.False(vm.IsExplicitAllocation);

        vm.SelectExplicitModeCommand.Execute(null);
        Assert.False(vm.IsFifoAllocation);
        Assert.True(vm.IsExplicitAllocation);
        Assert.Contains(nameof(vm.IsFifoAllocation), changed);
        Assert.Contains(nameof(vm.IsExplicitAllocation), changed);

        changed.Clear();
        vm.SelectFifoModeCommand.Execute(null);
        Assert.True(vm.IsFifoAllocation);
        Assert.False(vm.IsExplicitAllocation);
        Assert.Contains(nameof(vm.IsFifoAllocation), changed);
        Assert.Contains(nameof(vm.IsExplicitAllocation), changed);
    }

    [Fact]
    public void CanConfirm_RequiresMethodReferenceAndExplicitInvoiceSelection()
    {
        var vm = Create(
            new Mock<ISalesService>(),
            new Mock<IDialogService>(),
            rows: new[] { Row(1, 100m) },
            rate: 40m);
        vm.AmountText = "4000.00";

        Assert.False(vm.CanConfirm);
        Assert.Contains("método de pago", vm.ValidationMessage);

        vm.SelectedMethod = vm.AvailableMethods.First(m => m.Id == 2);

        Assert.False(vm.CanConfirm);
        Assert.Contains("referencia", vm.ValidationMessage);

        vm.Reference = "REF-99";
        Assert.True(vm.CanConfirm);

        vm.SelectExplicitModeCommand.Execute(null);
        Assert.False(vm.CanConfirm);
        Assert.Contains("factura", vm.ValidationMessage);

        vm.OpenReceivables.First().IsSelected = true;
        Assert.True(vm.CanConfirm);
    }

    [Fact]
    public async Task Confirm_Fifo_BuildsRequestWithoutReceivableIds()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog);
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.AmountText = "120.00";
        CreditPaymentRequestClientDto? request = null;
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreditPaymentRequestClientDto, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 55, CustomerId = 7, AmountUSD = 120m, PaymentRate = 40m });

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(request);
        Assert.Equal(7, request!.CustomerId);
        Assert.Equal(120m, request.AmountUSD);
        Assert.Equal(1, request.PaymentMethodId);
        Assert.Null(request.ReceivableIds);
        Assert.False(string.IsNullOrWhiteSpace(request.IdempotencyKey));
        Assert.NotNull(vm.Result);
        dialog.Verify(d => d.CloseCurrentModal(vm.Result!), Times.Once);
    }

    [Fact]
    public async Task Confirm_Explicit_SendsSelectedInvoiceIdsInOrder()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog);
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.SelectExplicitModeCommand.Execute(null);
        vm.OpenReceivables.First(o => o.Receivable.ReceivableId == 2).IsSelected = true;
        vm.AmountText = "30.00";
        CreditPaymentRequestClientDto? request = null;
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreditPaymentRequestClientDto, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 56, CustomerId = 7, AmountUSD = 30m });

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(request);
        Assert.Equal(new List<int> { 2 }, request!.ReceivableIds);
    }

    [Fact]
    public async Task Confirm_ExplicitWithoutSelection_ShowsValidationAndDoesNotCallService()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog);
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.SelectExplicitModeCommand.Execute(null);
        vm.AmountText = "30.00";

        await vm.ConfirmCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowWarning("Abono CxC", It.Is<string>(m => m.Contains("factura"))), Times.Once);
        sales.Verify(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ReferencePolicy_RejectsReferencesShorterThanFiveDigits()
    {
        var vm = Create(new Mock<ISalesService>(), new Mock<IDialogService>());
        vm.SelectedMethod = vm.AvailableMethods.First(m => m.Id == 2);
        vm.AmountText = "800.00";

        vm.Reference = "1234";
        Assert.False(vm.CanConfirm);
        Assert.Contains("5", vm.ValidationMessage);
        Assert.False(vm.CanAddCurrentMethodLine);

        vm.Reference = "12345";
        Assert.True(vm.CanConfirm);
        Assert.Null(vm.ValidationMessage);
    }

    [Fact]
    public async Task Confirm_WithReferenceRequirement_BlocksUntilReferenceIsProvided()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog);
        vm.SelectedMethod = vm.AvailableMethods.First(m => m.Id == 2);
        vm.AmountText = "800.00";

        await vm.ConfirmCommand.ExecuteAsync(null);
        dialog.Verify(d => d.ShowWarning("Abono CxC", It.Is<string>(m => m.Contains("referencia"))), Times.Once);

        vm.Reference = "REF-99";
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 57, CustomerId = 7, AmountUSD = 20m });

        await vm.ConfirmCommand.ExecuteAsync(null);
        sales.Verify(s => s.RegisterCreditPaymentAsync(It.Is<CreditPaymentRequestClientDto>(r => r.ReferenceNumber == "REF-99"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Confirm_WhenExplicitAmountExceedsSelectedBalance_IsBlocked()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog);
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.SelectExplicitModeCommand.Execute(null);
        vm.OpenReceivables.First().IsSelected = true;
        vm.AmountText = "150.00";

        await vm.ConfirmCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowWarning("Abono CxC", It.Is<string>(m => m.Contains("saldo"))), Times.Once);
        sales.Verify(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Confirm_WhenServiceFails_ShowsErrorAndKeepsDialogOpen()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var vm = Create(sales, dialog);
        vm.SelectedMethod = vm.AvailableMethods.First();
        vm.AmountText = "10.00";
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("El abono excede el saldo pendiente."));

        await vm.ConfirmCommand.ExecuteAsync(null);

        dialog.Verify(d => d.ShowError("Abono CxC", It.Is<string>(m => m.Contains("excede"))), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object>()), Times.Never);
        Assert.Null(vm.Result);
    }

    [Fact]
    public async Task OpenOrderDetailCommand_LoadsSharedDrawerModelAndCloses()
    {
        var sales = new Mock<ISalesService>();
        var detail = new SaleHistoryDto
        {
            Id = 101,
            InvoiceNumber = 201,
            Date = DateTime.UtcNow,
            TotalUSD = 100m,
            TotalBsS = 4000m,
            AppliedRate = 40m,
            Items = new List<SaleItemHistoryDto>
            {
                new()
                {
                    ProductName = "Harina PAN",
                    Quantity = 2m,
                    UnitPrice = 1m,
                    UnitPriceBsS = 40m,
                    SubtotalBsS = 80m
                }
            }
        };
        sales.Setup(s => s.GetSaleHistoryDetailAsync(101, It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail);

        using var vm = Create(sales, new Mock<IDialogService>(), rows: new[] { Row(1, 100m) });
        var option = vm.OpenReceivables.First();

        await vm.OpenOrderDetailCommand.ExecuteAsync(option);

        Assert.True(vm.IsOrderDetailOpen);
        Assert.NotNull(vm.OrderDetailModel);
        Assert.Single(vm.OrderDetailModel!.Items);
        Assert.Equal("Harina PAN", vm.OrderDetailModel.Items[0].ProductName);
        sales.Verify(s => s.GetSaleHistoryDetailAsync(101, It.IsAny<CancellationToken>()), Times.Once);

        vm.CloseOrderDetailCommand.Execute(null);

        Assert.False(vm.IsOrderDetailOpen);
        Assert.Null(vm.OrderDetailModel);
    }
}
