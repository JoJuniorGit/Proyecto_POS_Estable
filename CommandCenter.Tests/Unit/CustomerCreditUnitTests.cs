using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Core.Events;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Receipts;
using Sales.Module.Services;
using Xunit;
using SalesService = Sales.Module.Services.SalesService;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Fase 1 (Anticipos y Saldo a Favor): pruebas unitarias de bolsillos separados VES/USD,
/// exclusión de Cliente General, vigencia e inmutabilidad histórica de ExpiresAt, consumo FEFO/FIFO,
/// régimen Single, reverso al anular pedido/venta, idempotencia y comprobantes PDF/térmico.
/// </summary>
public sealed class CustomerCreditUnitTests
{
    private const decimal Rate = 50m;
    private const int UsdCashMethodId = 1;
    private const int BsCashMethodId = 2;
    private const int PagoMovilMethodId = 4;
    private const int ZelleUsdMethodId = 10;

    private sealed class CreditHarness : IDisposable
    {
        private readonly SqliteConnection _connection;

        public SalesDbContext Context { get; }
        public CashDrawerService Drawer { get; }
        public CustomerCreditService CreditService { get; }
        public SalesService SalesService { get; }
        public Mock<IInventoryService> Inventory { get; } = new();
        public Mock<ISystemSettingsService> Settings { get; } = new();
        public Mock<IMonetaryProfileService> MonetaryProfile { get; } = new();

