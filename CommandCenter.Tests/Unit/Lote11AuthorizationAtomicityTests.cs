using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 11 (S1/S2/S3): atomicidad token+auditoria, barrido de aprobaciones abandonadas y listado
/// de solicitudes vigentes. SQLite cubre la semantica; el trigger real se valida en PostgreSQL.
/// </summary>
public class Lote11AuthorizationAtomicityTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private sealed class Scope : IDisposable
    {
        private readonly SqliteConnection _connection;

        public SalesDbContext Db { get; }

        public Scope()
        {
            (Db, _connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
            Db.Users.AddRange(
                new User
                {
                    Id = 2,
                    Cedula = "V-00000002",
                    Name = "Admin Dos",
                    Username = "admin2",
                    FullName = "Admin Dos",
                    Role = UserRole.Admin,
                    IsActive = true
                },
                new User
                {
                    Id = 3,
                    Cedula = "V-00000003",
                    Name = "Manager Tres",
                    Username = "manager3",
                    FullName = "Manager Tres",
                    Role = UserRole.Manager,
                    IsActive = true
                });
            Db.SaveChanges();
        }

        public void Dispose()
        {
            Db.Dispose();
            _connection.Dispose();
        }
    }

    private static AuthorizationService CreateService(SalesDbContext db, int tokenTtlSeconds = 60)
        => new(db, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(tokenTtlSeconds));

    private static CreateAuthorizationRequestDto Command(int saleId = 445, AuthorizationActionType action = AuthorizationActionType.ManualPriceOverride, string? hash = null)
        => new()
        {
            RequestedByUserId = 70,
            RequestedByName = "Cajero 70",
            RequesterRole = UserRole.Cashier,
            ActionType = action,
            SaleId = saleId,
            ContextJson = "{}",
            ContextHash = hash ?? HashA,
            Terminal = "Caja-01"
        };

    private static Task<AuthorizationRequest?> LoadRequestAsync(SalesDbContext db, int requestId)
        => db.AuthorizationRequests.AsNoTracking().FirstOrDefaultAsync(row => row.Id == requestId);

    private static async Task<AuthorizationRequestDto> CreateApprovedAsync(AuthorizationService service, int saleId)
    {
        var created = await service.CreateAsync(Command(saleId));
        Assert.NotNull(created.Request);
        var resolved = await service.ResolveAsync(created.Request!.Id, 2, "Admin Dos", approved: true);
        Assert.Equal(ResolveAuthorizationOutcome.Resolved, resolved.Outcome);
        return created.Request;
    }

    [Fact]
    public async Task Lote11_TryConsumeAsync_TransactionRollback_LeavesTokenUnburnedAndNoConsumptionAudit()
    {
        using var scope = new Scope();
        var db = scope.Db;
        var service = CreateService(db);
        var request = await CreateApprovedAsync(service, saleId: 445);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var consumed = await service.TryConsumeAsync(request.Id, 70, AuthorizationActionType.ManualPriceOverride, 445, HashA);
            Assert.Equal(ConsumeAuthorizationOutcome.Consumed, consumed.Outcome);
            Assert.NotNull((await LoadRequestAsync(db, request.Id))!.ConsumedAt);

            await transaction.RollbackAsync();
        }

        db.ChangeTracker.Clear();
        var persisted = await LoadRequestAsync(db, request.Id);
        Assert.NotNull(persisted);
        Assert.Null(persisted!.ConsumedAt);
        Assert.Equal(1, await db.AuthorizationAudits.CountAsync(audit => audit.RequestId == request.Id));
        Assert.Equal(0, await db.AuthorizationAudits.CountAsync(audit => audit.RequestId == request.Id && audit.Reason == AuthorizationService.ConsumptionAuditReason));
    }

    [Fact]
    public async Task Lote11_ExpireStaleAsync_ClosesExpiredUnconsumedApprovalWithAudit()
    {
        using var scope = new Scope();
        var db = scope.Db;
        var service = CreateService(db, tokenTtlSeconds: 60);
        var abandoned = await CreateApprovedAsync(service, saleId: 446);
        var fresh = await CreateApprovedAsync(service, saleId: 447);
        var pending = await service.CreateAsync(Command(saleId: 448));
        Assert.NotNull(pending.Request);

        var backdated = await db.AuthorizationRequests.SingleAsync(row => row.Id == abandoned.Id);
        backdated.ResolvedAt = DateTime.UtcNow.AddSeconds(-120);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var affected = await service.ExpireStaleAsync();

        Assert.Equal(1, affected);
        var expired = await LoadRequestAsync(db, abandoned.Id);
        Assert.Equal(AuthorizationStatus.Expired, expired!.Status);
        Assert.Null(expired.ConsumedAt);
        Assert.Equal(AuthorizationStatus.Approved, (await LoadRequestAsync(db, fresh.Id))!.Status);
        Assert.Equal(AuthorizationStatus.Pending, (await LoadRequestAsync(db, pending.Request!.Id))!.Status);

        var expirationAudit = await db.AuthorizationAudits.AsNoTracking()
            .SingleAsync(audit => audit.RequestId == abandoned.Id && audit.Status == AuthorizationStatus.Expired);
        Assert.Null(expirationAudit.ResolvedByUserId);
        Assert.Equal(1, await db.AuthorizationAudits.CountAsync(audit => audit.RequestId == abandoned.Id && audit.Status == AuthorizationStatus.Expired));
        Assert.Equal(1, await db.AuthorizationAudits.CountAsync(audit => audit.RequestId == abandoned.Id && audit.Status == AuthorizationStatus.Approved));
    }

    [Fact]
    public async Task Lote11_GetPendingAsync_ReturnsOnlyPendingInsideWindowAndApprovedUnconsumedInsideTtl()
    {
        using var scope = new Scope();
        var db = scope.Db;
        var service = CreateService(db, tokenTtlSeconds: 60);

        var pending = await service.CreateAsync(Command(saleId: 449));
        var expiredPending = await service.CreateAsync(Command(saleId: 450));
        var approved = await CreateApprovedAsync(service, saleId: 451);
        var consumedApproved = await CreateApprovedAsync(service, saleId: 452);

        var consumed = await service.TryConsumeAsync(consumedApproved.Id, 70, AuthorizationActionType.ManualPriceOverride, 452, HashA);
        Assert.Equal(ConsumeAuthorizationOutcome.Consumed, consumed.Outcome);

        var expiredRow = await db.AuthorizationRequests.SingleAsync(row => row.Id == expiredPending.Request!.Id);
        expiredRow.ExpiresAt = DateTime.UtcNow.AddSeconds(-5);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await service.GetPendingAsync();

        Assert.Contains(result, row => row.Id == pending.Request!.Id);
        Assert.Contains(result, row => row.Id == approved.Id);
        Assert.DoesNotContain(result, row => row.Id == expiredPending.Request!.Id);
        Assert.DoesNotContain(result, row => row.Id == consumedApproved.Id);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Lote11_MigrationScript_EmitsConsumedAtGuardTriggerWithProviderGuard()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseNpgsql("Host=localhost;Database=consumed_at_guard_script;Username=postgres;Password=postgres")
            .Options;
        using var context = new SalesDbContext(options);

        var script = context.GetService<IMigrator>().GenerateScript(
            fromMigration: "20261204203344_HardenAuthorizationPendingDedupeLote10",
            toMigration: "20261205123513_AddAuthorizationConsumedAtGuardLote11");

        Assert.Contains("trg_authorization_requests_consumed_at_immutable", script);
        Assert.Contains("BEFORE UPDATE ON \"AuthorizationRequests\"", script);
        Assert.Contains("OLD.\"ConsumedAt\" IS NOT NULL", script);
        Assert.Contains("NEW.\"ConsumedAt\" IS DISTINCT FROM OLD.\"ConsumedAt\"", script);
        Assert.Contains("ConsumedAt es inmutable", script);
    }
}
