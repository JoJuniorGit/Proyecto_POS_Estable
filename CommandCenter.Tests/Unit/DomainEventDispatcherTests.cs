using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Startup;
using CommandCenter.Tests.Builders;
using Core.Events;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.EventHandlers;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 14A (S9): lean replacement of MediatR. The dispatcher resolves every registered
/// IDomainEventHandler&lt;TEvent&gt; and runs them sequentially; exceptions propagate and an
/// event with no handlers is a no-op. SaleMadeEvent must still reach the inventory handler.
/// </summary>
public class DomainEventDispatcherTests
{
    private sealed record ProbeEvent(int Value);

    private sealed class RecordingHandler : IDomainEventHandler<ProbeEvent>
    {
        private readonly string _name;
        private readonly List<string> _order;

        public RecordingHandler(string name, List<string> order)
        {
            _name = name;
            _order = order;
        }

        public Task HandleAsync(ProbeEvent domainEvent, CancellationToken cancellationToken = default)
        {
            _order.Add($"{_name}:{domainEvent.Value}");
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingHandler : IDomainEventHandler<ProbeEvent>
    {
        public Task HandleAsync(ProbeEvent domainEvent, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("handler failure");
    }

    [Fact]
    public async Task DispatchAsync_WithMultipleHandlers_InvokesThemSequentiallyInRegistrationOrder()
    {
        var order = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>>(new RecordingHandler("first", order));
        services.AddSingleton<IDomainEventHandler<ProbeEvent>>(new RecordingHandler("second", order));
        using var provider = services.BuildServiceProvider();
        var dispatcher = new DomainEventDispatcher(provider);

        await dispatcher.DispatchAsync(new ProbeEvent(7));

        Assert.Equal(new[] { "first:7", "second:7" }, order);
    }

    [Fact]
    public async Task DispatchAsync_WithoutHandlers_CompletesWithoutThrowing()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();
        var dispatcher = new DomainEventDispatcher(provider);

        await dispatcher.DispatchAsync(new ProbeEvent(1));
    }

    [Fact]
    public async Task DispatchAsync_WhenAHandlerThrows_PropagatesAndStopsRemainingHandlers()
    {
        var order = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton<IDomainEventHandler<ProbeEvent>>(new ThrowingHandler());
        services.AddSingleton<IDomainEventHandler<ProbeEvent>>(new RecordingHandler("second", order));
        using var provider = services.BuildServiceProvider();
        var dispatcher = new DomainEventDispatcher(provider);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => dispatcher.DispatchAsync(new ProbeEvent(2)));

        Assert.Equal("handler failure", ex.Message);
        Assert.Empty(order);
    }

    [Fact]
    public void AddBackendServices_RegistersDomainEventDispatcherAndInventorySaleMadeHandler()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.AddBackendServices(
            "Host=localhost;Port=5432;Database=lote14a_registration;Username=postgres;Password=unused");

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<DomainEventDispatcher>(
            scope.ServiceProvider.GetRequiredService<IDomainEventDispatcher>());
        Assert.Contains(
            scope.ServiceProvider.GetServices<IDomainEventHandler<SaleMadeEvent>>(),
            handler => handler is InventorySaleMadeEventHandler);
    }

    [Fact]
    public async Task DispatchAsync_SaleMadeEvent_ReachesInventorySaleMadeEventHandler()
    {
        using var inventoryDb = TestDatabaseFactory.CreateInventoryDbContext();
        var product = new Core.Entities.Product
        {
            SKU = $"S9-EVT-{Guid.NewGuid():N}"[..20],
            Name = "S9 Event Product",
            StockQuantity = 10m,
            CostPriceUSD = 2m,
            PriceRetailUSD = 5m,
            IsActive = true
        };
        inventoryDb.Products.Add(product);
        await inventoryDb.SaveChangesAsync();

        var admin = new Mock<ICurrentUserService>();
        admin.Setup(user => user.CanMutateCatalog).Returns(true);
        admin.Setup(user => user.UserId).Returns("s9-admin");
        var inventoryService = new InventoryService(inventoryDb, admin.Object);

        var services = new ServiceCollection();
        services.AddSingleton(inventoryDb);
        services.AddSingleton<IInventoryService>(inventoryService);
        services.AddSingleton<IDomainEventHandler<SaleMadeEvent>, InventorySaleMadeEventHandler>();
        using var provider = services.BuildServiceProvider();

        var dispatcher = new DomainEventDispatcher(provider);
        await dispatcher.DispatchAsync(new SaleMadeEvent(
            9101,
            DateTime.UtcNow,
            new[] { new SaleItemSnapshot(product.Id, 2m) }));

        var persisted = await inventoryDb.Products.AsNoTracking().SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(8m, persisted.StockQuantity);
        Assert.True(await inventoryDb.StockMovements.AsNoTracking().AnyAsync(movement => movement.SaleId == 9101));
    }
}