        public CreditHarness(bool dualMode = true, int initialExpirationDays = 0)
        {
            (Context, _connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            int expirationDays = initialExpirationDays;

            Inventory.Setup(i => i.GetTodayExchangeRateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Rate);
            Inventory.Setup(i => i.GetSaleProductByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((int id, CancellationToken _) => new SaleProductInfoDto
                {
                    Id = id,
                    Name = "Producto Test",
                    IsActive = true,
                    PriceUSD = 25m,
                    PriceRetailUSD = 25m,
                    PriceBsS = 25m * Rate
                });
            Inventory.Setup(i => i.GetSaleProductsByIdsAsync(It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<int> ids, CancellationToken _) => ids.Select(id => new SaleProductInfoDto
                {
                    Id = id,
                    Name = "Producto Test",
                    IsActive = true,
                    PriceUSD = 25m,
                    PriceRetailUSD = 25m,
                    PriceBsS = 25m * Rate
                }).ToList());

            Settings.Setup(s => s.GetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays))
                .ReturnsAsync(() => expirationDays.ToString());
            Settings.Setup(s => s.SetSettingAsync(SettingKeys.CustomerCredit.AdvanceExpirationDays, It.IsAny<string>()))
                .Callback<string, string>((_, value) => expirationDays = int.Parse(value))
                .Returns(Task.CompletedTask);
            Settings.Setup(s => s.GetSettingAsync(It.Is<string>(k => k != SettingKeys.CustomerCredit.AdvanceExpirationDays)))
                .ReturnsAsync((string?)null);

            MonetaryProfile.Setup(m => m.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
                dualMode
                    ? new MonetaryProfileDto
                    {
                        Mode = MonetaryMode.Dual,
                        PrimaryCurrencyCode = "USD",
                        PrimaryCurrencySymbol = "$",
                        SecondaryCurrencyCode = "VES",
                        SecondaryCurrencySymbol = "Bs.S",
                        IsConfigured = true
                    }
                    : new MonetaryProfileDto
                    {
                        Mode = MonetaryMode.Single,
                        PrimaryCurrencyCode = "USD",
                        PrimaryCurrencySymbol = "$",
                        SecondaryCurrencyCode = null,
                        SecondaryCurrencySymbol = null,
                        IsConfigured = true
                    });

            Drawer = new CashDrawerService(Context, MonetaryProfile.Object);
            CreditService = new CustomerCreditService(
                Context,
                Drawer,
                Inventory.Object,
                Settings.Object,
                MonetaryProfile.Object);

            SalesService = new SalesService(
                Context,
                Inventory.Object,
                Mock.Of<IDomainEventDispatcher>(),
                Drawer,
                Settings.Object,
                monetaryProfileService: MonetaryProfile.Object,
                customerCreditService: CreditService);
        }

        public async Task<(User Cashier, User Admin, Customer General, Customer Registered)> SeedBaseAsync()
        {
            var cashier = new User
            {
                Id = 10,
                Username = "cajero1",
                Name = "Cajero Uno",
                FullName = "Cajero Uno",
                Cedula = "V-10000010",
                Role = UserRole.Cashier,
                IsActive = true
            };
            var admin = new User
            {
                Id = 20,
                Username = "admin1",
                Name = "Admin Uno",
                FullName = "Admin Uno",
                Cedula = "V-20000020",
                Role = UserRole.Admin,
                IsActive = true
            };

            Context.Users.AddRange(cashier, admin);

            var general = new Customer
            {
                Id = 1,
                Name = "Consumidor Final",
                CedulaOrRif = "V-00000000",
                IsDefault = true,
                IsActive = true
            };
            var registered = new Customer
            {
                Id = 2,
                Name = "María Pérez",
                CedulaOrRif = "V-12345678",
                Phone = "0414-0001122",
                IsDefault = false,
                IsActive = true
            };
            Context.Customers.AddRange(general, registered);

            var usdCash = await Context.PaymentMethods.FirstAsync(p => p.Id == UsdCashMethodId);
            usdCash.Name = "Efectivo USD";
            usdCash.IsCash = true;
            usdCash.IsActive = true;
            usdCash.IsDeleted = false;
            usdCash.Currency = "USD";

            var bsCash = await Context.PaymentMethods.FirstAsync(p => p.Id == BsCashMethodId);
            bsCash.Name = "Efectivo Bs.S";
            bsCash.IsCash = true;
            bsCash.IsActive = true;
            bsCash.IsDeleted = false;
            bsCash.Currency = "Bs.S";

            Context.PaymentMethods.AddRange(
                new PaymentMethod
                {
                    Id = PagoMovilMethodId,
                    Name = "Pago Móvil",
                    IsCash = false,
                    IsActive = true,
                    DisplayOrder = 4,
                    Currency = "Bs.S"
                },
                new PaymentMethod
                {
                    Id = ZelleUsdMethodId,
                    Name = "Zelle USD",
                    IsCash = false,
                    IsActive = true,
                    DisplayOrder = 10,
                    Currency = "USD"
                });

            await Context.SaveChangesAsync();
            await Drawer.OpenSessionAsync(500m, Rate, openingBalanceUsd: 100m);
            return (cashier, admin, general, registered);
        }

        public void Dispose()
        {
            Context.Dispose();
            _connection.Dispose();
        }
    }

    [Fact]
    public async Task RegisterAdvance_StrictlySeparatesVesAndUsdPockets_WithoutCrossConversion()
    {
        using var harness = new CreditHarness();
        var (cashier, _, _, customer) = await harness.SeedBaseAsync();

        var bsCash = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = BsCashMethodId,
            Amount = 500m,
            Notes = "Efectivo Bs"
        }, cashier.Id);

