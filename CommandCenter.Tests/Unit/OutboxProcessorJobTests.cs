using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Backend.API.Jobs;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class OutboxProcessorJobTests
{
    private SalesDbContext CreateInMemoryDbContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;
        return new SalesDbContext(options);
    }

    [Fact]
    public void OutboxProcessorJob_IsRegisteredAsHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHostedService<OutboxProcessorJob>();

        var hostedServices = services.Where(s => s.ServiceType == typeof(IHostedService)).ToList();
        var hasOutboxJob = hostedServices.Any(s => s.ImplementationType == typeof(OutboxProcessorJob));

        Assert.True(hasOutboxJob, "OutboxProcessorJob must be registered as IHostedService.");
    }

    [Fact]
    public async Task OutboxProcessorJob_ProcessesPendingMessage_MarksAsProcessed()
    {
        string dbName = Guid.NewGuid().ToString();
        using var dbContext = CreateInMemoryDbContext(dbName);

        var messageId = Guid.NewGuid();
        var outboxMessage = new OutboxMessage
        {
            Id = messageId,
            EventType = "SaleCompleted",
            Payload = JsonSerializer.Serialize(new { SaleId = 10, InvoiceNumber = 100 }),
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            NextRetryUtc = DateTime.UtcNow.AddSeconds(-10),
            Status = "Pending",
            RetryCount = 0
        };
        dbContext.OutboxMessages.Add(outboxMessage);
        await dbContext.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        services.AddSingleton(CreateHubContext());

        var serviceProvider = services.BuildServiceProvider();
        var logger = new Mock<ILogger<OutboxProcessorJob>>();
        var job = new OutboxProcessorJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), logger.Object);

        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var updated = await verifyContext.OutboxMessages.FindAsync(messageId);
        Assert.NotNull(updated);
        Assert.Equal("Processed", updated.Status);
        Assert.NotNull(updated.ProcessedAtUtc);
        Assert.Null(updated.ErrorMessage);
    }

    [Fact]
    public async Task OutboxProcessorJob_WhenMessageHasInvalidPayload_IncrementsRetryAndAppliesBackoff()
    {
        string dbName = Guid.NewGuid().ToString();
        using var dbContext = CreateInMemoryDbContext(dbName);

        var messageId = Guid.NewGuid();
        // Invalid JSON to trigger deserialization exception in dispatch
        var outboxMessage = new OutboxMessage
        {
            Id = messageId,
            EventType = "SaleCompleted",
            Payload = "INVALID_CORRUPTED_JSON",
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            NextRetryUtc = DateTime.UtcNow.AddSeconds(-5),
            Status = "Pending",
            RetryCount = 1
        };
        dbContext.OutboxMessages.Add(outboxMessage);
        await dbContext.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        services.AddSingleton(CreateHubContext());

        var serviceProvider = services.BuildServiceProvider();
        var logger = new Mock<ILogger<OutboxProcessorJob>>();
        var job = new OutboxProcessorJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), logger.Object);

        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var updated = await verifyContext.OutboxMessages.FindAsync(messageId);
        Assert.NotNull(updated);
        Assert.Equal("Pending", updated.Status);
        Assert.Equal(2, updated.RetryCount);
        Assert.NotNull(updated.ErrorMessage);
        // Exponential backoff for attempt 2: 2^2 = 4 seconds
        Assert.True(updated.NextRetryUtc > DateTime.UtcNow.AddSeconds(2));
    }

    [Fact]
    public async Task OutboxProcessorJob_WhenRetryReachesFive_MovesToDeadLetter()
    {
        string dbName = Guid.NewGuid().ToString();
        using var dbContext = CreateInMemoryDbContext(dbName);

        var messageId = Guid.NewGuid();
        var outboxMessage = new OutboxMessage
        {
            Id = messageId,
            EventType = "SaleCompleted",
            Payload = "CORRUPTED_PAYLOAD_TRIGGERING_FAILURE",
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5),
            NextRetryUtc = DateTime.UtcNow.AddSeconds(-5),
            Status = "Pending",
            RetryCount = 4 // 4 previous retries, this run makes it 5
        };
        dbContext.OutboxMessages.Add(outboxMessage);
        await dbContext.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        services.AddSingleton(CreateHubContext());

        var serviceProvider = services.BuildServiceProvider();
        var logger = new Mock<ILogger<OutboxProcessorJob>>();
        var job = new OutboxProcessorJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), logger.Object);

        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var updated = await verifyContext.OutboxMessages.FindAsync(messageId);
        Assert.NotNull(updated);
        Assert.Equal("DeadLetter", updated.Status);
        Assert.Equal(5, updated.RetryCount);
        Assert.Contains("Falló tras 5 intentos", updated.ErrorMessage);
    }

    [Fact]
    public async Task OutboxProcessorJob_MessageInDispatchingState_IsNotRedispatched_ClosesDoubleDispatchWindow()
    {
        string dbName = Guid.NewGuid().ToString();
        using var dbContext = CreateInMemoryDbContext(dbName);

        // Mensaje recién reclamado por otro worker (Dispatching fresco): NO debe re-despacharse.
        var messageId = Guid.NewGuid();
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = messageId,
            EventType = "SaleCompleted",
            Payload = JsonSerializer.Serialize(new { SaleId = 10, InvoiceNumber = 100 }),
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            DispatchedAtUtc = DateTime.UtcNow.AddSeconds(-10),
            Status = "Dispatching",
            RetryCount = 0
        });
        await dbContext.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        var serviceProvider = services.BuildServiceProvider();
        var job = new OutboxProcessorJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), Mock.Of<ILogger<OutboxProcessorJob>>());

        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var updated = await verifyContext.OutboxMessages.FindAsync(messageId);
        Assert.NotNull(updated);
        Assert.Equal("Dispatching", updated.Status);
        Assert.Equal(0, updated.RetryCount);
        Assert.Null(updated.ProcessedAtUtc);
    }

    [Fact]
    public async Task OutboxProcessorJob_StaleDispatchingMessage_IsReclaimedAndDispatched()
    {
        string dbName = Guid.NewGuid().ToString();
        using var dbContext = CreateInMemoryDbContext(dbName);

        // Claim stale (crash de worker entre commit y estado final): se reclama y despacha.
        var messageId = Guid.NewGuid();
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = messageId,
            EventType = "SaleCompleted",
            Payload = JsonSerializer.Serialize(new { SaleId = 11, InvoiceNumber = 101 }),
            CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5),
            DispatchedAtUtc = DateTime.UtcNow.AddMinutes(-3),
            Status = "Dispatching",
            RetryCount = 0
        });
        await dbContext.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        services.AddSingleton(CreateHubContext());
        var serviceProvider = services.BuildServiceProvider();
        var job = new OutboxProcessorJob(serviceProvider.GetRequiredService<IServiceScopeFactory>(), Mock.Of<ILogger<OutboxProcessorJob>>());

        await job.ProcessPendingMessagesAsync(CancellationToken.None);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var updated = await verifyContext.OutboxMessages.FindAsync(messageId);
        Assert.NotNull(updated);
        Assert.Equal("Processed", updated.Status);
        Assert.NotNull(updated.ProcessedAtUtc);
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

    [Fact]
    public async Task CompleteSaleAsync_WithIdempotencyKey_ReturnsExistingInvoice_WhenAlreadyCompleted()
    {
        string dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        var pm = new PaymentMethod { Id = 1, Name = "Cash USD", IsActive = true, IsCash = true };
        context.PaymentMethods.Add(pm);

        var sale = new Sale
        {
            Id = 55,
            Status = SaleStatus.Completed,
            InvoiceNumber = 777,
            Date = DateTime.UtcNow,
            TotalUSD = 20m,
            TotalBsS = 1000m,
            AppliedRate = 50m
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var mockInv = new Mock<IInventoryService>();
        var mockMed = new Mock<IDomainEventDispatcher>();
        var mockDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();

        var service = new SalesService(context, mockInv.Object, mockMed.Object, mockDrawer.Object, mockSettings.Object);

        var payments = new List<PaymentInfo>
        {
            new PaymentInfo(1, 20m, 1000m, null)
        };

        // Act: call CompleteSaleAsync with idempotency key on already completed sale
        int invoiceNumber = await service.CompleteSaleAsync(
            55,
            50m,
            payments,
            cashierId: 1,
            isPendingPickup: false,
            idempotencyKey: "unique-key-xyz-123");

        // Assert: returns existing invoice number 777 safely without throwing
        Assert.Equal(777, invoiceNumber);

        // Inventory deduction must not happen again
        mockInv.Verify(i => i.UpdateStockAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task PurgeProcessedMessagesAsync_PurgesOldProcessedMessages_AndPreservesPendingFailedAndDeadLetter()
    {
        string dbName = Guid.NewGuid().ToString();
        using var dbContext = CreateInMemoryDbContext(dbName);

        var oldProcessedId = Guid.NewGuid();
        var recentProcessedId = Guid.NewGuid();
        var oldPendingId = Guid.NewGuid();
        var oldFailedId = Guid.NewGuid();
        var oldDeadLetterId = Guid.NewGuid();

        // 1. Mensaje procesado hace 10 días (debe ser purgado)
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = oldProcessedId,
            EventType = "SaleCompleted",
            Payload = "{}",
            Status = "Processed",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-11),
            ProcessedAtUtc = DateTime.UtcNow.AddDays(-10),
            NextRetryUtc = DateTime.UtcNow.AddDays(-11)
        });

        // 2. Mensaje procesado hace 2 días (debe conservarse por retención de 7 días)
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = recentProcessedId,
            EventType = "SaleCompleted",
            Payload = "{}",
            Status = "Processed",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-3),
            ProcessedAtUtc = DateTime.UtcNow.AddDays(-2),
            NextRetryUtc = DateTime.UtcNow.AddDays(-3)
        });

        // 3. Mensaje pendiente antiguo (NUNCA debe ser purgado)
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = oldPendingId,
            EventType = "SaleCompleted",
            Payload = "{}",
            Status = "Pending",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-10),
            NextRetryUtc = DateTime.UtcNow.AddDays(-10)
        });

        // 4. Mensaje fallido antiguo (NUNCA debe ser purgado)
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = oldFailedId,
            EventType = "SaleCompleted",
            Payload = "{}",
            Status = "Failed",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-10),
            ProcessedAtUtc = DateTime.UtcNow.AddDays(-10),
            NextRetryUtc = DateTime.UtcNow.AddDays(-10),
            ErrorMessage = "Error simulado"
        });

        // 5. Mensaje DeadLetter antiguo (NUNCA debe ser purgado)
        dbContext.OutboxMessages.Add(new OutboxMessage
        {
            Id = oldDeadLetterId,
            EventType = "SaleCompleted",
            Payload = "{}",
            Status = "DeadLetter",
            CreatedAtUtc = DateTime.UtcNow.AddDays(-10),
            ProcessedAtUtc = DateTime.UtcNow.AddDays(-10),
            NextRetryUtc = DateTime.UtcNow.AddDays(-10),
            ErrorMessage = "Dead letter"
        });

        await dbContext.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        services.AddLogging();
        var sp = services.BuildServiceProvider();

        var job = new OutboxProcessorJob(sp.GetRequiredService<IServiceScopeFactory>(), Mock.Of<ILogger<OutboxProcessorJob>>());

        // Act: Purgar mensajes procesados con más de 7 días de antigüedad
        int purged = await job.PurgeProcessedMessagesAsync(DateTime.UtcNow.AddDays(-7));

        // Assert: Solo 1 registro debe haber sido eliminado
        Assert.Equal(1, purged);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var remainingMessages = await verifyContext.OutboxMessages.ToListAsync();

        Assert.Equal(4, remainingMessages.Count);
        Assert.DoesNotContain(remainingMessages, m => m.Id == oldProcessedId);
        Assert.Contains(remainingMessages, m => m.Id == recentProcessedId);
        Assert.Contains(remainingMessages, m => m.Id == oldPendingId);
        Assert.Contains(remainingMessages, m => m.Id == oldFailedId);
        Assert.Contains(remainingMessages, m => m.Id == oldDeadLetterId);
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(0, 2)]
    [InlineData(1, 4)]
    [InlineData(2, 8)]
    [InlineData(3, 16)]
    [InlineData(4, 30)]
    [InlineData(10, 30)]
    public void ComputeNextPollDelay_AppliesExponentialBackoffWithCap(int consecutiveIdleTicks, int expectedSeconds)
    {
        Assert.Equal(
            TimeSpan.FromSeconds(expectedSeconds),
            OutboxProcessorJob.ComputeNextPollDelay(consecutiveIdleTicks));
    }

    [Fact]
    public async Task ExecuteAsync_WhenIdle_AppliesExponentialBackoffAndResetsOnNewMessage()
    {
        string dbName = Guid.NewGuid().ToString();
        using (var seedContext = CreateInMemoryDbContext(dbName))
        {
            await seedContext.Database.EnsureCreatedAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => CreateInMemoryDbContext(dbName));
        services.AddSingleton(CreateHubContext());

        using var serviceProvider = services.BuildServiceProvider();
        var recordedDelays = new List<TimeSpan>();
        var messageId = Guid.NewGuid();
        var loopCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task FakeDelayAsync(TimeSpan delay, CancellationToken ct)
        {
            recordedDelays.Add(delay);

            if (recordedDelays.Count == 5)
            {
                // Después de 5 ticks vacíos (4s -> 8s -> 16s -> 30s -> 30s), encolamos un
                // mensaje pendiente para verificar el reset inmediato a MinPollInterval (2s).
                using var enqueueContext = CreateInMemoryDbContext(dbName);
                enqueueContext.OutboxMessages.Add(new OutboxMessage
                {
                    Id = messageId,
                    EventType = "SaleCompleted",
                    Payload = JsonSerializer.Serialize(new { SaleId = 77, InvoiceNumber = 770 }),
                    CreatedAtUtc = DateTime.UtcNow.AddSeconds(-5),
                    NextRetryUtc = DateTime.UtcNow.AddSeconds(-1),
                    Status = OutboxMessage.PendingStatus,
                    RetryCount = 0
                });
                await enqueueContext.SaveChangesAsync(ct);
            }
            else if (recordedDelays.Count >= 6)
            {
                loopCompleted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        }

        var job = new OutboxProcessorJob(
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ILogger<OutboxProcessorJob>>(),
            delayAsync: FakeDelayAsync,
            initialStartupDelay: TimeSpan.Zero);

        using var testTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await job.StartAsync(CancellationToken.None);
        try
        {
            await loopCompleted.Task.WaitAsync(testTimeoutCts.Token);
        }
        finally
        {
            await job.StopAsync(CancellationToken.None);
        }

        Assert.Equal(
            new[]
            {
                TimeSpan.FromSeconds(4),
                TimeSpan.FromSeconds(8),
                TimeSpan.FromSeconds(16),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(2)
            },
            recordedDelays);

        using var verifyContext = CreateInMemoryDbContext(dbName);
        var processed = await verifyContext.OutboxMessages.FindAsync(messageId);
        Assert.NotNull(processed);
        Assert.Equal("Processed", processed.Status);
        Assert.NotNull(processed.ProcessedAtUtc);
        Assert.Null(processed.ErrorMessage);
    }
}

