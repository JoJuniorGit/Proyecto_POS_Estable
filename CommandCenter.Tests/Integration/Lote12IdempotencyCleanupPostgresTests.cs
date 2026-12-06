using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Backend.API.Jobs;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>Lote 12 (S9/S10): purga de idempotencia con parámetro DateTime.UtcNow y SKIP LOCKED.</summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote12IdempotencyCleanupPostgresTests
{
    [Fact]
    public async Task Cleanup_PurgesExpiredRowsInPostgres()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync();

        await using (var seed = database.CreateSalesDbContext())
        {
            var now = DateTime.UtcNow;
            seed.IdempotentRequests.AddRange(
                new IdempotentRequest
                {
                    Key = "pg-expired-1",
                    RequestPath = "/api/a",
                    PayloadHash = new byte[] { 1 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddHours(-2),
                    ExpiresAtUtc = now.AddMinutes(-30)
                },
                new IdempotentRequest
                {
                    Key = "pg-expired-2",
                    RequestPath = "/api/b",
                    PayloadHash = new byte[] { 2 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddHours(-2),
                    ExpiresAtUtc = now.AddMinutes(-10)
                },
                new IdempotentRequest
                {
                    Key = "pg-valid",
                    RequestPath = "/api/c",
                    PayloadHash = new byte[] { 3 },
                    StatusCode = 200,
                    ResponseBody = "{}",
                    CreatedAtUtc = now.AddMinutes(-10),
                    ExpiresAtUtc = now.AddHours(5)
                });
            await seed.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Idempotency:TtlHours"] = "1" })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<Sales.Module.Data.SalesDbContext>(options =>
            options.UseNpgsql(database.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(3)));
        using var provider = services.BuildServiceProvider();

        var job = new IdempotencyCleanupJob(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ILogger<IdempotencyCleanupJob>>(),
            configuration);

        int purged = await job.RunCleanupCycleAsync();

        Assert.Equal(2, purged);

        await using var verify = database.CreateSalesDbContext();
        var remaining = await verify.IdempotentRequests.AsNoTracking().Select(r => r.Key).ToListAsync();
        Assert.Equal(new[] { "pg-valid" }, remaining);
    }
}
