using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Backend.API.Jobs;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Lote 12 (S9/S10): TTL configurado y purga por lotes con DateTime.UtcNow.</summary>
public class Lote12IdempotencyTtlTests
{
    [Fact]
    public async Task AddIdempotentRequestRecord_UsesTheProvidedTtl()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var before = DateTime.UtcNow;

        context.AddIdempotentRequestRecord("key-ttl", new byte[] { 1 }, "/api/test", "{}", null, TimeSpan.FromHours(2));
        await context.SaveChangesAsync();

        var record = await context.IdempotentRequests.AsNoTracking().SingleAsync();
        Assert.InRange(record.ExpiresAtUtc, before.AddHours(2).AddSeconds(-5), before.AddHours(2).AddSeconds(30));
    }

    [Fact]
    public void SalesService_ReceivesConfiguredIdempotencyTtl()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = new SalesService(
            context,
            new Mock<IInventoryService>().Object,
            Mock.Of<IDomainEventDispatcher>(),
            new Mock<ICashDrawerService>().Object,
            new Mock<ISystemSettingsService>().Object,
            idempotencyTtl: new IdempotencyTtl(TimeSpan.FromHours(3)));

        var field = typeof(SalesService).GetField("_idempotencyTtl", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        Assert.Equal(TimeSpan.FromHours(3), (TimeSpan)field!.GetValue(service)!);
    }

    [Fact]
    public async Task IdempotencyCleanupJob_DeletesExpiredAndLegacyRowsUsingConfiguredTtl()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlite(connection)
            .Options;

        using (var bootstrap = new SalesDbContext(options))
        {
            await bootstrap.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            bootstrap.IdempotentRequests.AddRange(
                new IdempotentRequest
                {
                    Key = "expired-1",
                    RequestPath = "/api/a",
                    PayloadHash = new byte[] { 1 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-30),
                    ExpiresAtUtc = now.AddMinutes(-5)
                },
                new IdempotentRequest
                {
                    Key = "expired-2",
                    RequestPath = "/api/b",
                    PayloadHash = new byte[] { 2 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-40),
                    ExpiresAtUtc = now.AddMinutes(-1)
                },
                // Legacy: ExpiresAtUtc still in the future, but older than the configured TTL.
                new IdempotentRequest
                {
                    Key = "legacy-old",
                    RequestPath = "/api/c",
                    PayloadHash = new byte[] { 3 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddHours(-3),
                    ExpiresAtUtc = now.AddHours(10)
                },
                new IdempotentRequest
                {
                    Key = "valid",
                    RequestPath = "/api/d",
                    PayloadHash = new byte[] { 4 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-5),
                    ExpiresAtUtc = now.AddHours(5)
                });
            await bootstrap.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Idempotency:TtlHours"] = "1" })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new SalesDbContext(options));
        var provider = services.BuildServiceProvider();

        var job = new IdempotencyCleanupJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<IdempotencyCleanupJob>>(),
            configuration);

        int purged = await job.RunCleanupCycleAsync();

        Assert.Equal(3, purged);

        using var verify = new SalesDbContext(options);
        var remaining = await verify.IdempotentRequests.AsNoTracking().Select(r => r.Key).ToListAsync();
        Assert.Equal(new[] { "valid" }, remaining);
    }
}
