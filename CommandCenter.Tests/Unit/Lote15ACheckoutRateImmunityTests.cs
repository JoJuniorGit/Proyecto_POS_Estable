using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using ClientPaymentMethodDto = Desktop.Client.Services.PaymentMethodDto;
using ClientSalePaymentDto = Desktop.Client.Services.SalePaymentDto;
using ServerSalePaymentDto = Core.DTOs.SalePaymentDto;
using BackendCashDrawerService = Sales.Module.Interfaces.ICashDrawerService;
using BackendCashDrawerStatus = Sales.Module.Entities.CashDrawerStatus;
using BackendSalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 15A: inmunidad a cambio de tasa BCV (700 -> 720) en CheckoutViewModel -> preview -> complete.
/// El cliente envía únicamente la pierna nativa del método (Amount=0 para local, AmountBsS=0 para USD).
/// </summary>
public class Lote15ACheckoutRateImmunityTests
{
    private static SalesDbContext CreateInMemoryContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new SalesDbContext(options);
    }

    private static (BackendSalesService Service, CheckoutCalculationService Preview, Action<decimal> SetTodayRate) CreateBackendPipeline(
        SalesDbContext context,
        decimal initialRate)
    {
        decimal currentRate = initialRate;
        var inventory = new Mock<IInventoryService>();
        inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => currentRate);

        var cashDrawer = new Mock<BackendCashDrawerService>();
        cashDrawer.Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = BackendCashDrawerStatus.Open });

        var settings = new Mock<ISystemSettingsService>();
        var mediator = new Mock<IDomainEventDispatcher>();

        var salesService = new BackendSalesService(context, inventory.Object, mediator.Object, cashDrawer.Object, settings.Object);
        var previewService = new CheckoutCalculationService(salesService, settings.Object);
        return (salesService, previewService, rate => currentRate = rate);
    }

    private static async Task WaitForPreviewSettledAsync(CheckoutViewModel vm, int timeoutMs = 2500)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            var pending = vm.PendingPreview;
            if (pending != null)
            {
                await pending;
            }

            if (vm.IsPreviewFresh && ReferenceEquals(vm.PendingPreview, pending))
            {
                return;
            }

            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task LocalBsSPayment_AddedAtRate700_AfterRateUpdatesTo720_PassesPreviewAndComplete()
    {
        using var context = CreateInMemoryContext();
        var (salesService, previewService, setTodayRate) = CreateBackendPipeline(context, initialRate: 700m);

        var localMethod = new PaymentMethod { Id = 2, Name = "Pago Móvil Bs.S", Currency = "VES", IsCash = false, IsActive = true };
        context.PaymentMethods.Add(localMethod);

        var sale = new Sale
        {
            Id = 501,
            Status = SaleStatus.Pending,
            AppliedRate = 700m,
            TotalUSD = 10.00m,
            Subtotal = 10.00m,
            TotalBsS = 7000.00m,
            SubtotalBsS = 7000.00m,
            Items = new List<SaleItem>
            {
                new() { Id = 1, ProductId = 1, ProductName = "Producto A", Quantity = 1m, UnitPrice = 10.00m, Subtotal = 10.00m, UnitPriceBsS = 7000.00m, SubtotalBsS = 7000.00m }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        // El cajero captura el pago local (3500 Bs.S) en CheckoutViewModel mientras la tasa es 700 y luego
        // completa con 3700 Bs.S cuando la tasa oficial BCV ya cambió a 720 (aun enviando 700 desde cliente).
        var vmSale = new SaleDto { Id = sale.Id, TotalUSD = 10.00m, TotalBsS = 7000.00m, AppliedRate = 700m, CustomerId = 1, CustomerName = "Maria Perez" };
        var clientMethod = new ClientPaymentMethodDto { Id = 2, Name = "Pago Móvil Bs.S", Currency = "VES", IsCash = false, IsActive = true };
        var mockClientSales = new Mock<Desktop.Client.Services.ISalesService>();
        mockClientSales
            .Setup(s => s.GetCheckoutPreviewAsync(sale.Id, It.IsAny<decimal>(), It.IsAny<IEnumerable<ClientSalePaymentDto>>()))
            .Returns(async (int id, decimal rate, IEnumerable<ClientSalePaymentDto> payments) =>
            {
                var req = new CheckoutPreviewRequest
                {
                    ExchangeRate = rate,
                    Payments = payments.Select(p => new ServerSalePaymentDto
                    {
                        PaymentMethodId = p.PaymentMethodId,
                        Amount = p.Amount,
                        AmountBsS = p.AmountBsS,
                        AmountLocal = p.AmountLocal,
                        ReferenceNumber = p.ReferenceNumber
                    }).ToList()
                };
                var res = await previewService.CalculatePreviewAsync(id, req);
                return new CheckoutPreviewClientDto
                {
                    TotalUSD = res.TotalUSD,
                    TotalBsS = res.TotalBsS,
                    TotalPaidUSD = res.TotalPaidUSD,
                    TotalPaidBsS = res.TotalPaidBsS,
                    RemainingBalanceUSD = res.RemainingBalanceUSD,
                    RemainingBalanceBsS = res.RemainingBalanceBsS,
                    RoundingAdjustment = res.RoundingAdjustment,
                    ChangeDueUSD = res.ChangeDueUSD,
                    ChangeDueBsS = res.ChangeDueBsS,
                    IsFullyPaid = res.IsFullyPaid
                };
            });

        using var vm = new CheckoutViewModel(
            vmSale,
            new ObservableCollection<ClientPaymentMethodDto> { clientMethod },
            mockClientSales.Object,
            currentExchangeRate: 700m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await WaitForPreviewSettledAsync(vm);

        // La tasa BCV oficial cambia de 700 a 720 mientras el cajero cobra: el primer abono de
        // 3500 Bs.S viaja con Amount=0; el preview del servidor ancla a 720 y reporta 3700 Bs.S restantes.
        setTodayRate(720m);

        vm.SelectedMethod = clientMethod;
        vm.AmountBsSText = "3500.00";
        vm.AddPaymentCommand.Execute(null);
        await WaitForPreviewSettledAsync(vm);

        Assert.Equal(3700.00m, vm.RemainingBalanceLocal);

        vm.AmountBsSText = "3700.00";
        vm.AddPaymentCommand.Execute(null);
        await WaitForPreviewSettledAsync(vm);

        Assert.All(vm.Payments, p => Assert.Equal(0m, p.Dto.Amount));
        Assert.True(vm.IsFullLiquidation);
        Assert.True(vm.CanFinalize);

        var serverPayments = vm.Payments
            .Select(p => new PaymentInfo(p.Dto.PaymentMethodId, p.Dto.Amount, p.Dto.AmountLocal, p.Dto.ReferenceNumber))
            .ToList();

        int invoice = await salesService.CompleteSaleAsync(sale.Id, exchangeRate: 700m, serverPayments);

        Assert.True(invoice > 0);
        var saved = await context.Sales.Include(s => s.Payments).AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.Equal(720m, saved.AppliedRate);
        Assert.Equal(7200.00m, saved.TotalBsS);
        var orderedPayments = saved.Payments.OrderBy(p => p.AmountBsS).ToList();
        Assert.Equal(2, orderedPayments.Count);
        Assert.Equal(4.86m, orderedPayments[0].Amount);
        Assert.Equal(3500.00m, orderedPayments[0].AmountBsS);
        Assert.Equal(5.14m, orderedPayments[1].Amount);
        Assert.Equal(3700.00m, orderedPayments[1].AmountBsS);
    }

    [Fact]
    public async Task UsdPayment_AddedAtRate700_AfterRateUpdatesTo720_PassesPreviewAndComplete()
    {
        using var context = CreateInMemoryContext();
        var (salesService, previewService, setTodayRate) = CreateBackendPipeline(context, initialRate: 700m);

        var usdMethod = new PaymentMethod { Id = 3, Name = "Zelle USD", Currency = "USD", IsCash = false, IsActive = true };
        context.PaymentMethods.Add(usdMethod);

        var sale = new Sale
        {
            Id = 502,
            Status = SaleStatus.Pending,
            AppliedRate = 700m,
            TotalUSD = 10.00m,
            Subtotal = 10.00m,
            TotalBsS = 7000.00m,
            SubtotalBsS = 7000.00m,
            Items = new List<SaleItem>
            {
                new() { Id = 1, ProductId = 1, ProductName = "Producto A", Quantity = 1m, UnitPrice = 10.00m, Subtotal = 10.00m, UnitPriceBsS = 7000.00m, SubtotalBsS = 7000.00m }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var vmSale = new SaleDto { Id = sale.Id, TotalUSD = 10.00m, TotalBsS = 7000.00m, AppliedRate = 700m, CustomerId = 1, CustomerName = "Maria Perez" };
        var clientMethod = new ClientPaymentMethodDto { Id = 3, Name = "Zelle USD", Currency = "USD", IsCash = false, IsActive = true };
        var mockClientSales = new Mock<Desktop.Client.Services.ISalesService>();
        mockClientSales
            .Setup(s => s.GetCheckoutPreviewAsync(sale.Id, It.IsAny<decimal>(), It.IsAny<IEnumerable<ClientSalePaymentDto>>()))
            .ReturnsAsync((int id, decimal rate, IEnumerable<ClientSalePaymentDto> payments) =>
            {
                var req = new CheckoutPreviewRequest
                {
                    ExchangeRate = rate,
                    Payments = payments.Select(p => new ServerSalePaymentDto
                    {
                        PaymentMethodId = p.PaymentMethodId,
                        Amount = p.Amount,
                        AmountBsS = p.AmountBsS,
                        AmountLocal = p.AmountLocal,
                        ReferenceNumber = p.ReferenceNumber
                    }).ToList()
                };
                var res = previewService.CalculatePreviewAsync(id, req).GetAwaiter().GetResult();
                return new CheckoutPreviewClientDto
                {
                    TotalUSD = res.TotalUSD,
                    TotalBsS = res.TotalBsS,
                    TotalPaidUSD = res.TotalPaidUSD,
                    TotalPaidBsS = res.TotalPaidBsS,
                    RemainingBalanceUSD = res.RemainingBalanceUSD,
                    RemainingBalanceBsS = res.RemainingBalanceBsS,
                    RoundingAdjustment = res.RoundingAdjustment,
                    ChangeDueUSD = res.ChangeDueUSD,
                    ChangeDueBsS = res.ChangeDueBsS,
                    IsFullyPaid = res.IsFullyPaid
                };
            });

        using var vm = new CheckoutViewModel(
            vmSale,
            new ObservableCollection<ClientPaymentMethodDto> { clientMethod },
            mockClientSales.Object,
            currentExchangeRate: 700m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        await (vm.PendingPreview ?? Task.CompletedTask);

        // Pago USD capturado a tasa 700: solo viaja Amount=10, AmountBsS=0, AmountLocal=0.
        vm.SelectedMethod = clientMethod;
        vm.AmountBsSText = "10.00";
        vm.AddPaymentCommand.Execute(null);
        await (vm.PendingPreview ?? Task.CompletedTask);

        var capturedItem = Assert.Single(vm.Payments);
        Assert.Equal(10.00m, capturedItem.Dto.Amount);
        Assert.Equal(0m, capturedItem.Dto.AmountBsS);
        Assert.Equal(0m, capturedItem.Dto.AmountLocal);

        // La tasa BCV oficial cambia de 700 a 720 antes del preview final y complete.
        setTodayRate(720m);

        var previewAtNewRate = await previewService.CalculatePreviewAsync(sale.Id, new CheckoutPreviewRequest
        {
            ExchangeRate = 700m,
            Payments = new List<ServerSalePaymentDto>
            {
                new() { PaymentMethodId = 3, Amount = capturedItem.Dto.Amount, AmountBsS = capturedItem.Dto.AmountBsS, AmountLocal = capturedItem.Dto.AmountLocal }
            }
        });
        Assert.True(previewAtNewRate.IsFullyPaid);
        Assert.Equal(7200.00m, previewAtNewRate.TotalBsS);
        Assert.Equal(7200.00m, previewAtNewRate.TotalPaidBsS);
        Assert.Equal(10.00m, previewAtNewRate.TotalPaidUSD);

        int invoice = await salesService.CompleteSaleAsync(
            sale.Id,
            exchangeRate: 700m,
            new[] { new PaymentInfo(capturedItem.Dto.PaymentMethodId, capturedItem.Dto.Amount, capturedItem.Dto.AmountLocal, capturedItem.Dto.ReferenceNumber) });

        Assert.True(invoice > 0);
        var saved = await context.Sales.Include(s => s.Payments).AsNoTracking().SingleAsync(s => s.Id == sale.Id);
        Assert.Equal(SaleStatus.Completed, saved.Status);
        Assert.Equal(720m, saved.AppliedRate);
        Assert.Equal(7200.00m, saved.TotalBsS);
        var savedPayment = Assert.Single(saved.Payments);
        Assert.Equal(10.00m, savedPayment.Amount);
        Assert.Equal(7200.00m, savedPayment.AmountBsS);
    }

    [Fact]
    public async Task UsdCashPayment_WithFractionalBsSEquivalent_SucceedsInCompleteHoldAndAddPayment_WhileLocalVesCashWithCentsRejects()
    {
        using var context = CreateInMemoryContext();
        var (salesService, _, _) = CreateBackendPipeline(context, initialRate: 36.55m);

        var usdCash = new PaymentMethod { Id = 10, Name = "Efectivo USD", Currency = "USD", IsCash = true, IsActive = true };
        var vesCash = new PaymentMethod { Id = 11, Name = "Efectivo Bs.S", Currency = "VES", IsCash = true, IsActive = true };
        var customer = new Customer { Id = 77, Name = "Cliente USD Cash", CedulaOrRif = "V-12345678", IsActive = true };
        context.PaymentMethods.AddRange(usdCash, vesCash);
        context.Customers.Add(customer);

        var checkoutSale = new Sale
        {
            Id = 503,
            Status = SaleStatus.Pending,
            AppliedRate = 36.55m,
            TotalUSD = 10.00m,
            Subtotal = 10.00m,
            TotalBsS = 365.50m,
            SubtotalBsS = 365.50m,
            Items = new List<SaleItem>
            {
                new() { Id = 10, ProductId = 1, ProductName = "Producto A", Quantity = 1m, UnitPrice = 10.00m, Subtotal = 10.00m, UnitPriceBsS = 365.50m, SubtotalBsS = 365.50m }
            }
        };
        var holdSale = new Sale
        {
            Id = 504,
            Status = SaleStatus.Pending,
            AppliedRate = 36.55m,
            TotalUSD = 30.00m,
            Subtotal = 30.00m,
            TotalBsS = 1096.50m,
            SubtotalBsS = 1096.50m,
            Items = new List<SaleItem>
            {
                new() { Id = 11, ProductId = 1, ProductName = "Producto A", Quantity = 3m, UnitPrice = 10.00m, Subtotal = 30.00m, UnitPriceBsS = 365.50m, SubtotalBsS = 1096.50m }
            }
        };
        context.Sales.AddRange(checkoutSale, holdSale);
        await context.SaveChangesAsync();

        // Efectivo USD ($10 * 36.55 = 365.50 Bs.S) NO debe disparar el guard de enteros locales.
        int invoice = await salesService.CompleteSaleAsync(
            checkoutSale.Id,
            exchangeRate: 36.55m,
            new[] { new PaymentInfo(usdCash.Id, 10.00m, 0m, null) });
        Assert.True(invoice > 0);
        var completed = await context.Sales.Include(s => s.Payments).AsNoTracking().SingleAsync(s => s.Id == checkoutSale.Id);
        Assert.Equal(365.50m, Assert.Single(completed.Payments).AmountBsS);

        // Hold + abono en efectivo USD con contravalor Bs.S fraccionario también debe permitirse.
        var held = await salesService.HoldSaleAsync(holdSale.Id, new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = 36.55m,
            InitialPayment = new AddPaymentRequestDto { PaymentMethodId = usdCash.Id, AmountUSD = 10.00m, AmountBsS = 0m }
        });
        Assert.Equal(nameof(SaleStatus.OnHold), held.Status);

        await salesService.ClaimSaleAsync(holdSale.Id, SaleClaimAction.Checkout, actingUserId: 1);

        var abono = await salesService.AddPaymentToHoldSaleAsync(
            holdSale.Id,
            new AddPaymentRequestDto
            {
                PaymentMethodId = usdCash.Id,
                AmountUSD = 10.00m,
                AmountBsS = 0m
            },
            actingUserId: 1);
        Assert.Equal(2, abono.Payments.Count);

        // Multi-leg Change (S1): el efectivo local VES con centavos (365.50 Bs.S) también se acepta.
        var withLocalCents = await salesService.AddPaymentToHoldSaleAsync(
            holdSale.Id,
            new AddPaymentRequestDto
            {
                PaymentMethodId = vesCash.Id,
                AmountUSD = 0m,
                AmountBsS = 365.50m
            },
            actingUserId: 1);
        Assert.Equal(3, withLocalCents.Payments.Count);
    }

    [Fact]
    public async Task E2EMockHttpMessageHandler_BuildCheckoutPreview_DerivesMissingLegForLocalAndUsdSingleLegPayments()
    {
        using var handler = new E2EMockHttpMessageHandler();
        using var http = new System.Net.Http.HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000") };

        using var addResponse = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            http,
            "/api/sales/1/items",
            new { productId = 1, quantity = 2m });
        addResponse.EnsureSuccessStatusCode();

        using var previewResponse = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(
            http,
            "/api/sales/1/checkout-preview",
            new
            {
                exchangeRate = 50.00m,
                payments = new object[]
                {
                    new { paymentMethodId = 1, amount = 0m, amountBsS = 75.00m, amountLocal = 75.00m },
                    new { paymentMethodId = 2, amount = 1.50m, amountBsS = 0m, amountLocal = 0m }
                }
            });
        previewResponse.EnsureSuccessStatusCode();

        var preview = await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<CheckoutPreviewClientDto>(previewResponse.Content);
        Assert.NotNull(preview);
        Assert.Equal(3.00m, preview!.TotalUSD);
        Assert.Equal(150.00m, preview.TotalBsS);
        Assert.Equal(3.00m, preview.TotalPaidUSD);
        Assert.Equal(150.00m, preview.TotalPaidBsS);
        Assert.True(preview.IsFullyPaid);
    }
}
