using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Backend.API.Services;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ExchangeRateDirtyRetryTests
{
    private static (Mock<IHubContext<ExchangeRateHub>> HubContext, Mock<IClientProxy> AllProxy, Mock<IClientProxy> GroupProxy) CreateHubMocks()
    {
        var hubContextMock = new Mock<IHubContext<ExchangeRateHub>>();
        var hubClientsMock = new Mock<IHubClients>();
        var allProxyMock = new Mock<IClientProxy>();
        var groupProxyMock = new Mock<IClientProxy>();

        hubContextMock.Setup(h => h.Clients).Returns(hubClientsMock.Object);
        hubClientsMock.Setup(c => c.All).Returns(allProxyMock.Object);
        hubClientsMock.Setup(c => c.Group(ExchangeRateHub.NonDriverGroup)).Returns(groupProxyMock.Object);

        return (hubContextMock, allProxyMock, groupProxyMock);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenCleanAndUnchanged_IsNoOpWithoutRecalculationOrBroadcast()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext("DirtyRetry_Clean_" + Guid.NewGuid());
        var (hubContextMock, allProxyMock, groupProxyMock) = CreateHubMocks();
        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        var state = new ExchangeRateRecalculationState();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var service = new ExchangeRateWriteService(
            context,
            inventoryMock.Object,
            state,
            salesMock.Object,
            hubContextMock.Object);

        var first = await service.UpsertRateAsync(100m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Updated, first.Outcome);
        Assert.True(first.Changed);
        Assert.False(state.IsDirty);

        var second = await service.UpsertRateAsync(100m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, second.Outcome);
        Assert.False(second.Changed);
        Assert.False(state.IsDirty);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Once);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(100m, It.IsAny<CancellationToken>()), Times.Once);
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenRecalculateOnHoldSalesThrows_MarksDirtyAndRetriesOnNextSameRateSync()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext("DirtyRetry_SalesFail_" + Guid.NewGuid());
        var (hubContextMock, allProxyMock, groupProxyMock) = CreateHubMocks();
        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        salesMock
            .SetupSequence(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated held-sale recalculation failure"))
            .ReturnsAsync(2);

        var state = new ExchangeRateRecalculationState();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var firstService = new ExchangeRateWriteService(
            context,
            inventoryMock.Object,
            state,
            salesMock.Object,
            hubContextMock.Object);

        var firstResult = await firstService.UpsertRateAsync(105.50m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Updated, firstResult.Outcome);
        Assert.True(firstResult.Changed);

        var saved = await context.ExchangeRateHistory.AsNoTracking().SingleAsync();
        Assert.Equal(105.50m, saved.Rate);
        Assert.True(state.IsDirty);
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);

        // Next sync arrives from a new scope/instance with the same rate.
        var retryService = new ExchangeRateWriteService(
            context,
            inventoryMock.Object,
            state,
            salesMock.Object,
            hubContextMock.Object);

        var retryResult = await retryService.UpsertRateAsync(105.50m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, retryResult.Outcome);
        Assert.False(state.IsDirty);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Exactly(2));
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(105.50m, It.IsAny<CancellationToken>()), Times.Exactly(2));
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.Is<object?[]>(args => args != null && args.Length == 1 && (decimal)args[0]! == 105.50m), It.IsAny<CancellationToken>()), Times.Once);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);

        // Subsequent same-rate sync is once again a clean no-op.
        var thirdResult = await retryService.UpsertRateAsync(105.50m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, thirdResult.Outcome);
        Assert.False(state.IsDirty);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Exactly(2));
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenSignalRBroadcastThrows_MarksDirtyAndRetriesOnNextSameRateSync()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext("DirtyRetry_SignalRFail_" + Guid.NewGuid());
        var (hubContextMock, allProxyMock, groupProxyMock) = CreateHubMocks();
        allProxyMock
            .SetupSequence(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated SignalR failure"))
            .Returns(Task.CompletedTask);
        groupProxyMock
            .Setup(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        var state = new ExchangeRateRecalculationState();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var service = new ExchangeRateWriteService(
            context,
            inventoryMock.Object,
            state,
            salesMock.Object,
            hubContextMock.Object);

        var firstResult = await service.UpsertRateAsync(110.25m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Updated, firstResult.Outcome);
        Assert.True(firstResult.Changed);

        var saved = await context.ExchangeRateHistory.AsNoTracking().SingleAsync();
        Assert.Equal(110.25m, saved.Rate);

        Assert.True(state.IsDirty);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);

        var retryResult = await service.UpsertRateAsync(110.25m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, retryResult.Outcome);
        Assert.False(state.IsDirty);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Exactly(2));
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(110.25m, It.IsAny<CancellationToken>()), Times.Exactly(2));
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);

        // Next sync with clean state is a no-op.
        var thirdResult = await service.UpsertRateAsync(110.25m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, thirdResult.Outcome);
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenDirty_EarlyReturnsAndFutureDatesDoNotRecalculateOrClearDirty()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext("DirtyRetry_EarlyReturns_" + Guid.NewGuid());
        var today = TimeZoneHelper.GetVenezuelaDate();
        var tomorrow = today.AddDays(1);

        context.ExchangeRateHistory.AddRange(
            new ExchangeRateHistory { Date = today, Rate = 100m, IsManualOverride = true, UpdatedAt = DateTime.UtcNow },
            new ExchangeRateHistory { Date = tomorrow, Rate = 102m, IsManualOverride = false, UpdatedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();

        var (hubContextMock, allProxyMock, groupProxyMock) = CreateHubMocks();
        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        var state = new ExchangeRateRecalculationState();
        state.MarkDirty();

        var service = new ExchangeRateWriteService(
            context,
            inventoryMock.Object,
            state,
            salesMock.Object,
            hubContextMock.Object);

        var protectedResult = await service.UpsertRateAsync(100m, today, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.ManualOverrideProtected, protectedResult.Outcome);
        Assert.True(state.IsDirty);

        var invalidResult = await service.UpsertRateAsync(0m, today, isManualOverride: true);
        Assert.Equal(ExchangeRateWriteOutcome.InvalidRate, invalidResult.Outcome);
        Assert.True(state.IsDirty);

        var futureUnchanged = await service.UpsertRateAsync(102m, tomorrow, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, futureUnchanged.Outcome);
        Assert.True(state.IsDirty);

        var spikeRejected = await service.UpsertRateAsync(150m, tomorrow, isManualOverride: false);
        Assert.Equal(ExchangeRateWriteOutcome.SpikeRejected, spikeRejected.Outcome);
        Assert.True(state.IsDirty);

        inventoryMock.Verify(i => i.InvalidateTodayExchangeRateCache(), Times.Never);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()), Times.Never);
        allProxyMock.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
        groupProxyMock.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);

        // Manual override with the same rate on today recovers and clears the dirty flag.
        var recovered = await service.UpsertRateAsync(100m, today, isManualOverride: true);
        Assert.Equal(ExchangeRateWriteOutcome.Unchanged, recovered.Outcome);
        Assert.False(state.IsDirty);
        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(100m, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DiContainer_SharesSingletonRecalculationStateAcrossScopedWriteServices()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext("DirtyRetry_DiScopes_" + Guid.NewGuid());
        var (hubContextMock, allProxyMock, groupProxyMock) = CreateHubMocks();
        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        salesMock
            .SetupSequence(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Transient failure"))
            .ReturnsAsync(1);

        var services = new ServiceCollection();
        services.AddSingleton<InventoryDbContext>(context);
        services.AddSingleton<IInventoryService>(inventoryMock.Object);
        services.AddSingleton<ISalesService>(salesMock.Object);
        services.AddSingleton<IHubContext<ExchangeRateHub>>(hubContextMock.Object);
        services.AddSingleton<IExchangeRateRecalculationState, ExchangeRateRecalculationState>();
        services.AddScoped<IExchangeRateWriteService, ExchangeRateWriteService>();

        using var provider = services.BuildServiceProvider();
        var state = provider.GetRequiredService<IExchangeRateRecalculationState>();
        var today = TimeZoneHelper.GetVenezuelaDate();

        using (var scope1 = provider.CreateScope())
        {
            var svc1 = scope1.ServiceProvider.GetRequiredService<IExchangeRateWriteService>();
            var first = await svc1.UpsertRateAsync(200m, today, isManualOverride: false);
            Assert.Equal(ExchangeRateWriteOutcome.Updated, first.Outcome);
            Assert.True(first.Changed);
            Assert.True(state.IsDirty);
            allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
            groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        var persisted = await context.ExchangeRateHistory.AsNoTracking().SingleAsync();
        Assert.Equal(200m, persisted.Rate);

        using (var scope2 = provider.CreateScope())
        {
            var svc2 = scope2.ServiceProvider.GetRequiredService<IExchangeRateWriteService>();
            var retry = await svc2.UpsertRateAsync(200m, today, isManualOverride: false);
            Assert.Equal(ExchangeRateWriteOutcome.Unchanged, retry.Outcome);
            Assert.False(state.IsDirty);
        }

        using (var scope3 = provider.CreateScope())
        {
            var svc3 = scope3.ServiceProvider.GetRequiredService<IExchangeRateWriteService>();
            var steady = await svc3.UpsertRateAsync(200m, today, isManualOverride: false);
            Assert.Equal(ExchangeRateWriteOutcome.Unchanged, steady.Outcome);
            Assert.False(state.IsDirty);
        }

        salesMock.Verify(s => s.RecalculateOnHoldSalesAsync(200m, It.IsAny<CancellationToken>()), Times.Exactly(2));
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpsertRateAsync_WhenPropagationIsCanceled_MarksDirtyAndRethrowsCancellation()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext("DirtyRetry_Canceled_" + Guid.NewGuid());
        var (hubContextMock, allProxyMock, groupProxyMock) = CreateHubMocks();
        var inventoryMock = new Mock<IInventoryService>();
        var salesMock = new Mock<ISalesService>();
        using var cts = new CancellationTokenSource();
        salesMock
            .Setup(s => s.RecalculateOnHoldSalesAsync(It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .Callback(() => cts.Cancel())
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var state = new ExchangeRateRecalculationState();
        var today = TimeZoneHelper.GetVenezuelaDate();

        var service = new ExchangeRateWriteService(
            context,
            inventoryMock.Object,
            state,
            salesMock.Object,
            hubContextMock.Object);

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            service.UpsertRateAsync(115.25m, today, isManualOverride: false, cancellationToken: cts.Token));

        var saved = await context.ExchangeRateHistory.AsNoTracking().SingleAsync();
        Assert.Equal(115.25m, saved.Rate);
        Assert.True(state.IsDirty);
        allProxyMock.Verify(p => p.SendCoreAsync("ReceiveRateUpdate", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
        groupProxyMock.Verify(p => p.SendCoreAsync("OnHoldSalesUpdated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
