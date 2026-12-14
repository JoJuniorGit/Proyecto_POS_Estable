using System;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Services;
using Core.Entities;
using Core.Interfaces;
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

    /// <summary>
    /// Lote 18: both login and local-authorization failed-attempt paths persist the counter through
    /// ExecuteUpdate. An expired window must restart the count at 1 instead of re-locking on the
    /// stale count of 5.
    /// </summary>
    [Fact]
    public async Task ExpiredLockout_WrongPassword_RestartsCounterWithoutRelocking_OnBothExecuteUpdatePaths()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);

        int requestId;
        await using (var seed = database.CreateSalesDbContext())
        {
            seed.Users.AddRange(
                new User
                {
                    Id = 90,
                    Cedula = "V-00000090",
                    Name = "Login 90",
                    Username = "usuario90",
                    FullName = "Login 90",
                    Role = UserRole.Admin,
                    IsActive = true,
                    PasswordHash = PasswordHasher.HashPassword("ClaveCorrecta123!"),
                    AccessFailedCount = LoginLockoutPolicy.MaxFailedAttempts,
                    LockoutEndUtc = DateTime.UtcNow.AddMinutes(-1)
                },
                new User
                {
                    Id = 91,
                    Cedula = "V-00000091",
                    Name = "Supervisor 91",
                    Username = "usuario91",
                    FullName = "Supervisor 91",
                    Role = UserRole.Admin,
                    IsActive = true,
                    PasswordHash = PasswordHasher.HashPassword("ClaveCorrecta123!"),
                    AccessFailedCount = LoginLockoutPolicy.MaxFailedAttempts,
                    LockoutEndUtc = DateTime.UtcNow.AddMinutes(-1)
                });

            var request = PendingRequest(requestedByUserId: 71);
            seed.AuthorizationRequests.Add(request);
            await seed.SaveChangesAsync();
            requestId = request.Id;
        }

        await using (var db = database.CreateSalesDbContext())
        {
            var authService = new AuthService(db);
            var loginResult = await authService.AuthenticateAsync("usuario90", "ClaveIncorrecta123!");

            Assert.Equal(AuthenticationOutcome.InvalidCredentials, loginResult.Outcome);
        }

        await using (var db = database.CreateSalesDbContext())
        {
            var authorizationService = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            var localResult = await authorizationService.ResolveLocalAsync(requestId, "usuario91", "ClaveIncorrecta123!");

            Assert.Equal(LocalResolveOutcome.InvalidCredentials, localResult.Outcome);
        }

        await using var verify = database.CreateSalesDbContext();
        var loginUser = await verify.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 90);
        Assert.Equal(1, loginUser.AccessFailedCount);
        Assert.Null(loginUser.LockoutEndUtc);

        var supervisor = await verify.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 91);
        Assert.Equal(1, supervisor.AccessFailedCount);
        Assert.Null(supervisor.LockoutEndUtc);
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