        var bsMobile = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = PagoMovilMethodId,
            Amount = 300m,
            PaymentReference = "PM-001122"
        }, cashier.Id);

        var usdCash = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = UsdCashMethodId,
            Amount = 25m
        }, cashier.Id);

        var usdZelle = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = ZelleUsdMethodId,
            Amount = 15m,
            PaymentReference = "ZEL-8899"
        }, cashier.Id);

        Assert.Equal("VES", bsCash.Lot.Currency);
        Assert.Equal("VES", bsMobile.Lot.Currency);
        Assert.Equal("USD", usdCash.Lot.Currency);
        Assert.Equal("USD", usdZelle.Lot.Currency);

        var balances = await harness.CreditService.GetCustomerBalancesAsync(customer.Id);
        Assert.True(balances.IsDual);
        Assert.Equal(800.00m, balances.BalanceLocal);
        Assert.Equal(40.00m, balances.BalanceUsd);

        var advancesInDrawer = await harness.Context.CashTransactions
            .AsNoTracking()
            .Where(t => t.Source == CashTransactionSource.CustomerAdvance)
            .ToListAsync();
        Assert.Equal(4, advancesInDrawer.Count);
        Assert.All(advancesInDrawer, tx => Assert.Equal(CashTransactionType.Income, tx.Type));
    }

    [Fact]
    public async Task RegisterAdvance_GeneralCustomer_ThrowsArgumentException()
    {
        using var harness = new CreditHarness();
        var (cashier, _, general, _) = await harness.SeedBaseAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
            {
                CustomerId = general.Id,
                PaymentMethodId = BsCashMethodId,
                Amount = 100m
            }, cashier.Id));

        Assert.Contains("CLIENTE GENERAL", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RegisterAdvance_ComercialGeneralCA_IsTreatedAsRegisteredCustomer()
    {
        using var harness = new CreditHarness();
        var (cashier, _, _, _) = await harness.SeedBaseAsync();

        var comercialGeneral = new Customer
        {
            Id = 30,
            Name = "Comercial General C.A.",
            CedulaOrRif = "J-12345678",
            IsDefault = false,
            IsActive = true
        };
        harness.Context.Customers.Add(comercialGeneral);
        await harness.Context.SaveChangesAsync();

        var result = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = comercialGeneral.Id,
            PaymentMethodId = BsCashMethodId,
            Amount = 100m
        }, cashier.Id);

        Assert.Equal(comercialGeneral.Id, result.Lot.CustomerId);
        Assert.Equal("VES", result.Lot.Currency);
        Assert.Equal(100m, result.Lot.OriginalAmount);
    }

    [Fact]
    public async Task ExpirationSetting_PreservesExistingLots_And_DebitConsumesFefoFifoIgnoringExpired()
    {
        using var harness = new CreditHarness(initialExpirationDays: 10);
        var (cashier, _, _, customer) = await harness.SeedBaseAsync();

        // Lote 1: vence en 10 días (debe mantener su fecha aunque luego cambie el ajuste a 30 días)
        var lot10 = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = UsdCashMethodId,
            Amount = 40m
        }, cashier.Id);
        DateTime? originalLot10Expiry = lot10.Lot.ExpiresAtUtc;
        Assert.NotNull(originalLot10Expiry);

        await harness.CreditService.SetAdvanceExpirationDaysAsync(30);
        var lot30 = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = UsdCashMethodId,
            Amount = 50m
        }, cashier.Id);
        Assert.NotNull(lot30.Lot.ExpiresAtUtc);
        Assert.True(lot30.Lot.ExpiresAtUtc > originalLot10Expiry);

        var persistedLot10 = await harness.Context.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.Id == lot10.Lot.Id);
        Assert.Equal(originalLot10Expiry, persistedLot10.ExpiresAtUtc);

        // Lote expirado directo en BD + empate FEFO más antiguo que debe agotarse primero
        var baseNow = DateTime.UtcNow;
        harness.Context.CustomerCreditLots.AddRange(
            new CustomerCreditLot
            {
                ReceiptNumber = "ANT-90001",
                CustomerId = customer.Id,
                Currency = "USD",
                OriginType = CustomerCreditOriginType.CashAdvance,
                OriginalAmount = 999m,
                RemainingAmount = 999m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = baseNow.AddDays(-20),
                ExpiresAtUtc = baseNow.AddHours(-1),
                CreatedByUserId = cashier.Id
            },
            new CustomerCreditLot
            {
                ReceiptNumber = "ANT-90002",
                CustomerId = customer.Id,
                Currency = "USD",
                OriginType = CustomerCreditOriginType.CashAdvance,
                OriginalAmount = 20m,
                RemainingAmount = 20m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = baseNow.AddHours(-4),
                ExpiresAtUtc = baseNow.AddDays(3),
                CreatedByUserId = cashier.Id
            },
            new CustomerCreditLot
            {
                ReceiptNumber = "ANT-90003",
                CustomerId = customer.Id,
                Currency = "USD",
                OriginType = CustomerCreditOriginType.CashAdvance,
                OriginalAmount = 20m,
                RemainingAmount = 20m,
                Status = CustomerCreditLotStatus.Active,
                CreatedAtUtc = baseNow.AddHours(-2),
                ExpiresAtUtc = baseNow.AddDays(3),
                CreatedByUserId = cashier.Id
            });
        await harness.Context.SaveChangesAsync();

        var beforeSpend = await harness.CreditService.GetCustomerBalancesAsync(customer.Id);
        // Solo cuenta 40 + 50 + 20 + 20 = 130 (excluye el vencido de 999)
        Assert.Equal(130.00m, beforeSpend.BalanceUsd);

        // Debitar $30 USD: debe consumir ANT-90002 completo ($20) y $10 de ANT-90003 (mismo vencimiento, creado después)
        var debit = await harness.CreditService.DebitPocketInTransactionAsync(
            customer.Id,
            "USD",
            30m,
            CustomerCreditMovementType.PosConsumption,
            Rate,
            cashier.Id,
            reason: "Consumo FEFO");

        Assert.Equal(2, debit.MovementIds.Count);
        Assert.Equal(130.00m, debit.BalanceBefore);
        Assert.Equal(100.00m, debit.BalanceAfter);

        var lotEarliest = await harness.Context.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.ReceiptNumber == "ANT-90002");
        var lotSecond = await harness.Context.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.ReceiptNumber == "ANT-90003");
        var lotExpired = await harness.Context.CustomerCreditLots.AsNoTracking().FirstAsync(l => l.ReceiptNumber == "ANT-90001");
        Assert.Equal(0m, lotEarliest.RemainingAmount);
        Assert.Equal(CustomerCreditLotStatus.Consumed, lotEarliest.Status);
        Assert.Equal(10m, lotSecond.RemainingAmount);
        Assert.Equal(CustomerCreditLotStatus.Active, lotSecond.Status);
        Assert.Equal(CustomerCreditLotStatus.Expired, lotExpired.Status);
    }

    [Fact]
    public async Task SingleMonetaryMode_HidesSecondaryPocket_And_BlocksSecondaryAdvanceOrDebit()
    {
        using var harness = new CreditHarness(dualMode: false);
        var (cashier, _, _, customer) = await harness.SeedBaseAsync();

        // Siembra lote histórico VES aunque ahora esté en Single USD
        harness.Context.CustomerCreditLots.Add(new CustomerCreditLot
        {
            ReceiptNumber = "ANT-80001",
            CustomerId = customer.Id,
            Currency = "VES",
            OriginType = CustomerCreditOriginType.CashAdvance,
            OriginalAmount = 500m,
            RemainingAmount = 500m,
            Status = CustomerCreditLotStatus.Active,
            CreatedAtUtc = DateTime.UtcNow,
            CreatedByUserId = cashier.Id
        });
        await harness.Context.SaveChangesAsync();

        var balances = await harness.CreditService.GetCustomerBalancesAsync(customer.Id);
        Assert.False(balances.IsDual);
        Assert.Equal(0m, balances.BalanceLocal);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
            {
                CustomerId = customer.Id,
                PaymentMethodId = BsCashMethodId,
                Amount = 100m
            }, cashier.Id));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.CreditService.DebitPocketInTransactionAsync(
                customer.Id,
                "VES",
                50m,
                CustomerCreditMovementType.PosConsumption,
                Rate,
                cashier.Id));
    }

    [Fact]
    public async Task HoldSaleConsumingCredit_WhenCancelled_RestoresOriginalCreditLotsAndPockets()
    {
        using var harness = new CreditHarness();
        var (cashier, _, _, customer) = await harness.SeedBaseAsync();

        await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = UsdCashMethodId,
            Amount = 30m
        }, cashier.Id);

        await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = BsCashMethodId,
            Amount = 500m
        }, cashier.Id);

        var started = await harness.SalesService.StartSaleAsync(cashier.Id);
        await harness.SalesService.AddItemAsync(started.Id, 101, 1m, Rate, actingUserId: cashier.Id);

        var held = await harness.SalesService.HoldSaleAsync(
            started.Id,
            new HoldSaleRequestDto
            {
                CustomerId = customer.Id,
                ExchangeRate = Rate,
                IsProductDelivered = false,
                InitialPayments = new List<AddPaymentRequestDto>
                {
                    new()
                    {
                        PaymentMethodId = 0,
                        CustomerCreditCurrency = "USD",
                        AmountUSD = 10m,
                        AmountBsS = 500m,
                        ExchangeRate = Rate
                    },
                    new()
                    {
                        PaymentMethodId = 0,
                        CustomerCreditCurrency = "VES",
                        AmountUSD = 5m,
                        AmountBsS = 250m,
                        ExchangeRate = Rate
                    }
                }
            },
            actingUserId: cashier.Id);

        Assert.Equal(2, held.Payments.Count);

        var duringHold = await harness.CreditService.GetCustomerBalancesAsync(customer.Id);
        Assert.Equal(20.00m, duringHold.BalanceUsd);
        Assert.Equal(250.00m, duringHold.BalanceLocal);

        await harness.SalesService.ClaimSaleAsync(held.Id, SaleClaimAction.Editing, cashier.Id);
        await harness.SalesService.CancelSaleAsync(held.Id, actingUserId: cashier.Id);

        var afterCancel = await harness.CreditService.GetCustomerBalancesAsync(customer.Id);
        Assert.Equal(30.00m, afterCancel.BalanceUsd);
        Assert.Equal(500.00m, afterCancel.BalanceLocal);
    }

    [Fact]
    public async Task AdvanceReceiptPdf_And_ThermalTicket_RenderCompleteData()
    {
        using var harness = new CreditHarness(initialExpirationDays: 15);
        var (cashier, _, _, customer) = await harness.SeedBaseAsync();

        var created = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = PagoMovilMethodId,
            Amount = 420.50m,
            PaymentReference = "PM-42050"
        }, cashier.Id);

        var ticket = await harness.CreditService.GetAdvanceTicketDataAsync(created.Lot.Id);
        Assert.NotNull(ticket);
        Assert.Equal(created.Lot.ReceiptNumber, ticket!.ReceiptNumber);
        Assert.Equal(customer.Name, ticket.CustomerName);
        Assert.Equal("PM-42050", ticket.PaymentReference);
        Assert.NotEmpty(ticket.ThermalLines);
        Assert.Contains(ticket.ThermalLines, line => line.Contains(created.Lot.ReceiptNumber, StringComparison.Ordinal));

        byte[] pdf = CustomerAdvanceReceiptPdfGenerator.BuildPdf(ticket, MoneyDisplayFormat.Venezuelan);
        string ascii = Encoding.ASCII.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", ascii, StringComparison.Ordinal);
        Assert.Contains(created.Lot.ReceiptNumber, ascii, StringComparison.Ordinal);
        Assert.Contains("420,50", ascii, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegisterAdvance_IdempotencyKey_ReplaysWithoutDuplicateLot()
    {
        using var harness = new CreditHarness();
        var (cashier, _, _, customer) = await harness.SeedBaseAsync();

        string key = "adv-idem-" + Guid.NewGuid().ToString("N");
        var first = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = UsdCashMethodId,
            Amount = 50m,
            IdempotencyKey = key
        }, cashier.Id);

        var second = await harness.CreditService.RegisterAdvanceAsync(new RegisterCustomerAdvanceRequest
        {
            CustomerId = customer.Id,
            PaymentMethodId = UsdCashMethodId,
            Amount = 50m,
            IdempotencyKey = key
        }, cashier.Id);

        Assert.False(first.IsReplay);
        Assert.True(second.IsReplay);
        Assert.Equal(first.Lot.Id, second.Lot.Id);

        int lotCount = await harness.Context.CustomerCreditLots.CountAsync();
        Assert.Equal(1, lotCount);
    }
}
