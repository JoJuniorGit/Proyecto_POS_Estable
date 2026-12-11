using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

public class SalesReturnWpfTests
{
    [Fact]
    public async Task RegisterReturnViewModel_EnforcesMandatoryNotesAndGeneralCustomerGuard_AndTriggersSupervisorAuth()
    {
        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.GetReturnableSaleAsync(15, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReturnableSaleDto
            {
                SaleId = 15,
                InvoiceNumber = 105,
                CustomerId = 1,
                CustomerName = "CLIENTE GENERAL",
                CustomerCedula = "V-00000000",
                IsGeneralCustomer = true,
                OriginalExchangeRate = 50m,
                IsDual = true,
                IsWithinReturnWindow = true,
                IsEligible = true,
                Items =
                {
                    new ReturnableSaleItemDto
                    {
                        OriginalOrderItemId = 901,
                        ProductId = 50,
                        ProductName = "Café Premium 500g",
                        OriginalQuantity = 3m,
                        DeliveredQuantity = 3m,
                        AvailableDeliveredQuantity = 3m,
                        TotalAvailableToReturnQuantity = 3m,
                        OriginalUnitPriceBsS = 500m,
                        OriginalUnitPriceUsd = 10m
                    }
                }
            });

        returns.Setup(r => r.PreviewReturnAsync(15, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto
            {
                OriginalSaleId = 15,
                TotalReturnedBsS = 500m,
                TotalReturnedUsd = 10m,
                AvailableCreditBsS = 500m,
                AvailableCreditUsd = 10m,
                TotalGoodConditionUnits = 0m,
                TotalDamagedMermaUnits = 1m
            });

        CreateSalesReturnRequest? initialRequest = null;
        CreateSalesReturnRequest? capturedRequest = null;
        returns.Setup(r => r.ExecuteReturnAsync(
                15,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, req, _, _, _) => initialRequest = req)
            .ThrowsAsync(new SalesReturnAuthorizationException("Supervisor required", 15, (int)SalesReturnResolutionType.StoreCredit, 500m, 42));

        returns.Setup(r => r.ExecuteReturnAsync(
                15,
                It.IsAny<CreateSalesReturnRequest>(),
                "SUPERVISOR-TOKEN",
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>((_, req, _, _, _) => capturedRequest = req)
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 300,
                ReturnNumber = "DEV-00001",
                OriginalOrderId = 15,
                OriginalInvoiceNumber = 105,
                CustomerId = 42,
                CustomerName = "María Rojas",
                ResolutionType = SalesReturnResolutionType.StoreCredit,
                TotalReturnedBsS = 500m,
                CreditNoteGeneratedBsS = 500m,
                CreatedByUserId = 3,
                AuthorizedByUserId = 1
            });

        var dialogs = new Mock<IDialogService>();
        dialogs.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(new CustomerDto { Id = 42, Name = "María Rojas", CedulaOrRif = "V-18123456", IsDefault = false });

        SalesReturnAuthorizationRequestContext? authCtx = null;
        dialogs.Setup(d => d.ShowAuthorizationWaitAsync(It.IsAny<IAuthorizationRequestContext>(), It.IsAny<Func<string, Task>>()))
            .Callback<IAuthorizationRequestContext, Func<string, Task>>((ctx, _) => authCtx = ctx as SalesReturnAuthorizationRequestContext)
            .Returns<IAuthorizationRequestContext, Func<string, Task>>(async (_, retry) =>
            {
                await retry("SUPERVISOR-TOKEN");
                return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
            });

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 3, Role = UserRole.Cashier, Name = "caja1" });

        using var vm = new RegisterReturnViewModel(15, returns.Object, dialogs.Object, session);
        await vm.InitializeAsync();

        var line = vm.Lines.Single();
        line.DamagedMermaQtyText = "1";

        // Merma exige observación obligatoria
        Assert.True(vm.RequiresMandatoryNotes);
        Assert.False(vm.CanConfirm);

        vm.Notes = "Empaque roto en traslado";
        // CLIENTE GENERAL bloqueado para StoreCredit
        Assert.True(vm.NeedsRegisteredCustomerForStoreCredit);
        Assert.False(vm.CanConfirm);

