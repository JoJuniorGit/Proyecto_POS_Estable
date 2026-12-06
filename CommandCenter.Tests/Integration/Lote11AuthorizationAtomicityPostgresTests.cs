using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Sales.Module.DTOs;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 11 (S1/S2/S4) contra PostgreSQL 18 real: doble consumo paralelo single-use, rollback que
/// no quema la aprobacion, trigger que congela ConsumedAt y barrido de aprobaciones abandonadas.
/// </summary>
[Collection(PostgresRealCollection.Name)]
[Trait("Category", "RequiresDocker")]
public sealed class Lote11AuthorizationAtomicityPostgresTests
{
    private const int CashierUserId = 70;
    private const int AdminUserId = 2;
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static AuthorizationRequest Request(
        int saleId,
        AuthorizationStatus status,
        DateTime? resolvedAt = null,
        DateTime? consumedAt = null,
        DateTime? expiresAt = null) => new()
        {
            ActionType = AuthorizationActionType.ManualPriceOverride,
            SaleId = saleId,
            RequestedByUserId = CashierUserId,
            RequestedByName = "Cajero 70",
            Terminal = "Caja-01",
            Status = status,
            ContextJson = "{}",
            ContextHash = HashA,
            CreatedAt = DateTime.UtcNow.AddSeconds(-30),
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddSeconds(60),
            ResolvedAt = resolvedAt,
            ResolvedByUserId = resolvedAt.HasValue ? AdminUserId : null,
            ResolvedByName = resolvedAt.HasValue ? "Admin Dos" : null,
            ResolutionMode = resolvedAt.HasValue ? AuthorizationResolutionMode.Remote : null,
            ConsumedAt = consumedAt
        };

    private static async Task<int> SeedAsync(IsolatedPostgresDatabase database, params AuthorizationRequest[] requests)
    {
        await using var db = database.CreateSalesDbContext();
        db.Users.Add(new User
        {
            Id = AdminUserId,
            Cedula = "V-00000002",
            Name = "Admin Dos",
            Username = "admin2",
            FullName = "Admin Dos",
            Role = UserRole.Admin,
            IsActive = true
        });
        db.AuthorizationRequests.AddRange(requests);
        await db.SaveChangesAsync();
        return requests[0].Id;
    }

