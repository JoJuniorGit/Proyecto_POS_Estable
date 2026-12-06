using System;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Services;
using Core.Entities;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 10 (S4/S5/S11) contra PostgreSQL 18 real: el indice de dedupe debe colisionar con
/// SaleId NULL (NULLS NOT DISTINCT), el contador de PIN fallidos debe incrementarse de forma
/// atomica bajo concurrencia y el lookup de supervisor no debe interpretar wildcards.
/// </summary>
[Collection(PostgresRealCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class Lote10AuthorizationHardeningPostgresTests
{
    private static AuthorizationRequest PendingRequest(int requestedByUserId = 70) => new()
    {
        ActionType = AuthorizationActionType.ManualPriceOverride,
        SaleId = null,
        RequestedByUserId = requestedByUserId,
        RequestedByName = "Cajero 70",
        Status = AuthorizationStatus.Pending,
        ContextJson = "{}",
        ContextHash = new string('a', 64),
        CreatedAt = DateTime.UtcNow,
        ExpiresAt = DateTime.UtcNow.AddMinutes(5)
    };

    [Fact]
    public async Task PendingDedupeIndex_TreatsNullSaleAsEqual_UsesNullsNotDistinct()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        await using var db = database.CreateSalesDbContext();

        db.AuthorizationRequests.Add(PendingRequest());
        await db.SaveChangesAsync();

        db.AuthorizationRequests.Add(PendingRequest());
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal("23505", postgres.SqlState);
    }

    [Fact]
    public async Task ResolveLocalAsync_FiveParallelWrongPins_AtomicallyLocksAccount()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        int requestId;
        await using (var seed = database.CreateSalesDbContext())
        {
            seed.Users.Add(new User
            {
                Id = 80,
                Cedula = "V-00000080",
                Name = "Supervisor 80",
                Username = "usuario80",
                FullName = "Supervisor 80",
                Role = UserRole.Admin,
                IsActive = true,
                PasswordHash = Core.Security.PasswordHasher.HashPassword("ClaveCorrecta123!")
            });
            var request = PendingRequest();
            seed.AuthorizationRequests.Add(request);
            await seed.SaveChangesAsync();
            requestId = request.Id;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var db = database.CreateSalesDbContext();
            var service = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            return await service.ResolveLocalAsync(requestId, "usuario80", "clave-incorrecta");
        }));

        Assert.All(results, result => Assert.Equal(LocalResolveOutcome.InvalidCredentials, result.Outcome));

        await using var verify = database.CreateSalesDbContext();
        var user = await verify.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 80);
        Assert.Equal(LoginLockoutPolicy.MaxFailedAttempts, user.AccessFailedCount);
        Assert.NotNull(user.LockoutEndUtc);
        Assert.True(user.LockoutEndUtc > DateTime.UtcNow);
    }

    [Fact]
    public async Task ResolveLocalAsync_PercentUsername_DoesNotMatchAnyUser()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        int requestId;
        await using (var seed = database.CreateSalesDbContext())
        {
            seed.Users.Add(new User
            {
                Id = 80,
                Cedula = "V-00000080",
                Name = "Supervisor 80",
                Username = "usuario80",
                FullName = "Supervisor 80",
                Role = UserRole.Admin,
                IsActive = true,
                PasswordHash = Core.Security.PasswordHasher.HashPassword("ClaveCorrecta123!")
            });
            var request = PendingRequest();
            seed.AuthorizationRequests.Add(request);
            await seed.SaveChangesAsync();
            requestId = request.Id;
        }

        await using var db = database.CreateSalesDbContext();
        var service = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));

        var result = await service.ResolveLocalAsync(requestId, "%", "clave-incorrecta");

        Assert.Equal(LocalResolveOutcome.InvalidCredentials, result.Outcome);
        var user = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 80);
        Assert.Equal(0, user.AccessFailedCount);
    }
}
