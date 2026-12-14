using Backend.API.Controllers;
using Backend.API.DTOs;
using Backend.API.Metrics;
using Backend.API.Services;
using Core.Interfaces;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class HealthProbeCacheTests
{
    [Fact]
    public async Task CheckHealthAsync_RepeatedHealthyWithinTtl_InvokesDatabaseProbeOnce()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new HealthProbeCache(timeProvider, TimeSpan.FromSeconds(5));
        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.Setup(p => p.CanConnectAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var controller = CreateController(salesProbe.Object, cache);

        var first = Assert.IsType<OkObjectResult>(await controller.CheckHealthAsync());
        timeProvider.Advance(TimeSpan.FromSeconds(4));
        var second = Assert.IsType<OkObjectResult>(await controller.CheckHealthAsync());

        var firstDto = Assert.IsType<HealthStatusDto>(first.Value);
        var secondDto = Assert.IsType<HealthStatusDto>(second.Value);
        Assert.Equal("Healthy", firstDto.Status);
        Assert.Equal("Healthy", secondDto.Status);
        salesProbe.Verify(p => p.CanConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CheckHealthAsync_AfterTtlExpires_ReExecutesDatabaseProbe()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new HealthProbeCache(timeProvider, TimeSpan.FromSeconds(5));
        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.Setup(p => p.CanConnectAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var controller = CreateController(salesProbe.Object, cache);

        await controller.CheckHealthAsync();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await controller.CheckHealthAsync();

        salesProbe.Verify(p => p.CanConnectAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CheckHealthAsync_UnhealthyProbe_IsNeverCachedAndInvalidatesPreviousHealthy()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new HealthProbeCache(timeProvider, TimeSpan.FromSeconds(5));
        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.SetupSequence(p => p.CanConnectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .ReturnsAsync(false)
            .ReturnsAsync(true);
        var controller = CreateController(salesProbe.Object, cache);

        // Prime cache with Healthy, then expire TTL so Unhealthy probe runs and invalidates.
        Assert.IsType<OkObjectResult>(await controller.CheckHealthAsync());
        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var unhealthy = Assert.IsType<ObjectResult>(await controller.CheckHealthAsync());
        Assert.Equal(503, unhealthy.StatusCode);
        Assert.Equal("Unhealthy", Assert.IsType<HealthStatusDto>(unhealthy.Value).Status);
        Assert.False(cache.IsHealthyCached());

        // Subsequent request immediately probes again instead of serving stale cache.
        var recovered = Assert.IsType<OkObjectResult>(await controller.CheckHealthAsync());
        Assert.Equal("Healthy", Assert.IsType<HealthStatusDto>(recovered.Value).Status);
        salesProbe.Verify(p => p.CanConnectAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task CheckHealthAsync_ProbeException_IsNeverCachedAndInvalidatesActiveHealthyEntry()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new HealthProbeCache(timeProvider, TimeSpan.FromSeconds(5));
        cache.RecordHealthy();
        Assert.True(cache.IsHealthyCached());

        timeProvider.Advance(TimeSpan.FromSeconds(5));

        var salesProbe = new Mock<ISalesHealthProbe>();
        salesProbe.Setup(p => p.CanConnectAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection failed"));
        var controller = CreateController(salesProbe.Object, cache);

        cache.RecordHealthy();
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        var result = Assert.IsType<ObjectResult>(await controller.CheckHealthAsync());

        Assert.Equal(503, result.StatusCode);
        Assert.Equal("Unhealthy", Assert.IsType<HealthStatusDto>(result.Value).Status);
        Assert.False(cache.IsHealthyCached());
    }

    [Fact]
    public async Task CheckHealthAsync_WhenStartupNotReady_NeverBypassesStartingEvenWithHealthyCache()
    {
        var timeProvider = new ManualTimeProvider();
        var cache = new HealthProbeCache(timeProvider, TimeSpan.FromSeconds(5));
        cache.RecordHealthy();

        var salesProbe = new Mock<ISalesHealthProbe>();
        var controller = CreateController(salesProbe.Object, cache, isStartupReady: () => false);

        var result = Assert.IsType<ObjectResult>(await controller.CheckHealthAsync());

        Assert.Equal(503, result.StatusCode);
        Assert.Equal("Starting", Assert.IsType<HealthStatusDto>(result.Value).Status);
        salesProbe.Verify(p => p.CanConnectAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void HealthController_ActivatorFactory_ResolvesWithHealthProbeCacheAndDefaultReadinessHook()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Mock.Of<ISalesHealthProbe>());
        services.AddScoped(_ => Mock.Of<IInventoryHealthProbe>());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);
        services.AddSingleton(env.Object);
        services.AddSingleton<RequestMetricsRegistry>();
        services.AddSingleton<IHealthProbeCache, HealthProbeCache>();

        using var provider = services.BuildServiceProvider();
        var factory = ActivatorUtilities.CreateFactory(typeof(HealthController), Type.EmptyTypes);
        var controller = factory(provider, null);

        Assert.IsType<HealthController>(controller);
    }

    private static HealthController CreateController(
        ISalesHealthProbe salesProbe,
        IHealthProbeCache cache,
        Func<bool>? isStartupReady = null)
    {
        var inventoryProbe = new Mock<IInventoryHealthProbe>();
        var config = new ConfigurationBuilder().Build();
        var env = new Mock<IWebHostEnvironment>();
        env.SetupGet(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);

        return new HealthController(
            salesProbe,
            inventoryProbe.Object,
            config,
            env.Object,
            new RequestMetricsRegistry(),
            settingsService: null,
            tlsCertificateInfo: null,
            probeCache: cache,
            isStartupReady: isStartupReady ?? (() => true));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _timestampTicks = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Volatile.Read(ref _timestampTicks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _timestampTicks, delta.Ticks);
    }
}
