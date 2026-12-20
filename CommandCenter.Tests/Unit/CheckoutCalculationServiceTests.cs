using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Interfaces;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// 8.159-T1 (CLEAN-04, REQ-CHC-02): cobertura directa del servicio de cálculo extraído del
/// controlador. Pinea la matemática espejo (totales, pagos mixtos con conversión, redondeo
/// fiscal, vuelto), el anclaje de tasa SEC-08 ejercido vía ISalesService y los errores
/// preservados (missing → KeyNotFoundException; tasa final ≤ 0 → ArgumentException exacta).
/// </summary>
public class CheckoutCalculationServiceTests
{
    private const decimal AppliedRate = 50m;

    private static Mock<ISalesService> CreateSalesServiceMock(int saleId, decimal totalUsd, decimal appliedRate = AppliedRate)
    {
        var mock = new Mock<ISalesService>();
        mock.Setup(s => s.GetSaleAsync(saleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = saleId,
                TotalUSD = totalUsd,
                AppliedRate = appliedRate,
                Items = new List<SaleItemDto>()
            });
        return mock;
    }

    private static void SetupRatePassthrough(Mock<ISalesService> mock, int saleId)
    {
        mock.Setup(s => s.ResolveCheckoutRateAsync(saleId, It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, decimal clientRate, CancellationToken _) => clientRate);
    }

    private static void SetupPaymentMethodTenderInfos(Mock<ISalesService> mock, params PaymentMethodTenderInfo[] tenderInfos)
    {
        mock.Setup(s => s.GetPaymentMethodTenderInfosAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tenderInfos);
    }

    private static void SetupPaymentMethodCatalogPresence(Mock<ISalesService> mock, bool hasAnyPaymentMethod)
    {
        mock.Setup(s => s.HasAnyPaymentMethodAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasAnyPaymentMethod);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithMixedUsdAndLocalPayments_ConvertsAndComputesChange()
    {
        // Arrange: venta de 15 USD a tasa 50; pago USD 20 + 1000 Bs.S (escenario del endpoint histórico)
        var mock = CreateSalesServiceMock(saleId: 42, totalUsd: 15m);
        SetupRatePassthrough(mock, 42);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 1, Amount = 20m, AmountLocal = 1000m }
            }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(42, request);

