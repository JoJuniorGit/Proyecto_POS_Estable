using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Desktop.Client.Services;
using Inventory.Module.Data;
using Inventory.Module.EventHandlers;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;
using ICashDrawerService = Sales.Module.Interfaces.ICashDrawerService;
using CashDrawerStatus = Sales.Module.Entities.CashDrawerStatus;
using CashTransactionType = Sales.Module.Entities.CashTransactionType;
using CashTransactionSource = Sales.Module.Entities.CashTransactionSource;

namespace CommandCenter.Tests;

public class FinancialRobustnessTests
{
    private const int TestActorId = 42;

    private SalesDbContext GetInMemorySalesDbContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new SalesDbContext(options);
    }

    private InventoryDbContext GetInMemoryInventoryDbContext()
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new InventoryDbContext(options);
    }

    private (SalesService service, Mock<IDomainEventDispatcher> mediator, Mock<ICashDrawerService> cashDrawer) CreateSalesService(SalesDbContext context)
    {
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);
        return (service, mockMediator, mockCashDrawer);
    }

    [Fact]
    public async Task CompleteSaleAsync_WhenPaymentExceedsTotal_LogsInformationAndCompletesSuccessfully()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, mediatorMock, _) = CreateSalesService(context);

        var sale = new Sale
        {
            Id = 1,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 50m,
            TotalBsS = 5000m,
            SubtotalBsS = 5000m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        // Pago de 110 USD cuando la venta es de 100 USD (sobrepago / pago con vuelto)
        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 110m, 5500m, null)
        };

        int invoiceNum = await service.CompleteSaleAsync(sale.Id, 50m, payments);
        var savedSale = await context.Sales.FindAsync(sale.Id);

        Assert.NotNull(savedSale);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.True(invoiceNum > 0);
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Once);
    }

    [Fact]
    public async Task CompleteSaleAsync_WithExactPayment_CompletesSuccessfully()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, mediatorMock, _) = CreateSalesService(context);

        var sale = new Sale
        {
            Id = 2,
            TotalUSD = 75.50m,
            Subtotal = 75.50m,
            AppliedRate = 50m,
            TotalBsS = 3775m,
            SubtotalBsS = 3775m,
            Status = SaleStatus.Pending,
            Items = new List<SaleItem>
            {
                new SaleItem { Id = 1, ProductId = 10, Quantity = 2, UnitPrice = 37.75m }
            }
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Punto de Venta", IsCash = false });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 75.50m, 3775m, "REF-1234")
        };

        int invoiceNum = await service.CompleteSaleAsync(sale.Id, 50m, payments);

        var savedSale = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(savedSale);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.True(invoiceNum > 0);
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Once);
    }

    [Fact]
    public async Task CompleteSaleAsync_WithRoundingTolerance_CompletesWithinFiveCents()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, _, _) = CreateSalesService(context);

        var sale = new Sale
        {
            Id = 3,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 50m,
            TotalBsS = 5000m,
            SubtotalBsS = 5000m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        // Paga 99.96 USD (diferencia de 0.04 USD <= 0.05 tolerancia)
        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 99.96m, 4998m, null)
        };

        int invoiceNum = await service.CompleteSaleAsync(sale.Id, 50m, payments);
        var savedSale = await context.Sales.FindAsync(sale.Id);

        Assert.NotNull(savedSale);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.True(invoiceNum > 0);
    }

    [Fact]
    public async Task AddPaymentToHoldSaleAsync_PartialPayment_RemainsOnHold()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, mediatorMock, _) = CreateSalesService(context);

        var sale = new Sale
        {
            Id = 4,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 50m,
            TotalBsS = 5000m,
            SubtotalBsS = 5000m,
            Status = SaleStatus.OnHold,
            Payments = new List<SalePayment>()
        };
        sale.ClaimedByUserId = TestActorId;
        sale.ClaimAction = SaleClaimAction.Editing;
        sale.ClaimedByUserName = "Test Actor";
        sale.ClaimedAtUtc = DateTime.UtcNow;
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 2, Name = "Punto de Venta", IsCash = false });
        await context.SaveChangesAsync();

        var request = new AddPaymentRequestDto
        {
            PaymentMethodId = 2,
            AmountUSD = 30m,
            AmountBsS = 1500m,
            ExchangeRate = 50m,
            ReferenceNumber = "REF-PARTIAL"
        };

        var result = await service.AddPaymentToHoldSaleAsync(sale.Id, request, actingUserId: TestActorId);

        var savedSale = await context.Sales.Include(s => s.Payments).FirstAsync(s => s.Id == sale.Id);
        Assert.Equal("OnHold", result.Status);
        Assert.Equal(SaleStatus.OnHold, savedSale.Status);
        Assert.Single(savedSale.Payments);
        Assert.Equal(30m, savedSale.Payments[0].Amount);

        // SaleMadeEvent NO debe haberse publicado
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Never);
    }

    [Fact]
    public async Task AddPaymentToHoldSaleAsync_ExceedsTotal_Throws()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, _, _) = CreateSalesService(context);

        var sale = new Sale
        {
            Id = 5,
            TotalUSD = 50m,
            AppliedRate = 50m,
            Status = SaleStatus.OnHold,
            Payments = new List<SalePayment>
            {
                new SalePayment { Amount = 40m, AmountBsS = 2000m, PaymentMethodId = 1 }
            }
        };
        sale.ClaimedByUserId = TestActorId;
        sale.ClaimAction = SaleClaimAction.Editing;
        sale.ClaimedByUserName = "Test Actor";
        sale.ClaimedAtUtc = DateTime.UtcNow;
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Punto de Venta", IsCash = false });
        await context.SaveChangesAsync();

        var request = new AddPaymentRequestDto
        {
            PaymentMethodId = 1,
            AmountUSD = 20m,
            AmountBsS = 1000m,
            ExchangeRate = 50m
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => service.AddPaymentToHoldSaleAsync(sale.Id, request, actingUserId: TestActorId));
        Assert.Contains("excede el total pendiente", ex.Message);
    }

    [Fact]
    public async Task AddPaymentToHoldSaleAsync_WithCash_RegistersCashTransaction()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, _, _) = CreateSalesService(context);

        var sale = new Sale
        {
            Id = 6,
            TotalUSD = 100m,
            AppliedRate = 50m,
            Status = SaleStatus.OnHold,
            Payments = new List<SalePayment>()
        };
        sale.ClaimedByUserId = TestActorId;
        sale.ClaimAction = SaleClaimAction.Editing;
        sale.ClaimedByUserName = "Test Actor";
        sale.ClaimedAtUtc = DateTime.UtcNow;
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        var request = new AddPaymentRequestDto
        {
            PaymentMethodId = 1,
            AmountUSD = 40m,
            AmountBsS = 2000m,
            ExchangeRate = 50m,
            ReferenceNumber = null
        };

        await service.AddPaymentToHoldSaleAsync(sale.Id, request, actingUserId: TestActorId);

        // Verificar que se haya registrado la CashTransaction para efectivo físico
        var cashTx = await context.CashTransactions.FirstOrDefaultAsync(ct => ct.SaleId == sale.Id);
        Assert.NotNull(cashTx);
        Assert.True(cashTx.IsPhysicalCash);
        Assert.Equal(CashTransactionType.Income, cashTx.Type);
        Assert.Equal(CashTransactionSource.SalePayment, cashTx.Source);
        Assert.Equal(40m, cashTx.AmountUsd);
        Assert.Equal(2000m, cashTx.AmountLocal);
    }

    [Fact]
    public async Task HoldSaleAsync_WithFullInitialPayment_CompletesAndPublishesEvent()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, mediatorMock, _) = CreateSalesService(context);

        var customer = new Customer { Id = 2, Name = "Maria Perez", CedulaOrRif = "V-20000000", IsDefault = false };
        context.Customers.Add(customer);

        var sale = new Sale
        {
            Id = 7,
            TotalUSD = 50m,
            Subtotal = 50m,
            AppliedRate = 50m,
            TotalBsS = 2500m,
            SubtotalBsS = 2500m,
            Status = SaleStatus.Pending,
            Items = new List<SaleItem>
            {
                new SaleItem { Id = 1, ProductId = 20, Quantity = 1, UnitPrice = 50m, UnitCostUSD = 20m }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var request = new HoldSaleRequestDto
        {
            CustomerId = customer.Id,
            ExchangeRate = 50m,
            InitialPayment = new AddPaymentRequestDto
            {
                PaymentMethodId = 1,
                AmountUSD = 50m,
                AmountBsS = 2500m,
                ExchangeRate = 50m
            }
        };

        var result = await service.HoldSaleAsync(sale.Id, request);

        var savedSale = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(savedSale);
        Assert.Equal("Completed", result.Status);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.NotNull(savedSale.InvoiceNumber);

        // Paso 14 (S4/S9): el camino de hold con pago inicial del 100% completa la venta sin pasar
        // por CompleteSaleCoreAsync; el snapshot local del costo debe materializarse igualmente.
        var savedItem = Assert.Single(savedSale.Items);
        Assert.Equal(20m, savedItem.UnitCostUSD);
        Assert.Equal(1000m, savedItem.UnitCostLocal);

        // Publicación de SaleMadeEvent garantizada post-commit
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Once);
    }

    [Fact]
    public async Task HoldSaleAsync_WithFullInitialPayment_RollsBackOnDbFailure()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, mediatorMock, _) = CreateSalesService(context);

        var customer = new Customer { Id = 3, Name = "Carlos Gomez", CedulaOrRif = "V-30000000", IsDefault = false };
        context.Customers.Add(customer);

        var sale = new Sale
        {
            Id = 8,
            TotalUSD = 50m,
            AppliedRate = 50m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        // Configurar un cliente no existente para forzar fallo
        var invalidRequest = new HoldSaleRequestDto
        {
            CustomerId = 9999, // Inexistente
            ExchangeRate = 50m
        };

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.HoldSaleAsync(sale.Id, invalidRequest));

        var unchangedSale = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(unchangedSale);
        Assert.Equal(SaleStatus.Pending, unchangedSale.Status);
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Never);
    }

    [Fact]
    public async Task ConfirmPickupAsync_DoesNotPublishSaleMadeEvent()
    {
        using var context = GetInMemorySalesDbContext();
        var (service, mediatorMock, _) = CreateSalesService(context);

        var customer = new Customer { Id = 4, Name = "Ana Ruiz", CedulaOrRif = "V-40000000", IsDefault = false };
        context.Customers.Add(customer);

        var sale = new Sale
        {
            Id = 9,
            CustomerId = 4,
            TotalUSD = 100m,
            AppliedRate = 50m,
            Status = SaleStatus.Completed,
            DeliveryStatus = SaleDeliveryStatus.PendingPickup,
            Items = new List<SaleItem>
            {
                new SaleItem { Id = 1, ProductId = 15, ProductName = "Arroz", Quantity = 10, UnitPrice = 10m }
            }
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var historyResult = await service.ConfirmPickupAsync(sale.Id);

        var updatedSale = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(updatedSale);
        Assert.Equal(SaleDeliveryStatus.Delivered, updatedSale.DeliveryStatus);
        Assert.NotNull(updatedSale.PickupDate);

        // ConfirmPickup jamás debe publicar SaleMadeEvent (evita doble descuento de stock)
        mediatorMock.Verify(m => m.DispatchAsync(It.IsAny<SaleMadeEvent>(), default), Times.Never);
    }

    [Fact]
    public async Task ResilienceHandler_On4xx_DoesNotRetry()
    {
        var mockHealthService = new Mock<IHealthPollingService>();
        int requestAttempts = 0;

        var handler = new ResilienceHandler(mockHealthService.Object)
        {
            InnerHandler = new MockHttpMessageHandler((req, token) =>
            {
                Interlocked.Increment(ref requestAttempts);
                var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":\"VALIDATION_FAILED\",\"message\":\"Datos de entrada inválidos.\"}")
                };
                return Task.FromResult(response);
            })
        };

        var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
        var response = await client.PostAsync("api/sales", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, requestAttempts); // Solo 1 intento, 0 reintentos ante 4xx
        mockHealthService.Verify(h => h.StartPolling(), Times.Never);
    }

    [Fact]
    public void HealthPollingService_StopPolling_IsIdempotent()
    {
        using var client = new HttpClient(new MockHttpMessageHandler((req, token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
        {
            BaseAddress = new Uri("http://localhost:5000/")
        };

        using var service = new HealthPollingService(client);

        // Detener múltiples veces seguidas no debe arrojar ninguna excepción ni estado inválido
        service.StopPolling();
        service.StopPolling();
        service.StopPolling();

        Assert.False(service.IsPollingActive);
    }

    [Fact]
    public async Task InventoryEventHandler_IdempotentDeduction_SkipsDuplicate()
    {
        using var db = GetInMemoryInventoryDbContext();
        var mockInventoryService = new Mock<IInventoryService>();

        var handler = new InventorySaleMadeEventHandler(mockInventoryService.Object, db);

        var saleEvent = new SaleMadeEvent(
            SaleId: 999,
            SaleDate: DateTime.UtcNow,
            Items: new List<SaleItemSnapshot>
            {
                new SaleItemSnapshot(ProductId: 101, Quantity: 5m)
            }
        );

        // Pre-insertar un registro de StockMovement para simular que esta venta ya fue deducida
        db.StockMovements.Add(new StockMovement
        {
            ProductId = 101,
            QuantityChange = -5m,
            NewStockLevel = 5m,
            Reason = "Sale #999",
            MovementDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        // Ejecutar el handler
        await handler.HandleAsync(saleEvent, CancellationToken.None);

        // Como ya estaba procesado, UpdateStockAsync no debió ser llamado
        mockInventoryService.Verify(s => s.UpdateStockAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task CompleteSaleAsync_BcvRateAnchor_AnchorsDeviationAboveToleranceToOfficialRate()
    {
        using var context = GetInMemorySalesDbContext();
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        // Tasa BCV oficial del día = 50; el cliente envía 60 (desvío 20% > tolerancia 10%) -> se ANCLA a 50.
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync()).ReturnsAsync(50m);
        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);

        var sale = new Sale
        {
            Id = 77,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 60m,
            TotalBsS = 6000m,
            SubtotalBsS = 6000m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 100m, 5000m, null)
        };

        int invoiceNum = await service.CompleteSaleAsync(sale.Id, 60m, payments);

        var savedSale = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(savedSale);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.True(invoiceNum > 0);
        Assert.Equal(50m, savedSale.AppliedRate); // Anclada a la BCV del día
        Assert.Equal(5000m, savedSale.TotalBsS);  // 100 USD * 50
    }

    [Fact]
    public async Task CompleteSaleAsync_BcvRateAnchor_RejectsDeviationAboveOneHundredPercent()
    {
        using var context = GetInMemorySalesDbContext();
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        mockInventory.Setup(i => i.GetTodayExchangeRateAsync()).ReturnsAsync(50m);
        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);

        var sale = new Sale
        {
            Id = 78,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 200m,
            TotalBsS = 20000m,
            SubtotalBsS = 20000m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 100m, 5000m, null)
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CompleteSaleAsync(sale.Id, 200m, payments));

        Assert.Contains("excede ±100% de la tasa BCV oficial", ex.Message);
    }

    [Fact]
    public async Task CompleteSaleAsync_BcvRateAnchor_AcceptsDeviationWithinTolerance()
    {
        using var context = GetInMemorySalesDbContext();
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        mockInventory.Setup(i => i.GetTodayExchangeRateAsync()).ReturnsAsync(50m);
        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);

        var sale = new Sale
        {
            Id = 79,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 51m,
            TotalBsS = 5100m,
            SubtotalBsS = 5100m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 100m, 5000m, null)
        };

        int invoiceNum = await service.CompleteSaleAsync(sale.Id, 51m, payments);

        var savedSale = await context.Sales.FindAsync(sale.Id);
        Assert.NotNull(savedSale);
        Assert.Equal(SaleStatus.Completed, savedSale.Status);
        Assert.True(invoiceNum > 0);
        Assert.Equal(50m, savedSale.AppliedRate); // Lote 4: cualquier desvío < 100% se ancla estrictamente a la BCV oficial (50)
    }

    [Fact]
    public async Task CompleteSaleAsync_BcvRateAnchor_FailsClosedWhenBcvRateIsZero()
    {
        using var context = GetInMemorySalesDbContext();
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        // Lote 4: sin tasa BCV oficial vigente en modo Dual, CompleteSaleAsync falla cerrado.
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync()).ReturnsAsync(0m);
        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);

        var sale = new Sale
        {
            Id = 90,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 40m,
            TotalBsS = 4000m,
            SubtotalBsS = 4000m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 100m, 4000m, null)
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteSaleAsync(sale.Id, 40m, payments));
    }

    [Fact]
    public async Task CompleteSaleAsync_BcvRateAnchor_FailsClosedWhenBcvThrows()
    {
        using var context = GetInMemorySalesDbContext();
        var mockInventory = new Mock<IInventoryService>();
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(50m);
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        // Lote 4: fallo del proveedor BCV aborta la operación fail-closed.
        mockInventory.Setup(i => i.GetTodayExchangeRateAsync()).ThrowsAsync(new HttpRequestException("BCV no disponible"));
        mockCashDrawer
            .Setup(c => c.GetOrCreateActiveSessionAsync(It.IsAny<decimal>()))
            .ReturnsAsync(new CashDrawerSessionResponseDto { Id = 1, Status = CashDrawerStatus.Open });

        var service = new SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);

        var sale = new Sale
        {
            Id = 91,
            TotalUSD = 100m,
            Subtotal = 100m,
            AppliedRate = 45m,
            TotalBsS = 4500m,
            SubtotalBsS = 4500m,
            Status = SaleStatus.Pending
        };
        context.Sales.Add(sale);
        context.PaymentMethods.Add(new PaymentMethod { Id = 1, Name = "Efectivo USD", IsCash = true });
        await context.SaveChangesAsync();

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 100m, 4500m, null)
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteSaleAsync(sale.Id, 45m, payments));
    }

    [Fact]
    public async Task InventoryEventHandler_IdempotencyBySaleId_RareReasonDivergence_StillSkipsDuplicate()
    {
        using var db = GetInMemoryInventoryDbContext();
        var mockInventoryService = new Mock<IInventoryService>();

        var handler = new InventorySaleMadeEventHandler(mockInventoryService.Object, db);

        // Reason divergente (formato no estándar / cambio de numeración antigua), pero SaleId presente.
        var saleEvent = new SaleMadeEvent(
            SaleId: 1234,
            SaleDate: DateTime.UtcNow,
            Items: new List<SaleItemSnapshot>
            {
                new SaleItemSnapshot(ProductId: 202, Quantity: 3m)
            }
        );

        db.StockMovements.Add(new StockMovement
        {
            ProductId = 202,
            QuantityChange = -3m,
            NewStockLevel = 7m,
            Reason = "Pasaje manual #ABCD-xyz", // diverge del formato "Sale #..."
            SaleId = 1234,
            MovementDate = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        await handler.HandleAsync(saleEvent, CancellationToken.None);

        // 8.16-H03: aunque el reason diverja, la idempotencia por SaleId evita doble deducción.
        mockInventoryService.Verify(s => s.UpdateStockBatchAsync(It.IsAny<IEnumerable<Core.Interfaces.StockDeductionRequest>>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }
}