        await vm.PickReassignCustomerCommand.ExecuteAsync(null);
        Assert.False(vm.NeedsRegisteredCustomerForStoreCredit);
        Assert.True(vm.CanConfirm);

        bool closed = false;
        vm.RequestClose += (_, ok) => closed = ok;
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(authCtx);
        Assert.Equal(15, authCtx!.SaleId);
        Assert.Equal(42, capturedRequest!.ReassignCustomerId);
        Assert.False(string.IsNullOrWhiteSpace(initialRequest!.IdempotencyKey));
        Assert.Equal(initialRequest.IdempotencyKey, capturedRequest.IdempotencyKey);
        Assert.NotNull(vm.DialogResult?.CompletedReturn);
        Assert.Equal("DEV-00001", vm.DialogResult!.CompletedReturn!.ReturnNumber);
        Assert.True(closed);
    }

    [Fact]
    public async Task CheckoutViewModel_ExchangeMode_HandlesExactHigherAndGeneralSurplusRules()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto { TotalBsS = 500m, RemainingBalanceBsS = 500m, RemainingBalanceUSD = 10m, IsFullyPaid = false });
        sales.Setup(s => s.UpdateSaleCustomerAsync(77, 42))
            .ReturnsAsync(new Core.DTOs.SaleDto { Id = 77, CustomerId = 42, CustomerName = "María Rojas" });

        var returns = new Mock<ISalesReturnClientService>();
        CreateSalesReturnRequest? captured = null;
        returns.Setup(r => r.ExecuteReturnAsync(
                10,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>((_, req, _, _, _) => captured = req)
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 900,
                ReturnNumber = "DEV-00090",
                ExchangeOrderId = 77,
                ExchangeInvoiceNumber = 120,
                CreditNoteGeneratedBsS = 300m
            });

        var dialogs = new Mock<IDialogService>();
        dialogs.Setup(d => d.ShowCustomerPickerAsync(It.IsAny<int?>()))
            .ReturnsAsync(new CustomerDto { Id = 42, Name = "María Rojas", CedulaOrRif = "V-18123456", IsDefault = false });

        // Excedente Bs.S 300 (carrito 500 vs crédito devolución 800) con CLIENTE GENERAL => bloqueado hasta asignar cliente
        var newSale = new Core.DTOs.SaleDto
        {
            Id = 77,
            TotalUSD = 10m,
            TotalBsS = 500m,
            CustomerId = 1,
            CustomerName = "CLIENTE GENERAL",
            Items = new List<Core.DTOs.SaleItemDto>
            {
                new() { Id = 5, ProductId = 99, ProductName = "Nuevo Item", Quantity = 1m, UnitPrice = 10m, UnitPriceBsS = 500m }
            }
        };

        var exchangeCtx = new PendingExchangeContext
        {
            OriginalSaleId = 10,
            OriginalInvoiceNumber = 50,
            CustomerId = 1,
            CustomerName = "CLIENTE GENERAL",
            IsGeneralCustomer = true,
            ReasonCategory = SalesReturnReasonCategory.ProductExchange,
            ReturnItems = new List<SalesReturnLineRequest> { new() { OriginalOrderItemId = 200, GoodConditionQty = 1m } },
            AvailableCreditBsS = 800m,
            OriginalExchangeRate = 50m,
            TotalReturnedBsS = 800m
        };

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });

        using var vm = new CheckoutViewModel(
            newSale,
            new ObservableCollection<PaymentMethodDto>(),
            sales.Object,
            currentExchangeRate: 50m,
            userSession: session,
            dialogService: dialogs.Object,
            exchangeContext: exchangeCtx,
            salesReturnService: returns.Object);

        await (vm.PendingPreview ?? Task.CompletedTask);

        Assert.True(vm.IsExchangeMode);
        Assert.Equal(300m, vm.ExchangeSurplusToWalletLocal);
        Assert.True(vm.ExchangeSurplusBlockedByGeneralCustomer);
        Assert.False(vm.CanFinalize);

        await vm.SelectCreditCustomerCommand.ExecuteAsync(null);
        Assert.False(vm.ExchangeSurplusBlockedByGeneralCustomer);
        Assert.True(vm.CanFinalize);

        await vm.FinalizeSaleCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(SalesReturnResolutionType.MerchandiseExchange, captured!.ResolutionType);
        Assert.False(string.IsNullOrWhiteSpace(captured.IdempotencyKey));
        Assert.Equal(42, captured.ReassignCustomerId);
        Assert.Single(captured.ExchangeOrder!.Items);
        Assert.Empty(captured.ExchangeOrder.Payments);
        Assert.Equal("DEV-00090", vm.ExchangeResult?.ReturnNumber);
    }

    [Fact]
    public async Task SettingsAndReceiptViewModels_LoadAndDownloadCorrectly()
    {
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetAllMethodsAsync()).ReturnsAsync(Array.Empty<PaymentMethodDto>());
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.GetCurrencyFormatAsync()).ReturnsAsync("Venezuelan");
        settings.Setup(s => s.GetTimeZoneAsync()).ReturnsAsync("America/Caracas");
        settings.Setup(s => s.GetAllowNegativeStockAsync()).ReturnsAsync(false);
        settings.Setup(s => s.GetPricingPoliciesAsync()).ReturnsAsync(new PricingPoliciesDto());
        settings.Setup(s => s.GetCashAdvanceCommissionAsync()).ReturnsAsync(new CashAdvanceCommissionSettingsDto());
        settings.Setup(s => s.GetAdvanceExpirationDaysAsync()).ReturnsAsync(0);
        settings.Setup(s => s.GetReturnWindowDaysAsync()).ReturnsAsync(7);
        settings.Setup(s => s.SetReturnWindowDaysAsync(14)).ReturnsAsync(14);

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });
        var dialogs = new Mock<IDialogService>();

        using var settingsVm = new SettingsViewModel(payments.Object, settings.Object, session, dialogs.Object);
        await settingsVm.EnsureLoadedAsync();
        Assert.Equal(7, settingsVm.ReturnWindowDays);

        settingsVm.ReturnWindowDaysText = "14";
        await settingsVm.SaveReturnWindowDaysCommand.ExecuteAsync(null);
        Assert.Equal(14, settingsVm.ReturnWindowDays);

        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.DownloadReturnReceiptPdfAsync(55, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 1, 2, 3 });

        byte[]? openedBytes = null;
        string? openedName = null;
        var ticketVm = new ReturnReceiptViewModel(
            new SalesReturnTicketDto
            {
                ReturnId = 55,
                ReturnNumber = "DEV-00055",
                OriginalOrderId = 12,
                OriginalInvoiceNumber = 100,
                CustomerName = "Ana",
                CustomerCedula = "V-12345678",
                CashierName = "Admin",
                ReasonLabel = "Producto defectuoso",
                ResolutionLabel = "Nota de Crédito",
                TotalReturnedBsS = 500m,
                CreditNoteGeneratedBsS = 500m,
                CreditLotReceiptNumber = "NC-DEV-00055",
                Items = { new SalesReturnTicketItemDto { ProductName = "Harina", GoodConditionQty = 1m, LineTotalBsS = 500m } }
            },
            returns.Object,
            dialogs.Object,
            (bytes, name) =>
            {
                openedBytes = bytes;
                openedName = name;
                return Task.CompletedTask;
            });

        Assert.Contains("DEV-00055", ticketVm.ThermalPreviewText);
        Assert.Contains("Cero reembolso en efectivo", ticketVm.ThermalPreviewText);
        await ticketVm.OpenPdfCommand.ExecuteAsync(null);
        Assert.Equal("Devolucion_DEV-00055.pdf", openedName);
        Assert.Equal(3, openedBytes!.Length);
    }

    [Fact]
    public void ReturnReasonChoice_ToString_ReturnsLabel()
    {
        var choice = new ReturnReasonChoice(SalesReturnReasonCategory.DefectiveOrDamaged, "Producto defectuoso o dañado");

        Assert.Equal("Producto defectuoso o dañado", choice.ToString());
    }

    [Fact]
    public void ReturnResolutionChoice_ToString_ReturnsLabel()
    {
        var choice = new ReturnResolutionChoice(
            SalesReturnResolutionType.StoreCredit,
            "Acreditar a Saldo a Favor (Bs.S)",
            "Se abona al Bolsillo Bs.S del cliente tras liquidar cualquier deuda abierta en CxC.");

        Assert.Equal("Acreditar a Saldo a Favor (Bs.S)", choice.ToString());
    }

    [Fact]
    public async Task RegisterReturnViewModel_CustomerBadgeDisplay_ComposesCustomerIdentity()
    {
        var returns = ReturnableService(new ReturnableSaleDto
        {
            SaleId = 15,
            CustomerName = "María Rodríguez",
            CustomerCedula = "V-12.345.678",
            OriginalExchangeRate = 50m,
            IsEligible = true
        });
        using var vm = new RegisterReturnViewModel(15, returns.Object, new Mock<IDialogService>().Object);

        await vm.InitializeAsync();

        Assert.Equal("María Rodríguez · V-12.345.678", vm.CustomerBadgeDisplay);
    }

    [Fact]
    public async Task RegisterReturnViewModel_CustomerBadgeDisplay_HidesWhenCustomerDataIsEmpty()
    {
        var returns = ReturnableService(new ReturnableSaleDto
        {
            SaleId = 15,
            CustomerName = string.Empty,
            CustomerCedula = string.Empty,
            OriginalExchangeRate = 50m,
            IsEligible = true
        });
        using var vm = new RegisterReturnViewModel(15, returns.Object, new Mock<IDialogService>().Object);

        await vm.InitializeAsync();

        Assert.Equal(string.Empty, vm.CustomerBadgeDisplay);
    }

    [Fact]
    public async Task RegisterReturnViewModel_EmptySelection_UsesConciseFooterGuidance()
    {
        var returns = ReturnableService(new ReturnableSaleDto
        {
            SaleId = 15,
            CustomerName = "María Rodríguez",
            CustomerCedula = "V-12.345.678",
            OriginalExchangeRate = 50m,
            IsEligible = true
        });
        using var vm = new RegisterReturnViewModel(15, returns.Object, new Mock<IDialogService>().Object);

        await vm.InitializeAsync();

        Assert.Equal("Indique al menos 1 artículo para devolver.", vm.ValidationMessage);
    }

    [Fact]
    public void ReturnLineEntryViewModel_UnitProduct_TruncatesFractionalInputToWholeUnits()
    {
        var line = new ReturnLineEntryViewModel(
            new ReturnableSaleItemDto
            {
                OriginalOrderItemId = 1,
                ProductId = 1,
                ProductName = "Harina PAN 1kg",
                IsFractional = false,
                AvailableDeliveredQuantity = 5m,
                TotalAvailableToReturnQuantity = 5m,
                OriginalUnitPriceBsS = 75m
            },
            () => { });

        line.GoodConditionQtyText = "1,5";

        // Backend rechaza fracciones para productos por unidad; el cliente nunca debe enviarlas.
        Assert.Equal(1m, line.GoodConditionQty);
    }

    [Fact]
    public void ReturnLineEntryViewModel_FractionalProduct_AcceptsDecimalInput()
    {
        var line = new ReturnLineEntryViewModel(
            new ReturnableSaleItemDto
            {
                OriginalOrderItemId = 1,
                ProductId = 1,
                ProductName = "Queso al peso",
                IsFractional = true,
                AvailableDeliveredQuantity = 5m,
                TotalAvailableToReturnQuantity = 5m,
                OriginalUnitPriceBsS = 75m
            },
            () => { });

        line.GoodConditionQtyText = "1,5";

        Assert.Equal(1.5m, line.GoodConditionQty);
    }

    private static Mock<ISalesReturnClientService> ReturnableService(ReturnableSaleDto sale)
    {
        var returns = new Mock<ISalesReturnClientService>();
        returns.Setup(r => r.GetReturnableSaleAsync(15, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sale);
        return returns;
    }
}