        // Assert
        Assert.Equal(15m, preview.TotalUSD);
        Assert.Equal(750m, preview.TotalBsS);
        Assert.Equal(20m, preview.TotalPaidUSD);
        Assert.Equal(1000m, preview.TotalPaidBsS);
        Assert.Equal(0m, preview.RemainingBalanceUSD);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.True(preview.IsFullyPaid);
        Assert.Equal(5m, preview.ChangeDueUSD);
        Assert.Equal(250m, preview.ChangeDueBsS);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithBsSOnlyPayment_ConvertsToUsdAtFourDecimals()
    {
        // Arrange: venta de 100 USD; pago de 2500 Bs.S sin USD → 50 USD equivalentes a 4 decimales
        var mock = CreateSalesServiceMock(saleId: 10, totalUsd: 100m);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 0m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 2, Amount = 0m, AmountBsS = 2500m }
            }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(10, request);

        // Assert: sin tasa cliente se usa AppliedRate y NO se invoca el resolver (anclaje omitido)
        Assert.Equal(50m, preview.TotalPaidUSD);
        Assert.Equal(2500m, preview.TotalPaidBsS);
        Assert.Equal(5000m, preview.TotalBsS);
        Assert.Equal(50m, preview.RemainingBalanceUSD);
        Assert.Equal(2500m, preview.RemainingBalanceBsS);
        Assert.False(preview.IsFullyPaid);
        mock.Verify(
            s => s.ResolveCheckoutRateAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithMixedPaymentsIncludingFractionalBsS_ComputesFiscalRoundingAdjustment()
    {
        // Arrange: pagos 50 + 50 USD con Bs.S 2500.00 + 2500.50 → residual físico 0.50
        // (redondeo fiscal). El pago nuevo conserva su pierna local física (22A-S1).
        var mock = CreateSalesServiceMock(saleId: 42, totalUsd: 100m);
        SetupRatePassthrough(mock, 42);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 1, Amount = 50m, AmountBsS = 2500m },
                new SalePaymentDto { PaymentMethodId = 2, Amount = 0m, AmountBsS = 2500.50m }
            }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(42, request);

        // Assert: aggregate conversion stays unrounded per leg (2500.50 / 50 = 50.01).
        Assert.Equal(100.01m, preview.TotalPaidUSD);
        Assert.Equal(5000.50m, preview.TotalPaidBsS);
        Assert.True(preview.IsFullyPaid);
        Assert.Equal(0.50m, preview.RoundingAdjustment);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithClientRate_UsesAnchoredRateFromResolverForAllTotals()
    {
        // Arrange: el cliente envía 60; el resolver SEC-08 ancla a la BCV 50
        var mock = CreateSalesServiceMock(saleId: 42, totalUsd: 100m);
        mock.Setup(s => s.ResolveCheckoutRateAsync(42, 60m, It.IsAny<CancellationToken>()))
            .ReturnsAsync(50m);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 60m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 1, Amount = 100m }
            }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(42, request);

        // Assert: todos los totales usan la tasa anclada, no la del cliente
        Assert.Equal(5000m, preview.TotalBsS);
        Assert.Equal(5000m, preview.TotalPaidBsS);
        Assert.True(preview.IsFullyPaid);
    }

    [Theory]
    [InlineData(750.50, 0, 0, 0.50)]      // sobrepago físico <= 1.00 Bs.S: retenido como redondeo
    [InlineData(751.50, 1.50, 0.03, 0)]   // por encima del umbral: vuelto íntegro
    public async Task CalculatePreviewAsync_ChangeBoundary_UsesPhysicalCashSettlementTolerance(
        decimal paidBsS,
        decimal expectedChangeBsS,
        decimal expectedChangeUsd,
        decimal expectedRoundingAdjustment)
    {
        // Arrange: venta de 15 USD (750 Bs.S) pagada en efectivo físico Bs.S.
        var mock = CreateSalesServiceMock(saleId: 8, totalUsd: 15m);
        SetupPaymentMethodTenderInfos(mock, new PaymentMethodTenderInfo(1, IsCash: true, RequiresReference: false, Currency: "VES"));
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 0m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = paidBsS }
            }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(8, request);

        // Assert
        Assert.True(preview.IsFullyPaid);
        Assert.Equal(expectedChangeUsd, preview.ChangeDueUSD);
        Assert.Equal(expectedChangeBsS, preview.ChangeDueBsS);
        Assert.Equal(expectedRoundingAdjustment, preview.RoundingAdjustment);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WhenPaymentsIsNull_ReturnsZeroPaidAndNotFullyPaid()
    {
        // Arrange: contrato con Payments nulo (el endpoint histórico toleraba el nulo sin iterar)
        var mock = CreateSalesServiceMock(saleId: 5, totalUsd: 20m);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest { ExchangeRate = 0m, Payments = null! };

        // Act
        var preview = await service.CalculatePreviewAsync(5, request);

        // Assert
        Assert.Equal(0m, preview.TotalPaidUSD);
        Assert.Equal(0m, preview.TotalPaidBsS);
        Assert.Equal(20m, preview.RemainingBalanceUSD);
        Assert.False(preview.IsFullyPaid);
        Assert.Equal(0m, preview.RoundingAdjustment);
        Assert.Equal(0m, preview.ChangeDueUSD);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WhenFinalRateIsZero_ThrowsArgumentExceptionWithExactMessage()
    {
        // Arrange: venta con AppliedRate inválida y sin tasa cliente → la tasa final es 0
        var mock = CreateSalesServiceMock(saleId: 7, totalUsd: 10m, appliedRate: 0m);
        var service = new CheckoutCalculationService(mock.Object);

        // Act
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CalculatePreviewAsync(7, new CheckoutPreviewRequest { ExchangeRate = 0m }));

        // Assert: mensaje exacto histórico (400 por middleware de dominio)
        Assert.Equal("Tasa de cambio inválida.", ex.Message);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WhenSaleDoesNotExist_PropagatesKeyNotFoundFromSalesService()
    {
        // Arrange: el fetch lanza como el servicio real (missing → 404 por middleware, sin null-check)
        var mock = new Mock<ISalesService>();
        mock.Setup(s => s.GetSaleAsync(99, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Sale 99 not found."));
        var service = new CheckoutCalculationService(mock.Object);

        // Act
        var ex = await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.CalculatePreviewAsync(99, new CheckoutPreviewRequest { ExchangeRate = 50m }));

        // Assert: el mensaje del servicio real viaja intacto al middleware
        Assert.Equal("Sale 99 not found.", ex.Message);
    }

    // =============================================================================================
    // 8.185-T3 (S5): el preview espeja el total Bs.S EFECTIVO por línea (regla snapshot + toggle)
    // y la cobertura dual-dominio del completar venta.
    // =============================================================================================

    private static Mock<ISalesService> CreateSalesServiceMockWithItems(int saleId, decimal totalUsd, decimal rate, params SaleItemDto[] items)
    {
        var mock = new Mock<ISalesService>();
        mock.Setup(s => s.GetSaleAsync(saleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = saleId,
                TotalUSD = totalUsd,
                AppliedRate = rate,
                Items = items.ToList()
            });
        mock.Setup(s => s.ResolveCheckoutRateAsync(saleId, It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, decimal clientRate, CancellationToken _) => clientRate);
        return mock;
    }

    private static Mock<ISystemSettingsService> CreateSettingsMock(string? neverRoundDownSetting)
    {
        var mock = new Mock<ISystemSettingsService>();
        mock.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
        if (neverRoundDownSetting != null)
        {
            mock.Setup(s => s.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor))
                .ReturnsAsync(neverRoundDownSetting);
        }

        return mock;
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithNeverRoundDownCashItem_MirrorsEffectiveTotal()
    {
        // Arrange: 1.35 USD * 10 = 13.50 -> escalón entero con never-down => 14.00 (canónico 13.50)
        var mock = CreateSalesServiceMockWithItems(
            60,
            totalUsd: 1.35m,
            rate: 10m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 1.35m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });
        var service = new CheckoutCalculationService(mock.Object, CreateSettingsMock("true").Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 10m,
            Payments = new List<SalePaymentDto> { new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 14.00m } }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(60, request);

        // Assert: total efectivo y cobertura exacta (pago 14.00 Bs.S = total efectivo)
        Assert.Equal(14.00m, preview.TotalBsS);
        Assert.Equal(14.00m, preview.TotalPaidBsS);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.Equal(0m, preview.RoundingAdjustment);
        Assert.True(preview.IsFullyPaid);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WhenBsSCoversButUsdRemainderExceedsTolerance_IsFullyPaid()
    {
        // Arrange: 2 líneas de 1.44 USD a tasa 10 con nearest (toggle OFF) => 14.00 por línea;
        // total efectivo 28.00, canónico 28.80. El pago exacto queda 0.08 USD bajo el canónico.
        var mock = CreateSalesServiceMockWithItems(
            61,
            totalUsd: 2.88m,
            rate: 10m,
            new SaleItemDto { ProductId = 1, ProductName = "A", Quantity = 1m, UnitPrice = 1.44m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger },
            new SaleItemDto { ProductId = 2, ProductName = "B", Quantity = 1m, UnitPrice = 1.44m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger });
        var service = new CheckoutCalculationService(mock.Object, CreateSettingsMock("false").Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 10m,
            Payments = new List<SalePaymentDto> { new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 28.00m } }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(61, request);

        // Assert: cobertura dual — el dominio Bs.S cubre el total efectivo aunque el remanente USD
        // supere la tolerancia (espejo del gate del completar venta).
        Assert.Equal(28.00m, preview.TotalBsS);
        Assert.Equal(0.08m, preview.RemainingBalanceUSD);
        Assert.Equal(0m, preview.RemainingBalanceBsS);
        Assert.True(preview.IsFullyPaid);
    }

    // =============================================================================================
    // 8.211-T3c3c1 (S5): VES cash-friendly rules only apply when the pricing secondary is VES.
    // =============================================================================================

    private static Mock<IMonetaryProfileService> CreateProfileMock(
        MonetaryMode mode,
        string primaryCode = "USD",
        string? secondaryCode = "VES")
    {
        var mock = new Mock<IMonetaryProfileService>();
        mock.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MonetaryProfileDto
            {
                Mode = mode,
                PrimaryCurrencyCode = primaryCode,
                PrimaryCurrencySymbol = "$",
                SecondaryCurrencyCode = secondaryCode,
                SecondaryCurrencySymbol = secondaryCode is null ? null : "Bs.S",
                IsConfigured = true
            });
        return mock;
    }

    [Fact]
    public async Task CalculatePreviewAsync_DualNonVesProfile_SkipsVesCashFriendlyProjection()
    {
        // 1.04 USD × 10 = 10.40 (2dp ceiling). The VES integer projection would yield 11.00.
        var mock = CreateSalesServiceMockWithItems(
            70,
            totalUsd: 1.04m,
            rate: 10m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 1.04m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });
        var settings = CreateSettingsMock("true");
        var service = new CheckoutCalculationService(
            mock.Object,
            settings.Object,
            CreateProfileMock(MonetaryMode.Dual, "USD", "COP").Object);

        var preview = await service.CalculatePreviewAsync(
            70,
            new CheckoutPreviewRequest
            {
                ExchangeRate = 10m,
                Payments = new List<SalePaymentDto>
                {
                    new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 10.40m }
                }
            });

        Assert.Equal(10.40m, preview.TotalBsS);
        Assert.True(preview.IsFullyPaid);
        settings.Verify(
            s => s.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor),
            Times.Never);
    }

    [Fact]
    public async Task CalculatePreviewAsync_SingleProfile_SkipsVesCashFriendlyProjection()
    {
        var mock = CreateSalesServiceMockWithItems(
            71,
            totalUsd: 1.04m,
            rate: 10m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 1.04m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });
        var settings = CreateSettingsMock("true");
        var service = new CheckoutCalculationService(
            mock.Object,
            settings.Object,
            CreateProfileMock(MonetaryMode.Single, "USD", null).Object);

        var preview = await service.CalculatePreviewAsync(
            71,
            new CheckoutPreviewRequest
            {
                ExchangeRate = 10m,
                Payments = new List<SalePaymentDto>
                {
                    new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 10.40m }
                }
            });

        Assert.Equal(10.40m, preview.TotalBsS);
        settings.Verify(
            s => s.GetSettingAsync(Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor),
            Times.Never);
    }

    [Fact]
    public async Task CalculatePreviewAsync_ProfileReadFailure_FallsBackToVesSnapshot()
    {
        var mock = CreateSalesServiceMockWithItems(
            72,
            totalUsd: 1.04m,
            rate: 10m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 1.04m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });
        mock.Setup(s => s.GetSaleAsync(72, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = 72,
                TotalUSD = 1.04m,
                AppliedRate = 10m,
                SecondaryCurrencyCode = "VES",
                Items = new List<SaleItemDto>
                {
                    new SaleItemDto
                    {
                        ProductId = 1,
                        ProductName = "Item",
                        Quantity = 1m,
                        UnitPrice = 1.04m,
                        RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
                    }
                }
            });

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("settings store unavailable"));
        var service = new CheckoutCalculationService(
            mock.Object,
            CreateSettingsMock("true").Object,
            profile.Object);

        var preview = await service.CalculatePreviewAsync(
            72,
            new CheckoutPreviewRequest
            {
                ExchangeRate = 10m,
                Payments = new List<SalePaymentDto>
                {
                    new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 11.00m }
                }
            });

        Assert.Equal(11.00m, preview.TotalBsS);
    }

    [Fact]
    public async Task CalculatePreviewAsync_ProfileReadFailure_WhenSaleIsSingle_SkipsVesRules()
    {
        var mock = CreateSalesServiceMockWithItems(
            73,
            totalUsd: 1.04m,
            rate: 10m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 1.04m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });
        mock.Setup(s => s.GetSaleAsync(73, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = 73,
                TotalUSD = 1.04m,
                AppliedRate = 10m,
                MonetaryMode = "Single",
                SecondaryCurrencyCode = null,
                Items = new List<SaleItemDto>
                {
                    new SaleItemDto
                    {
                        ProductId = 1,
                        ProductName = "Item",
                        Quantity = 1m,
                        UnitPrice = 1.04m,
                        RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
                    }
                }
            });

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("settings store unavailable"));
        var service = new CheckoutCalculationService(
            mock.Object,
            CreateSettingsMock("true").Object,
            profile.Object);

        var preview = await service.CalculatePreviewAsync(
            73,
            new CheckoutPreviewRequest
            {
                ExchangeRate = 10m,
                Payments = new List<SalePaymentDto>
                {
                    new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 10.40m }
                }
            });

        Assert.Equal(10.40m, preview.TotalBsS);
    }

    [Fact]
    public async Task CalculatePreviewAsync_ProfileReadFailure_WhenSaleIsDualWithNullSecondary_MatchesPersistenceVesRules()
    {
        var mock = CreateSalesServiceMockWithItems(
            74,
            totalUsd: 1.04m,
            rate: 10m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Item",
                Quantity = 1m,
                UnitPrice = 1.04m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });
        mock.Setup(s => s.GetSaleAsync(74, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = 74,
                TotalUSD = 1.04m,
                AppliedRate = 10m,
                MonetaryMode = "Dual",
                SecondaryCurrencyCode = null,
                Items = new List<SaleItemDto>
                {
                    new SaleItemDto
                    {
                        ProductId = 1,
                        ProductName = "Item",
                        Quantity = 1m,
                        UnitPrice = 1.04m,
                        RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
                    }
                }
            });

        var profile = new Mock<IMonetaryProfileService>();
        profile.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("settings store unavailable"));
        var service = new CheckoutCalculationService(
            mock.Object,
            CreateSettingsMock("true").Object,
            profile.Object);

        var preview = await service.CalculatePreviewAsync(
            74,
            new CheckoutPreviewRequest
            {
                ExchangeRate = 10m,
                Payments = new List<SalePaymentDto>
                {
                    new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 11.00m }
                }
            });

        Assert.Equal("VES", SalesService.ResolveSecondaryCurrencyForVesRules("Dual", null));
        Assert.True(SalesService.UsesVesCashRules("Dual", null));
        Assert.Equal(11.00m, preview.TotalBsS);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WhenBothDomainsShort_IsNotFullyPaid()
    {
        // Arrange: misma venta efectiva 28.00; pago insuficiente en ambos dominios.
        var mock = CreateSalesServiceMockWithItems(
            62,
            totalUsd: 2.88m,
            rate: 10m,
            new SaleItemDto { ProductId = 1, ProductName = "A", Quantity = 1m, UnitPrice = 1.44m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger },
            new SaleItemDto { ProductId = 2, ProductName = "B", Quantity = 1m, UnitPrice = 1.44m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger });
        var service = new CheckoutCalculationService(mock.Object, CreateSettingsMock("false").Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 10m,
            Payments = new List<SalePaymentDto> { new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 26.00m } }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(62, request);

        // Assert: 0.28 USD y 2.00 Bs.S por debajo del efectivo => no cubierto
        Assert.Equal(28.00m, preview.TotalBsS);
        Assert.Equal(0.28m, preview.RemainingBalanceUSD);
        Assert.Equal(2.00m, preview.RemainingBalanceBsS);
        Assert.False(preview.IsFullyPaid);
    }

    // Vuelto dual: pagar EXACTO el efectivo publicado no devuelve el escalón de la política.
    [Fact]
    public async Task CalculatePreviewAsync_ExactEffectivePayment_ReturnsZeroChange()
    {
        // Arrange: 3 líneas 1.04 USD a tasa 10 con never-down => 11.00 por línea; efectivo 33.00.
        var mock = CreateSalesServiceMockWithItems(
            63,
            totalUsd: 3.12m,
            rate: 10m,
            new SaleItemDto { ProductId = 1, ProductName = "A", Quantity = 1m, UnitPrice = 1.04m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger },
            new SaleItemDto { ProductId = 2, ProductName = "B", Quantity = 1m, UnitPrice = 1.04m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger },
            new SaleItemDto { ProductId = 3, ProductName = "C", Quantity = 1m, UnitPrice = 1.04m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger });
        var service = new CheckoutCalculationService(mock.Object, CreateSettingsMock("true").Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 10m,
            Payments = new List<SalePaymentDto> { new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 33.00m } }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(63, request);

        // Assert: sin vuelto (antes el exceso canónico devolvía el escalón) y ajuste 0.
        Assert.Equal(33.00m, preview.TotalBsS);
        Assert.Equal(0m, preview.ChangeDueUSD);
        Assert.Equal(0m, preview.ChangeDueBsS);
        Assert.Equal(0m, preview.RoundingAdjustment);
        Assert.True(preview.IsFullyPaid);
    }

    [Fact]
    public async Task CalculatePreviewAsync_CustomPriceLine_PreservesApprovedLocalAmountAfterRateChange()
    {
        // Lote 10 (S6): la línea manual conserva el local aprobado (700) aunque el cliente
        // proponga una tasa nueva (100); espeja RecalculateTotalAsync.
        var mock = CreateSalesServiceMockWithItems(
            65,
            totalUsd: 10m,
            rate: 50m,
            new SaleItemDto
            {
                ProductId = 1,
                ProductName = "Manual",
                Quantity = 1m,
                UnitPrice = 10m,
                UnitPriceBsS = 700m,
                IsCustomPrice = true
            });
        var service = new CheckoutCalculationService(mock.Object);

        var preview = await service.CalculatePreviewAsync(65, new CheckoutPreviewRequest
        {
            ExchangeRate = 100m,
            Payments = new List<SalePaymentDto>()
        });

        Assert.Equal(700m, preview.TotalBsS);
    }

    // Vuelto dual: el exceso se mide contra el total EFECTIVO, no contra el canónico.
    [Fact]
    public async Task CalculatePreviewAsync_OverpayAgainstEffective_ReturnsExcessAgainstEffective()
    {
        var mock = CreateSalesServiceMockWithItems(
            64,
            totalUsd: 3.12m,
            rate: 10m,
            new SaleItemDto { ProductId = 1, ProductName = "A", Quantity = 1m, UnitPrice = 1.04m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger },
            new SaleItemDto { ProductId = 2, ProductName = "B", Quantity = 1m, UnitPrice = 1.04m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger },
            new SaleItemDto { ProductId = 3, ProductName = "C", Quantity = 1m, UnitPrice = 1.04m, RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger });
        var service = new CheckoutCalculationService(mock.Object, CreateSettingsMock("true").Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 10m,
            Payments = new List<SalePaymentDto> { new SalePaymentDto { PaymentMethodId = 1, Amount = 0m, AmountBsS = 40.00m } }
        };

        // Act
        var preview = await service.CalculatePreviewAsync(64, request);

        // Assert: vuelto = 40.00 − 33.00 = 7.00 Bs.S (0.70 USD); la fórmula canónica previa
        // devolvía 8.80 Bs.S y regalaba el escalón de la política. El vuelto no es ajuste de
        // redondeo: el residuo tras entregarlo es cero.
        Assert.Equal(7.00m, preview.ChangeDueBsS);
        Assert.Equal(0.70m, preview.ChangeDueUSD);
        Assert.Equal(0m, preview.RoundingAdjustment);
        Assert.True(preview.IsFullyPaid);
    }

    // Audit #1: preview enforces the same tender segregation as CompleteSaleCoreAsync
    // (ArgumentException -> HTTP 400, exact completion messages).
    [Fact]
    public async Task CalculatePreviewAsync_WithCardOverpayOnSaleTotal_ThrowsArgumentExceptionWithExactMessage()
    {
        var mock = CreateSalesServiceMock(saleId: 80, totalUsd: 100m);
        SetupPaymentMethodTenderInfos(mock, new PaymentMethodTenderInfo(3, IsCash: false, RequiresReference: true, Currency: "VES"));
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 3, Amount = 120m }
            }
        };
        SetupRatePassthrough(mock, 80);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CalculatePreviewAsync(80, request));

        Assert.Equal("Los pagos electrónicos y/o Saldo a Favor no pueden exceder el total por pagar de la venta ni generar vuelto en efectivo.", ex.Message);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithWalletOverpayOnSaleTotal_ThrowsArgumentExceptionWithExactMessage()
    {
        var mock = CreateSalesServiceMock(saleId: 81, totalUsd: 100m);
        SetupPaymentMethodTenderInfos(mock);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 0, Amount = 120m, CustomerCreditCurrency = "VES" }
            }
        };
        SetupRatePassthrough(mock, 81);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CalculatePreviewAsync(81, request));

        Assert.Equal("El monto aplicado desde Saldo a Favor no puede exceder el total por pagar de la venta.", ex.Message);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithCashOverpayOnSaleTotal_ReturnsChangeDue()
    {
        var mock = CreateSalesServiceMock(saleId: 82, totalUsd: 100m);
        SetupPaymentMethodTenderInfos(mock, new PaymentMethodTenderInfo(1, IsCash: true, RequiresReference: false, Currency: "USD"));
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 1, Amount = 120m }
            }
        };
        SetupRatePassthrough(mock, 82);

        var preview = await service.CalculatePreviewAsync(82, request);

        Assert.Equal(120m, preview.TotalPaidUSD);
        Assert.Equal(6000m, preview.TotalPaidBsS);
        Assert.Equal(20m, preview.ChangeDueUSD);
        Assert.Equal(1000m, preview.ChangeDueBsS);
        Assert.True(preview.IsFullyPaid);
    }

    // Audit Round 2 (#1): an unknown tender counts as cash ONLY when the whole catalog is
    // empty (legacy compositions). With a populated catalog, a bogus or missing id must
    // mirror completion's non-cash segregation instead of silently yielding change due.
    [Fact]
    public async Task CalculatePreviewAsync_WithUnknownPaymentMethodAndCatalogPresent_ThrowsNonCashMessage()
    {
        var mock = CreateSalesServiceMock(saleId: 83, totalUsd: 100m);
        // The real by-id catalog query returns no row for a bogus id, catalog or not.
        SetupPaymentMethodTenderInfos(mock);
        SetupPaymentMethodCatalogPresence(mock, hasAnyPaymentMethod: true);
        SetupRatePassthrough(mock, 83);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 9999, Amount = 120m }
            }
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CalculatePreviewAsync(83, request));

        Assert.Equal("Los pagos electrónicos y/o Saldo a Favor no pueden exceder el total por pagar de la venta ni generar vuelto en efectivo.", ex.Message);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithMissingPaymentMethodIdAndCatalogPresent_ThrowsNonCashMessage()
    {
        var mock = CreateSalesServiceMock(saleId: 85, totalUsd: 100m);
        SetupPaymentMethodTenderInfos(mock);
        SetupPaymentMethodCatalogPresence(mock, hasAnyPaymentMethod: true);
        SetupRatePassthrough(mock, 85);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                // PaymentMethodId 0 without a wallet currency is a missing tender, not cash.
                new SalePaymentDto { PaymentMethodId = 0, Amount = 120m }
            }
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CalculatePreviewAsync(85, request));

        Assert.Equal("Los pagos electrónicos y/o Saldo a Favor no pueden exceder el total por pagar de la venta ni generar vuelto en efectivo.", ex.Message);
    }

    [Fact]
    public async Task CalculatePreviewAsync_WithUnknownPaymentMethodAndEmptyCatalog_ReturnsChangeDue()
    {
        var mock = CreateSalesServiceMock(saleId: 86, totalUsd: 100m);
        SetupPaymentMethodTenderInfos(mock);
        SetupPaymentMethodCatalogPresence(mock, hasAnyPaymentMethod: false);
        SetupRatePassthrough(mock, 86);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>
            {
                new SalePaymentDto { PaymentMethodId = 9999, Amount = 120m }
            }
        };

        var preview = await service.CalculatePreviewAsync(86, request);

        Assert.Equal(120m, preview.TotalPaidUSD);
        Assert.Equal(6000m, preview.TotalPaidBsS);
        Assert.Equal(20m, preview.ChangeDueUSD);
        Assert.Equal(1000m, preview.ChangeDueBsS);
        Assert.True(preview.IsFullyPaid);
    }

    // Audit Round 2 (#1): a persisted payment backed by a merchandise return is wallet-like
    // for segregation (completion checks SalesReturnId), even though it carries no payment
    // method row and no customer-credit movement.
    [Fact]
    public async Task CalculatePreviewAsync_WithPersistedReturnBackedOverpay_ThrowsWalletMessage()
    {
        var mock = new Mock<ISalesService>();
        mock.Setup(s => s.GetSaleAsync(84, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SaleDto
            {
                Id = 84,
                TotalUSD = 100m,
                AppliedRate = 50m,
                Items = new List<SaleItemDto>(),
                Payments = new List<SalePaymentDto>
                {
                    new SalePaymentDto
                    {
                        PaymentMethodId = 0,
                        Amount = 120m,
                        AmountBsS = 6000m,
                        ExchangeRate = 50m,
                        SalesReturnId = 77
                    }
                }
            });
        SetupPaymentMethodTenderInfos(mock);
        SetupPaymentMethodCatalogPresence(mock, hasAnyPaymentMethod: true);
        SetupRatePassthrough(mock, 84);
        var service = new CheckoutCalculationService(mock.Object);

        var request = new CheckoutPreviewRequest
        {
            ExchangeRate = 50m,
            Payments = new List<SalePaymentDto>()
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CalculatePreviewAsync(84, request));

        Assert.Equal("El monto aplicado desde Saldo a Favor no puede exceder el total por pagar de la venta.", ex.Message);
    }

    [Theory]
    [InlineData(null, 1.00)]
    [InlineData("", 1.00)]
    [InlineData("invalid", 1.00)]
    [InlineData("-1.00", 1.00)]
    [InlineData("0", 0.00)]
    [InlineData("0.50", 0.50)]
    [InlineData("1.00", 1.00)]
    [InlineData("5.00", 5.00)]
    [InlineData("50.00", 50.00)]
    [InlineData("50.01", 1.00)]
    [InlineData("99.99", 1.00)]
    public void ResolveCashBsSSettlementToleranceBsS_ValidatesZeroThroughFiftyBsS_AndFallsBackToDefault(string? raw, decimal expected)
    {
        Assert.Equal(50.00m, CheckoutCalculationService.MaxCheckoutToleranceBsS);
        Assert.Equal(50.00m, CheckoutCalculationService.MaxCashBsSSettlementToleranceBsS);
        Assert.Equal(expected, CheckoutCalculationService.ResolveCashBsSSettlementToleranceBsS(raw));
    }
}
