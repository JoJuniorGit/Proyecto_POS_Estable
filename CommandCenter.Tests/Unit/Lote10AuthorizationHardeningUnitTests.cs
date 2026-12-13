using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 10 (S1/S6/S10): hash de devoluciones ligado a lineas/merma/lista de precios, nombres
/// resueltos en servidor, cantidad exacta antes de emitir el token y recuperacion del token por
/// polling para el propio Manager.
/// </summary>
public class Lote10AuthorizationHardeningUnitTests
{
    private const string TestKey = "POS_Test_Super_Secret_Key_At_Least_32_Chars_Long!";

    private static AuthorizationTokenService CreateTokenService(int ttlSeconds = 60) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            { "JWT_SETTINGS_KEY", TestKey },
            { "JwtSettings:Issuer", "SolucionesPos" }
        }).Build(), TimeSpan.FromSeconds(ttlSeconds));

    private static SalesReturnAuthorizationContext ReturnContext(
        decimal good = 2m,
        decimal damaged = 1m,
        decimal custody = 0m,
        string? priceList = "Wholesale",
        IReadOnlyList<SalesReturnLineContext>? lines = null,
        int resolutionType = (int)Core.DTOs.SalesReturnResolutionType.MerchandiseExchange,
        int? refundPayoutMethodId = null,
        string? refundCurrencyCode = null,
        string? refundReferenceNumber = null) => new()
        {
            SaleId = 445,
            ResolutionType = resolutionType,
            TotalReturnedBsS = 1500m,
            CustomerId = 9,
            ExchangePriceListType = priceList,
            ReturnLines = lines ?? new List<SalesReturnLineContext>
            {
                new() { OriginalOrderItemId = 11, GoodConditionQty = good, DamagedMermaQty = damaged, CustodyReleasedQty = custody }
            },
            RefundPayoutMethodId = refundPayoutMethodId,
            RefundCurrencyCode = refundCurrencyCode,
            RefundReferenceNumber = refundReferenceNumber
        };

    [Fact]
    public void ComputeSalesReturnHash_BindsEveryLineMermaAndCustodyQuantity()
    {
        var baseline = AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext());

        Assert.Matches("^[0-9a-f]{64}$", baseline);
        Assert.Equal(baseline, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext()));
        Assert.NotEqual(baseline, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(good: 3m)));
        Assert.NotEqual(baseline, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(damaged: 0m)));
        Assert.NotEqual(baseline, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(custody: 1m)));
        Assert.NotEqual(baseline, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(priceList: "Retail")));
    }

    [Fact]
    public void ComputeSalesReturnHash_IsOrderIndependentAndContextJsonExposesLines()
    {
        var first = new SalesReturnLineContext { OriginalOrderItemId = 10, GoodConditionQty = 1m, DamagedMermaQty = 0m, CustodyReleasedQty = 0m };
        var second = new SalesReturnLineContext { OriginalOrderItemId = 11, GoodConditionQty = 0m, DamagedMermaQty = 2m, CustodyReleasedQty = 0m };

        var ordered = AuthorizationContextCanonicalizer.ComputeSalesReturnHash(
            ReturnContext(lines: new List<SalesReturnLineContext> { first, second }));
        var reversed = AuthorizationContextCanonicalizer.ComputeSalesReturnHash(
            ReturnContext(lines: new List<SalesReturnLineContext> { second, first }));

        Assert.Equal(ordered, reversed);

        var payload = AuthorizationContextCanonicalizer.BuildSalesReturnPayload(
            ReturnContext(lines: new List<SalesReturnLineContext> { first, second }),
            "Cliente Real");

        Assert.Contains("\"returnLines\":", payload.ContextJson);
        Assert.Contains("\"originalOrderItemId\":10", payload.ContextJson);
        Assert.Contains("\"damagedMermaQty\":2", payload.ContextJson);
        Assert.Contains("\"exchangePriceListType\":\"Wholesale\"", payload.ContextJson);
        Assert.Contains("\"customerName\":\"Cliente Real\"", payload.ContextJson);
    }

    [Theory]
    [InlineData(Core.DTOs.SalesReturnResolutionType.StoreCredit)]
    [InlineData(Core.DTOs.SalesReturnResolutionType.MerchandiseExchange)]
    [InlineData(Core.DTOs.SalesReturnResolutionType.CxCDebtReductionOnly)]
    public void ComputeSalesReturnHash_NonRefundResolutions_ByteIdenticalToLegacyHash(
        Core.DTOs.SalesReturnResolutionType resolution)
    {
        // Money Refund Wave 1: with no payout method selected the canonical string is exactly
        // the pre-change one, so tokens issued before the change keep validating.
        string legacyCanonical =
            "{\"saleId\":445,\"resolutionType\":" + (int)resolution
            + ",\"totalReturnedBsS\":1500,\"customerId\":9,\"exchangePriceListType\":\"Wholesale\""
            + ",\"returnLines\":[{\"originalOrderItemId\":11,\"goodConditionQty\":2,\"damagedMermaQty\":1,\"custodyReleasedQty\":0}]}";
        string expected = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(legacyCanonical)));

        var context = ReturnContext(resolutionType: (int)resolution);
        Assert.Equal(expected, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(context));
    }

    [Fact]
    public void ComputeSalesReturnHash_MoneyRefund_BindsPayoutMethodCurrencyAndReference()
    {
        var baseline = ReturnContext(
            resolutionType: (int)Core.DTOs.SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            refundPayoutMethodId: 4,
            refundCurrencyCode: "Bs.S",
            refundReferenceNumber: "REF-9");
        string baselineHash = AuthorizationContextCanonicalizer.ComputeSalesReturnHash(baseline);

        Assert.Equal(baselineHash, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(
            resolutionType: (int)Core.DTOs.SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            refundPayoutMethodId: 4,
            refundCurrencyCode: "bs.s",
            refundReferenceNumber: "  REF-9  ")));

        Assert.NotEqual(baselineHash, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(
            resolutionType: (int)Core.DTOs.SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            refundPayoutMethodId: 3,
            refundCurrencyCode: "Bs.S",
            refundReferenceNumber: "REF-9")));

        Assert.NotEqual(baselineHash, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(
            resolutionType: (int)Core.DTOs.SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            refundPayoutMethodId: 4,
            refundCurrencyCode: "USD",
            refundReferenceNumber: "REF-9")));

        Assert.NotEqual(baselineHash, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(
            resolutionType: (int)Core.DTOs.SalesReturnResolutionType.CxCDebtReductionWithCashRefund,
            refundPayoutMethodId: 4,
            refundCurrencyCode: "Bs.S",
            refundReferenceNumber: "REF-10")));

        // Dropping the payout method restores the legacy (pre-change) hash shape exactly:
        // resolution 3 without a selected payout method hashes byte-identically to before.
        string legacyCanonicalRes3 =
            "{\"saleId\":445,\"resolutionType\":3,\"totalReturnedBsS\":1500,\"customerId\":9,\"exchangePriceListType\":\"Wholesale\""
            + ",\"returnLines\":[{\"originalOrderItemId\":11,\"goodConditionQty\":2,\"damagedMermaQty\":1,\"custodyReleasedQty\":0}]}";
        string legacyHashRes3 = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(legacyCanonicalRes3)));
        Assert.Equal(legacyHashRes3, AuthorizationContextCanonicalizer.ComputeSalesReturnHash(ReturnContext(
            resolutionType: (int)Core.DTOs.SalesReturnResolutionType.CxCDebtReductionWithCashRefund)));
        Assert.NotEqual(baselineHash, legacyHashRes3);

        var payload = AuthorizationContextCanonicalizer.BuildSalesReturnPayload(baseline, "Cliente Real");
        Assert.Contains("\"refundPayoutMethodId\":4", payload.ContextJson);
        Assert.Contains("\"refundCurrencyCode\":\"BS.S\"", payload.ContextJson);
        Assert.Contains("\"refundReferenceNumber\":\"REF-9\"", payload.ContextJson);
    }

    [Fact]
    public async Task CreateAsync_ManualPriceOverride_ResolvesProductNameAndRejectsFractionalQuantity()
    {
        var service = new Mock<IAuthorizationService>();
        var notifier = new Mock<IAuthorizationNotifier>();
        var inventory = new Mock<IInventoryService>();
        using var db = TestDatabaseFactory.CreateSalesDbContext();

        inventory.Setup(i => i.GetSaleProductByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleProductInfoDto { Id = 10, Name = "Producto REAL", IsFractional = false });

        CreateAuthorizationRequestDto? captured = null;
        service.Setup(s => s.CreateAsync(It.IsAny<CreateAuthorizationRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreateAuthorizationRequestDto, CancellationToken>((dto, _) => captured = dto)
            .ReturnsAsync(new CreateAuthorizationResult(
                CreateAuthorizationOutcome.Created,
                new AuthorizationRequestDto
                {
                    Id = 1,
                    ActionType = AuthorizationActionType.ManualPriceOverride,
                    RequestedByUserId = 70,
                    RequestedByName = "Cajero 70",
                    Status = AuthorizationStatus.Pending,
                    ContextHash = new string('a', 64),
                    ContextJson = "{}",
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddSeconds(60)
                }));

        var coordinator = new AuthorizationCoordinator(
            service.Object, CreateTokenService(), notifier.Object, db, inventoryService: inventory.Object);

        var legit = new RequestAuthorizationContract
        {
            SaleId = 445,
            ProductId = 10,
            ProductName = "PHISHING PRODUCTO",
            Quantity = 2m,
            CustomUnitPriceUsd = 9.99m,
            CustomUnitPriceLocal = 499.5m,
            Terminal = "Caja-01"
        };

        var result = await coordinator.CreateAsync(legit, 70, "Cajero 70", UserRole.Cashier);

        Assert.Equal(CreateAuthorizationOutcome.Created, result.Outcome);
        Assert.NotNull(captured);
        Assert.Contains("\"productName\":\"Producto REAL\"", captured!.ContextJson);
        Assert.DoesNotContain("PHISHING", captured.ContextJson);

        var fractional = new RequestAuthorizationContract
        {
            SaleId = 445,
            ProductId = 10,
            ProductName = "PHISHING PRODUCTO",
            Quantity = 0.5m,
            CustomUnitPriceUsd = 9.99m,
            CustomUnitPriceLocal = 499.5m,
            Terminal = "Caja-01"
        };

        var rejected = await coordinator.CreateAsync(fractional, 70, "Cajero 70", UserRole.Cashier);

        Assert.Equal(CreateAuthorizationOutcome.UnknownAction, rejected.Outcome);
        Assert.Contains("número entero", rejected.Message);
    }

    [Fact]
    public async Task CreateAsync_ManualPriceOverride_RejectsMissingLocalPrice()
    {
        var service = new Mock<IAuthorizationService>();
        var notifier = new Mock<IAuthorizationNotifier>();
        var inventory = new Mock<IInventoryService>();
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var coordinator = new AuthorizationCoordinator(
            service.Object, CreateTokenService(), notifier.Object, db, inventoryService: inventory.Object);

        var contract = new RequestAuthorizationContract
        {
            SaleId = 445,
            ProductId = 10,
            Quantity = 1m,
            CustomUnitPriceUsd = 9.99m,
            Terminal = "Caja-01"
        };

        var result = await coordinator.CreateAsync(contract, 70, "Cajero 70", UserRole.Cashier);

        Assert.Equal(CreateAuthorizationOutcome.UnknownAction, result.Outcome);
        Assert.Contains("USD y en moneda local", result.Message);
        service.Verify(
            s => s.CreateAsync(It.IsAny<CreateAuthorizationRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateAsync_ManualPriceOverride_WithoutInventoryService_FailsClosed()
    {
        var service = new Mock<IAuthorizationService>();
        var notifier = new Mock<IAuthorizationNotifier>();
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var coordinator = new AuthorizationCoordinator(service.Object, CreateTokenService(), notifier.Object, db);

        var contract = new RequestAuthorizationContract
        {
            SaleId = 445,
            ProductId = 10,
            Quantity = 1m,
            CustomUnitPriceUsd = 9.99m,
            CustomUnitPriceLocal = 499.5m,
            Terminal = "Caja-01"
        };

        var result = await coordinator.CreateAsync(contract, 70, "Cajero 70", UserRole.Cashier);

        Assert.Equal(CreateAuthorizationOutcome.UnknownAction, result.Outcome);
        Assert.Contains("No se pudo validar el producto", result.Message);
        service.Verify(
            s => s.CreateAsync(It.IsAny<CreateAuthorizationRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateAsync_ManualPriceOverride_RejectsMissingProductOrSaleFromHubContract()
    {
        var service = new Mock<IAuthorizationService>();
        var notifier = new Mock<IAuthorizationNotifier>();
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var coordinator = new AuthorizationCoordinator(service.Object, CreateTokenService(), notifier.Object, db);

        var missingProduct = new RequestAuthorizationContract
        {
            SaleId = 445,
            ProductId = null,
            ProductName = "PHISHING PRODUCTO",
            Quantity = 1m,
            CustomUnitPriceUsd = 1m,
            CustomUnitPriceLocal = 50m,
            Terminal = "Caja-01"
        };

        var result = await coordinator.CreateAsync(missingProduct, 70, "Cajero 70", UserRole.Cashier);

        Assert.Equal(CreateAuthorizationOutcome.UnknownAction, result.Outcome);
        Assert.Contains("venta y producto", result.Message);
        service.Verify(
            s => s.CreateAsync(It.IsAny<CreateAuthorizationRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CreateAsync_UsesDatabaseCustomerName_NotClientSuppliedName()
    {
        var service = new Mock<IAuthorizationService>();
        var notifier = new Mock<IAuthorizationNotifier>();
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        db.Customers.Add(new Customer
        {
            Id = 5,
            Name = "Cliente REAL",
            CedulaOrRif = "V-00000005",
            IsActive = true,
            IsCreditEnabled = true,
            CreditLimitUSD = 1000m
        });
        await db.SaveChangesAsync();

        CreateAuthorizationRequestDto? captured = null;
        service.Setup(s => s.CreateAsync(It.IsAny<CreateAuthorizationRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreateAuthorizationRequestDto, CancellationToken>((dto, _) => captured = dto)
            .ReturnsAsync(new CreateAuthorizationResult(
                CreateAuthorizationOutcome.Created,
                new AuthorizationRequestDto
                {
                    Id = 2,
                    ActionType = AuthorizationActionType.CreditOverLimit,
                    RequestedByUserId = 70,
                    RequestedByName = "Cajero 70",
                    Status = AuthorizationStatus.Pending,
                    ContextHash = new string('b', 64),
                    ContextJson = "{}",
                    CreatedAt = DateTime.UtcNow,
                    ExpiresAt = DateTime.UtcNow.AddSeconds(60)
                }));

        var coordinator = new AuthorizationCoordinator(service.Object, CreateTokenService(), notifier.Object, db);

        var contract = new RequestAuthorizationContract
        {
            ActionType = AuthorizationActionType.CreditOverLimit,
            SaleId = 445,
            CustomerId = 5,
            CustomerName = "CLIENTE FALSO",
            FinancedUSD = 120m,
            AvailableCreditUSD = 20m,
            Terminal = "Caja-01"
        };

        await coordinator.CreateAsync(contract, 70, "Cajero 70", UserRole.Cashier);

        Assert.NotNull(captured);
        Assert.Contains("\"customerName\":\"Cliente REAL\"", captured!.ContextJson);
        Assert.DoesNotContain("CLIENTE FALSO", captured.ContextJson);
    }

    [Fact]
    public async Task GetStatusAsync_ManagerCanRecoverOwnApprovedTokenByPolling()
    {
        var service = new Mock<IAuthorizationService>();
        var notifier = new Mock<IAuthorizationNotifier>();
        using var db = TestDatabaseFactory.CreateSalesDbContext();
        var coordinator = new AuthorizationCoordinator(service.Object, CreateTokenService(), notifier.Object, db);

        var resolvedAt = DateTime.UtcNow.AddSeconds(-5);
        var request = new AuthorizationRequestDto
        {
            Id = 7,
            ActionType = AuthorizationActionType.PettyCashExpense,
            SaleId = null,
            RequestedByUserId = 70,
            RequestedByName = "Manager 70",
            Terminal = "Caja-01",
            Status = AuthorizationStatus.Approved,
            ResolutionMode = AuthorizationResolutionMode.Remote,
            ResolvedByUserId = 2,
            ResolvedByName = "Admin Dos",
            ContextHash = new string('c', 64),
            ContextJson = "{}",
            CreatedAt = resolvedAt.AddSeconds(-30),
            ExpiresAt = resolvedAt.AddSeconds(30),
            ResolvedAt = resolvedAt
        };

        service.Setup(s => s.GetAsync(7, 70, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(request);

        var status = await coordinator.GetStatusAsync(7, viewerUserId: 70, viewerIsElevated: true);

        Assert.NotNull(status);
        Assert.NotNull(status!.Token);
        var claims = CreateTokenService().Validate(status.Token);
        Assert.NotNull(claims);
        Assert.Equal(70, claims!.CashierUserId);
        Assert.Equal(7, claims.RequestId);
    }
}
