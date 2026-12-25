using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.254: CxC WPF — deudores frecuentes, alta de deuda desde CxC, línea cobrable en el carrito
/// y presentación de deudas sin factura (origen/concepto).
/// </summary>
public class CreditDebtWpfTests
{
    [Fact]
    public async Task CreditReceivablesViewModel_LoadsFrequentDebtorsFromServer()
    {
        var sales = new Mock<ISalesService>();
        var payments = new Mock<IPaymentService>();
        var dialog = new Mock<IDialogService>();
        sales.Setup(s => s.GetCreditReceivablesAsync(It.IsAny<CreditReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditReceivablesClientDto
            {
                Items = new List<CreditReceivableClientItemDto>(),
                TodayRate = 50m,
                TotalCount = 0,
                FrequentDebtors = new List<CreditFrequentDebtorClientDto>
                {
                    new()
                    {
                        CustomerId = 7,
                        CustomerName = "Ana Pérez",
                        CustomerCedulaOrRif = "V-12345678",
                        OpenCount = 2,
                        TotalBalanceUSD = 50m,
                        TotalBalanceTodayBsS = 2500m,
                        HasOverdue = true
                    }
                }
            });
        sales.Setup(s => s.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesClientDto());
        sales.Setup(s => s.GetPaidReceivablePaymentsAsync(It.IsAny<PaidReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablePaymentsClientDto());

        using var vm = new CreditReceivablesViewModel(sales.Object, payments.Object, dialog.Object);

        Assert.False(vm.HasFrequentDebtors);
        await vm.EnsureLoadedAsync();

        Assert.True(vm.HasFrequentDebtors);
        var debtor = Assert.Single(vm.FrequentDebtors);
        Assert.Equal("Ana Pérez", debtor.CustomerName);
        Assert.Equal("AP", debtor.Initials);
        Assert.Contains("2 deudas", debtor.MetricDisplay);
        Assert.Contains("en mora", debtor.MetricDisplay);
        Assert.Contains("50", debtor.BalanceDisplay);
    }

    [Fact]
    public void CxcDebtItem_PresentationFallsBackToDeudaAndShowsConcept()
    {
        var row = new CreditReceivableClientItemDto
        {
            ReceivableId = 14,
            SaleId = 99,
            InvoiceNumber = null,
            Origin = "ManualDebt",
            Concept = "Préstamo personal"
        };

        Assert.True(row.IsCxCOnlyDebt);
        Assert.Equal("Deuda #14", row.InvoiceDisplay);
        Assert.Equal("CxC · Préstamo personal", row.DocumentSubtitle);

        var legacy = new CreditReceivableClientItemDto { ReceivableId = 15, SaleId = 88, Origin = "CreditSale" };
        Assert.False(legacy.IsCxCOnlyDebt);
        Assert.Equal("V88", legacy.InvoiceDisplay);
        Assert.Equal("Venta #88", legacy.DocumentSubtitle);
    }

    [Fact]
    public async Task NewCreditDebtDialog_ManualMode_SubmitsCustomerConceptAndAmountInSelectedCurrency()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var productService = new Mock<IProductService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        CreateCreditDebtRequestClientDto? captured = null;
        var expected = new CreateCreditDebtResultClientDto
        {
            ReceivableId = 21,
            CustomerId = 7,
            CustomerName = "Ana Pérez",
            BalanceUSD = 25m
        };
        sales.Setup(s => s.CreateCreditDebtAsync(It.IsAny<CreateCreditDebtRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreateCreditDebtRequestClientDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(expected);

        var vm = new NewCreditDebtDialogViewModel(
            sales.Object,
            dialog.Object,
            productService.Object,
            exchangeRateService: rate.Object);
        vm.CustomerId = 7;
        vm.CustomerName = "Ana Pérez";
        vm.CustomerCedulaOrRif = "V-12345678";
        vm.SelectManualModeCommand.Execute(null);
        vm.Concept = "  Préstamo personal ";
        vm.AmountText = "25";
        vm.ToggleAmountCurrencyCommand.Execute(null); // USD -> Bs.S convierte 25 × 50 = 1250

        Assert.Equal("Bs.S", vm.AmountCurrencyLabel);
        Assert.Equal("1250.00", vm.AmountText);
        vm.ToggleAmountCurrencyCommand.Execute(null); // vuelve a USD (1250 / 50 = 25)
        Assert.Equal("USD", vm.AmountCurrencyLabel);
        Assert.Equal("25.00", vm.AmountText);

        await vm.SubmitCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(7, captured!.CustomerId);
        Assert.Null(captured.NewCustomerName);
        Assert.Equal(50m, captured.ExchangeRate);
        Assert.Equal("Préstamo personal", captured.Concept);
        Assert.Equal(25m, captured.AmountUSD);
        Assert.Null(captured.AmountBsS);
        Assert.Empty(captured.Items);
        Assert.False(string.IsNullOrWhiteSpace(captured.IdempotencyKey));
        dialog.Verify(d => d.CloseCurrentModal(expected), Times.Once);
    }

    [Fact]
    public async Task NewCreditDebtDialog_ValidatesRequiredFieldsBeforeCallingService()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var productService = new Mock<IProductService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);

        var vm = new NewCreditDebtDialogViewModel(sales.Object, dialog.Object, productService.Object, exchangeRateService: rate.Object);

        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Contains("deudor", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        vm.CustomerId = 7;
        vm.CustomerName = "Ana";
        vm.SelectManualModeCommand.Execute(null);
        vm.AmountText = "10";
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Contains("concepto", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        vm.Concept = "Deuda";
        vm.AmountText = "0";
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Contains("mayor a cero", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        vm.IsProductMode = true;
        vm.Concept = "Productos";
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Contains("producto", vm.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        sales.Verify(s => s.CreateCreditDebtAsync(It.IsAny<CreateCreditDebtRequestClientDto>(), It.IsAny<CancellationToken>()), Times.Never);
        dialog.Verify(d => d.CloseCurrentModal(It.IsAny<object?>()), Times.Never);
    }

    [Fact]
    public async Task NewCreditDebtDialog_TypedName_ClearsSelectionAndSubmitsNewDebtorName()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var productService = new Mock<IProductService>();
        var rate = new Mock<IExchangeRateService>();
        rate.SetupGet(r => r.CurrentRate).Returns(50m);
        CreateCreditDebtRequestClientDto? captured = null;
        var expected = new CreateCreditDebtResultClientDto { ReceivableId = 22, CustomerName = "Pedro Nuevo", TotalOpenDebtUSD = 12m };
        sales.Setup(s => s.CreateCreditDebtAsync(It.IsAny<CreateCreditDebtRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreateCreditDebtRequestClientDto, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(expected);

        using var vm = new NewCreditDebtDialogViewModel(sales.Object, dialog.Object, productService.Object, exchangeRateService: rate.Object);
        var existing = new CustomerDto { Id = 7, Name = "Ana Pérez", CedulaOrRif = "V-12345678" };
        vm.SelectCustomerSuggestionCommand.Execute(existing);
        Assert.Equal(7, vm.CustomerId);
        Assert.Equal("Ana Pérez", vm.CustomerNameInput);
        Assert.True(vm.HasCustomer);

        vm.CustomerNameInput = "Pedro Nuevo";
        Assert.Null(vm.CustomerId);
        Assert.False(vm.HasCustomer);
        Assert.Contains("se creará uno nuevo", vm.NewCustomerHint, StringComparison.OrdinalIgnoreCase);

        vm.SelectManualModeCommand.Execute(null);
        vm.Concept = "Fiado";
        vm.AmountText = "12";
        await vm.SubmitCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(0, captured!.CustomerId);
        Assert.Equal("Pedro Nuevo", captured.NewCustomerName);
        Assert.Equal(12m, captured.AmountUSD);
        dialog.Verify(d => d.CloseCurrentModal(expected), Times.Once);
    }

    [Fact]
    public async Task AddReceivableLineDialog_PrefillsFullBalanceAndConfirmsPartialOrFullAmount()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var updatedSale = new SaleDto { Id = 33, TotalUSD = 10m };
        sales.Setup(s => s.AddReceivableCollectionItemAsync(33, 14, 10m, 50m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(updatedSale);

        var debt = new CreditReceivableClientItemDto
        {
            ReceivableId = 14,
            CustomerId = 7,
            CustomerName = "Ana Pérez",
            InvoiceNumber = null,
            Origin = "ManualDebt",
            Concept = "Deuda previa",
            OriginalUSD = 25m,
            BalanceUSD = 25m,
            Status = "Vigente",
            DueDateUtc = DateTime.UtcNow.AddDays(5)
        };
        var vm = new AddReceivableLineDialogViewModel(
            sales.Object, dialog.Object, saleId: 33, customerId: 7, customerName: "Ana Pérez", exchangeRate: 50m, new[] { debt });

        Assert.Same(debt, vm.SelectedReceivable);
        Assert.Equal("25", vm.AmountText);
        Assert.True(vm.CanSubmit);
        Assert.Contains("Deuda #14", vm.AmountHint + debt.InvoiceDisplay);
        Assert.Contains("completa", vm.AmountHint, StringComparison.OrdinalIgnoreCase);

        vm.AmountText = "10";
        Assert.True(vm.CanSubmit);
        Assert.Contains("Saldo restante", vm.AmountHint);

        vm.AmountText = "25.01";
        Assert.False(vm.CanSubmit);
        await vm.ConfirmCommand.ExecuteAsync(null);
        sales.Verify(s => s.AddReceivableCollectionItemAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("excede", vm.AmountHint, StringComparison.OrdinalIgnoreCase);

        vm.AmountText = "10";
        await vm.ConfirmCommand.ExecuteAsync(null);
        sales.Verify(s => s.AddReceivableCollectionItemAsync(33, 14, 10m, 50m, It.IsAny<CancellationToken>()), Times.Once);
        dialog.Verify(d => d.CloseCurrentModal(updatedSale), Times.Once);
    }

    [Fact]
    public void CartItemViewModel_ReceivableCollectionLine_HasFixedQuantityAndNoCashRounding()
    {
        var saleItem = new SaleItemDto
        {
            Id = 5,
            ProductId = 0,
            ProductName = "Abono Deuda #14 · Deuda previa",
            LineKind = "ReceivableCollection",
            ReceivableId = 14,
            Quantity = 1m,
            UnitPrice = 12.5m,
            UnitPriceBsS = 625m,
            IsCustomPrice = true
        };
        var vm = new CartItemViewModel(saleItem, () => { }, currentRate: 50m, isHistorical: false);

        Assert.True(vm.IsReceivableCollection);
        Assert.False(vm.IsProductLine);
        Assert.False(vm.CanDecrease);
        Assert.Equal(625m, vm.UnitPriceBsS);
        Assert.Equal(12.5m, vm.Subtotal);
        Assert.Equal(625m, vm.SubtotalBsS);

        vm.IncrementQuantity();
        vm.DecrementQuantity();
        vm.QuantityText = "9";
        Assert.Equal(1m, saleItem.Quantity);
        Assert.Equal("Abono Deuda #14 · Deuda previa", vm.DisplayProductName);
    }
}