    [Fact]
    public async Task Lote11_ParallelDoubleConsume_ExactlyOneWinsAndOneConsumptionAudit()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        var requestId = await SeedAsync(database, Request(445, AuthorizationStatus.Approved, resolvedAt: DateTime.UtcNow));

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            await using var db = database.CreateSalesDbContext();
            var service = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            return await service.TryConsumeAsync(requestId, CashierUserId, AuthorizationActionType.ManualPriceOverride, 445, HashA);
        }));

        Assert.Equal(1, results.Count(result => result.Outcome == ConsumeAuthorizationOutcome.Consumed));
        Assert.Equal(1, results.Count(result => result.Outcome == ConsumeAuthorizationOutcome.AlreadyConsumed));

        await using var verify = database.CreateSalesDbContext();
        var persisted = await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == requestId);
        Assert.NotNull(persisted.ConsumedAt);
        var audits = await verify.AuthorizationAudits.AsNoTracking()
            .Where(audit => audit.RequestId == requestId && audit.Reason == AuthorizationService.ConsumptionAuditReason)
            .ToListAsync();
        Assert.Single(audits);
    }

    [Fact]
    public async Task Lote11_ConsumeInsideTransactionThenRollback_LeavesTokenUnburnedAndRetrySucceeds()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        var requestId = await SeedAsync(database, Request(446, AuthorizationStatus.Approved, resolvedAt: DateTime.UtcNow));

        await using (var db = database.CreateSalesDbContext())
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var service = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            var consumed = await service.TryConsumeAsync(requestId, CashierUserId, AuthorizationActionType.ManualPriceOverride, 446, HashA);
            Assert.Equal(ConsumeAuthorizationOutcome.Consumed, consumed.Outcome);
            await transaction.RollbackAsync();
        }

        await using (var verifyAfterRollback = database.CreateSalesDbContext())
        {
            var persisted = await verifyAfterRollback.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == requestId);
            Assert.Null(persisted.ConsumedAt);
            Assert.Equal(0, await verifyAfterRollback.AuthorizationAudits.CountAsync(audit =>
                audit.RequestId == requestId && audit.Reason == AuthorizationService.ConsumptionAuditReason));
        }

        await using (var retryDb = database.CreateSalesDbContext())
        {
            var service = new AuthorizationService(retryDb, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            var retry = await service.TryConsumeAsync(requestId, CashierUserId, AuthorizationActionType.ManualPriceOverride, 446, HashA);
            Assert.Equal(ConsumeAuthorizationOutcome.Consumed, retry.Outcome);
        }

        await using var verify = database.CreateSalesDbContext();
        Assert.NotNull((await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == requestId)).ConsumedAt);
        Assert.Single(await verify.AuthorizationAudits.AsNoTracking()
            .Where(audit => audit.RequestId == requestId && audit.Reason == AuthorizationService.ConsumptionAuditReason)
            .ToListAsync());
    }

    [Fact]
    public async Task Lote11_Trigger_RejectsClearingOrModifyingConsumedAt_AndConsumptionAuditExists()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        var requestId = await SeedAsync(database, Request(447, AuthorizationStatus.Approved, resolvedAt: DateTime.UtcNow));

        await using (var db = database.CreateSalesDbContext())
        {
            var service = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            var consumed = await service.TryConsumeAsync(requestId, CashierUserId, AuthorizationActionType.ManualPriceOverride, 447, HashA);
            Assert.Equal(ConsumeAuthorizationOutcome.Consumed, consumed.Outcome);
        }

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();

        await using (var clear = new NpgsqlCommand(
            "UPDATE \"AuthorizationRequests\" SET \"ConsumedAt\" = NULL WHERE \"Id\" = @id",
            connection))
        {
            clear.Parameters.AddWithValue("id", requestId);
            var exception = await Assert.ThrowsAsync<PostgresException>(() => clear.ExecuteNonQueryAsync());
            Assert.Contains("ConsumedAt es inmutable", exception.MessageText);
        }

        await using (var modify = new NpgsqlCommand(
            "UPDATE \"AuthorizationRequests\" SET \"ConsumedAt\" = @value WHERE \"Id\" = @id",
            connection))
        {
            modify.Parameters.AddWithValue("id", requestId);
            modify.Parameters.AddWithValue("value", DateTime.UtcNow.AddMinutes(-1));
            var exception = await Assert.ThrowsAsync<PostgresException>(() => modify.ExecuteNonQueryAsync());
            Assert.Contains("ConsumedAt es inmutable", exception.MessageText);
        }

        await using var verify = database.CreateSalesDbContext();
        var persisted = await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == requestId);
        Assert.NotNull(persisted.ConsumedAt);
        Assert.Single(await verify.AuthorizationAudits.AsNoTracking()
            .Where(audit => audit.RequestId == requestId && audit.Reason == AuthorizationService.ConsumptionAuditReason)
            .ToListAsync());
    }

    [Fact]
    public async Task Lote11_Sweep_ClosesExpiredUnconsumedApprovals_AndPendingListKeepsOnlyLiveRequests()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);
        var now = DateTime.UtcNow;
        var abandoned = Request(448, AuthorizationStatus.Approved, resolvedAt: now.AddSeconds(-120));
        var freshApproved = Request(449, AuthorizationStatus.Approved, resolvedAt: now.AddSeconds(-5));
        var expiredPending = Request(450, AuthorizationStatus.Pending, expiresAt: now.AddSeconds(-5));
        var freshPending = Request(451, AuthorizationStatus.Pending, expiresAt: now.AddSeconds(60));

        await using (var seed = database.CreateSalesDbContext())
        {
            seed.AuthorizationRequests.AddRange(abandoned, freshApproved, expiredPending, freshPending);
            await seed.SaveChangesAsync();
        }

        int affected;
        IReadOnlyList<AuthorizationRequestDto> pending;
        await using (var db = database.CreateSalesDbContext())
        {
            var service = new AuthorizationService(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
            affected = await service.ExpireStaleAsync();
            pending = await service.GetPendingAsync();
        }

        Assert.Equal(2, affected);

        await using var verify = database.CreateSalesDbContext();
        Assert.Equal(AuthorizationStatus.Expired,
            (await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == abandoned.Id)).Status);
        Assert.Equal(AuthorizationStatus.Expired,
            (await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == expiredPending.Id)).Status);
        Assert.Equal(AuthorizationStatus.Approved,
            (await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == freshApproved.Id)).Status);
        Assert.Equal(AuthorizationStatus.Pending,
            (await verify.AuthorizationRequests.AsNoTracking().SingleAsync(row => row.Id == freshPending.Id)).Status);

        Assert.Equal(1, await verify.AuthorizationAudits.CountAsync(audit =>
            audit.RequestId == abandoned.Id && audit.Status == AuthorizationStatus.Expired));
        Assert.Equal(1, await verify.AuthorizationAudits.CountAsync(audit =>
            audit.RequestId == expiredPending.Id && audit.Status == AuthorizationStatus.Expired));

        Assert.Contains(pending, row => row.Id == freshApproved.Id);
        Assert.Contains(pending, row => row.Id == freshPending.Id);
        Assert.DoesNotContain(pending, row => row.Id == abandoned.Id);
        Assert.DoesNotContain(pending, row => row.Id == expiredPending.Id);
    }
}
