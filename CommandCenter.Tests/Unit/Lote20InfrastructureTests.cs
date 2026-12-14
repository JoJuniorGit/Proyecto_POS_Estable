using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Metrics;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Core.Services;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 20: la expiración TLS se publica desde el certificado ya cargado (sin releer la ruta de
/// Kestrel) y la tasa del día se lee fresca tras guardarla, aunque exista una caché compartida
/// con una lectura anterior.
/// </summary>
public class Lote20InfrastructureTests
{
    [Fact]
    public async Task HealthDetails_PublishesCertExpiryFromTlsInfo_WithoutKestrelPath()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=commandcenter-lote20",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(30));
        var tlsInfo = new TlsCertificateInfo(certificate);

        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.Setup(p => p.GetMigrationStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((5, 0));
        var inventoryProbe = new Mock<IInventoryHealthProbe>();
        inventoryProbe.Setup(p => p.GetTodayRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);
        inventoryProbe.Setup(p => p.GetLatestRateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);

        var configuration = new ConfigurationBuilder().Build();
        var environment = new Mock<IWebHostEnvironment>();
        environment.SetupGet(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);

        var controller = new HealthController(
            salesProbe.Object,
            inventoryProbe.Object,
            configuration,
            environment.Object,
            new RequestMetricsRegistry(),
            settingsService: null,
            tlsCertificateInfo: tlsInfo);

        var result = await controller.GetDetailsAsync();
        var dto = Assert.IsType<HealthDetailsDto>(Assert.IsType<OkObjectResult>(result).Value);

        Assert.NotNull(dto.CertExpiryUtc);
        Assert.Equal(certificate.NotAfter.ToUniversalTime(), dto.CertExpiryUtc);
    }

    [Fact]
    public async Task ExchangeRateToday_AfterSave_ReturnsNewRateImmediately_WithSharedCache()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var settings = new SystemSettingsService(context, cache);
        var inventory = new InventoryService(context, cache: cache);
        var writeService = new ExchangeRateWriteService(context, inventory, new ExchangeRateRecalculationState());

        var yesterday = Core.Helpers.TimeZoneHelper.GetVenezuelaDate().AddDays(-1);
        context.ExchangeRateHistory.Add(new ExchangeRateHistory
        {
            Date = yesterday,
            Rate = 800m,
            UpdatedAt = DateTime.UtcNow.AddDays(-1)
        });
        await context.SaveChangesAsync();

        Assert.Equal(800m, await inventory.GetTodayExchangeRateAsync());

        await writeService.UpsertTodayRateAsync(806.50m);

        var controller = new ExchangeRateController(
            new ExchangeRateHistoryService(context),
            writeService,
            new TimeZoneProvider(settings),
            new Mock<ICurrentUserService>().Object);

        var result = await controller.GetTodayAsync();
        var dto = Assert.IsType<ExchangeRateTodayResponseDto>(
            Assert.IsType<OkObjectResult>(result).Value);

        Assert.Equal(806.50m, dto.Value);
        Assert.Equal(806.50m, await inventory.GetTodayExchangeRateAsync());
    }
}
