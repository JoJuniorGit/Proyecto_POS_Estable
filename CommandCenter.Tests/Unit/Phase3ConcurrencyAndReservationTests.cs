using System;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class Phase3ConcurrencyAndReservationTests
{
    private SalesDbContext CreateInMemorySalesDbContext()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new SalesDbContext(options);
    }

    [Fact]
    public async Task CashDrawerService_OpenSession_WhenAlreadyOpen_ThrowsInvalidOperationException()
    {
        using var context = CreateInMemorySalesDbContext();
        var service = new CashDrawerService(context);

        var session1 = await service.OpenSessionAsync(100m, 60m);
        Assert.NotNull(session1);
        Assert.Equal(CashDrawerStatus.Open, session1.Status);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await service.OpenSessionAsync(50m, 60m);
        });

        Assert.Contains("sesión de caja activa", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CashDrawerService_GetOrCreateActiveSession_ReturnsExistingSessionWithoutDuplication()
    {
        using var context = CreateInMemorySalesDbContext();
        var service = new CashDrawerService(context);

        var session1 = await service.GetOrCreateActiveSessionAsync(60m);
        var session2 = await service.GetOrCreateActiveSessionAsync(60m);

        Assert.Equal(session1.Id, session2.Id);
        var openSessions = await context.CashDrawerSessions.CountAsync(s => s.Status == CashDrawerStatus.Open);
        Assert.Equal(1, openSessions);
    }

    [Fact]
    public async Task Customer_CreateCustomer_WithDuplicateCedulaOrRif_ThrowsInvalidOperationException()
    {
        using var context = CreateInMemorySalesDbContext();
        var service = new SalesService(context, null!, null!, null!, null!);

        var request1 = new CreateCustomerDto
        {
            CedulaOrRif = "V-20111222",
            Name = "Cliente Juan Perez",
            CreditLimitUSD = 100m
        };

        var created1 = await service.CreateCustomerAsync(request1);
        Assert.NotNull(created1);

        var request2 = new CreateCustomerDto
        {
            CedulaOrRif = "v-20111222 ",
            Name = "Cliente Juan Duplicado",
            CreditLimitUSD = 50m
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await service.CreateCustomerAsync(request2);
        });

        Assert.Contains("Ya existe un cliente registrado", ex.Message);
    }
}
