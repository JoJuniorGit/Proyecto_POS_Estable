using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Backend.API.Jobs;
using Core.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Data;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Lote 12 (S8/S10): poison pills, EventType desconocido y claims Dispatching vencidos.</summary>
public class Lote12OutboxDeadLetterTests
{
    [Fact]
    public async Task UnknownEventType_IsRetriedAndMovedToDeadLetterAtMax()
    {
        string dbName = Guid.NewGuid().ToString();
        var messageId = Guid.NewGuid();

        using (var seed = CreateContext(dbName))
        {
            seed.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                EventType = "EventoDesconocido",
                Payload = "{}",
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                NextRetryUtc = DateTime.UtcNow.AddSeconds(-5),
                Status = "Pending",
                RetryCount = 4
            });
            await seed.SaveChangesAsync();
        }

        var job = CreateJob(dbName, withHub: true);
        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verify = CreateContext(dbName);
        var message = await verify.OutboxMessages.SingleAsync(m => m.Id == messageId);
        Assert.Equal("DeadLetter", message.Status);
        Assert.Equal(5, message.RetryCount);
        Assert.Contains("EventType desconocido", message.ErrorMessage);
    }

    [Fact]
    public async Task MissingHubContext_DoesNotMarkProcessed_AndRetries()
    {
        string dbName = Guid.NewGuid().ToString();
        var messageId = Guid.NewGuid();

        using (var seed = CreateContext(dbName))
        {
            seed.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                EventType = "SaleCompleted",
                Payload = JsonSerializer.Serialize(new { SaleId = 10 }),
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1),
                NextRetryUtc = DateTime.UtcNow.AddSeconds(-5),
                Status = "Pending",
                RetryCount = 0
            });
            await seed.SaveChangesAsync();
        }

        var job = CreateJob(dbName, withHub: false);
        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verify = CreateContext(dbName);
        var message = await verify.OutboxMessages.SingleAsync(m => m.Id == messageId);
        Assert.Equal("Pending", message.Status);
        Assert.Equal(1, message.RetryCount);
        Assert.Null(message.ProcessedAtUtc);
    }

    [Fact]
    public async Task ExpiredDispatchingClaim_AtMaxRetries_IsDeadLetteredWithoutRedispatch()
    {
        string dbName = Guid.NewGuid().ToString();
        var messageId = Guid.NewGuid();

        using (var seed = CreateContext(dbName))
        {
            seed.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                EventType = "SaleCompleted",
                Payload = JsonSerializer.Serialize(new { SaleId = 11 }),
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                DispatchedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                Status = "Dispatching",
                RetryCount = 4
            });
            await seed.SaveChangesAsync();
        }

        var job = CreateJob(dbName, withHub: true);
        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verify = CreateContext(dbName);
        var message = await verify.OutboxMessages.SingleAsync(m => m.Id == messageId);
        Assert.Equal("DeadLetter", message.Status);
        Assert.Equal(5, message.RetryCount);
        Assert.Null(message.ProcessedAtUtc);
    }

    [Fact]
    public async Task ExpiredDispatchingClaim_BelowMax_IncrementsRetryAndDispatches()
    {
        string dbName = Guid.NewGuid().ToString();
        var messageId = Guid.NewGuid();

        using (var seed = CreateContext(dbName))
        {
            seed.OutboxMessages.Add(new OutboxMessage
            {
                Id = messageId,
                EventType = "SaleCompleted",
                Payload = JsonSerializer.Serialize(new { SaleId = 12 }),
                CreatedAtUtc = DateTime.UtcNow.AddMinutes(-10),
                DispatchedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                Status = "Dispatching",
                RetryCount = 0
            });
            await seed.SaveChangesAsync();
        }

        var job = CreateJob(dbName, withHub: true);
        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verify = CreateContext(dbName);
        var message = await verify.OutboxMessages.SingleAsync(m => m.Id == messageId);
        Assert.Equal("Processed", message.Status);
        Assert.Equal(1, message.RetryCount);
        Assert.NotNull(message.ProcessedAtUtc);
    }

    private static SalesDbContext CreateContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new SalesDbContext(options);
    }

    private static OutboxProcessorJob CreateJob(string dbName, bool withHub)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateContext(dbName));
        if (withHub)
        {
            services.AddSingleton(CreateHubContext());
        }

        var provider = services.BuildServiceProvider();
        return new OutboxProcessorJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ILogger<OutboxProcessorJob>>());
    }

    private static IHubContext<ExchangeRateHub> CreateHubContext()
    {
        var hubContext = new Mock<IHubContext<ExchangeRateHub>>();
        var clients = new Mock<IHubClients>();
        var proxy = new Mock<IClientProxy>();
        hubContext.SetupGet(context => context.Clients).Returns(clients.Object);
        clients.Setup(group => group.Group(It.IsAny<string>())).Returns(proxy.Object);
        clients.Setup(group => group.All).Returns(proxy.Object);
        return hubContext.Object;
    }
}
