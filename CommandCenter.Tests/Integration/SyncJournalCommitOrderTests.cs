using System;
using System.Threading.Tasks;
using Core.Entities;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// 01-B: la secuencia del journal debe seguir el orden de commit. Sin el advisory lock, una
/// transacción con secuencia baja que commitea tarde queda fuera del cursor de pull.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public sealed class SyncJournalCommitOrderTests
{
    [Fact]
    public async Task SaveChanges_BlocksSecondJournalWriter_UntilFirstCommits()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(
            applyMigrations: true,
            applyInventoryMigrations: true);

        await using var first = CreateContext(database);
        await using var second = CreateContext(database);

        await using var firstTransaction = await first.Database.BeginTransactionAsync();

        var firstChange = NewChange();
        first.SyncChanges.Add(firstChange);
        await first.SaveChangesAsync();
        Assert.True(firstChange.Sequence > 0);

        await using var secondTransaction = await second.Database.BeginTransactionAsync();
        var secondChange = NewChange();
        second.SyncChanges.Add(secondChange);
        var secondSave = second.SaveChangesAsync();

        // El segundo writer debe quedar bloqueado en pg_advisory_xact_lock hasta el commit del primero.
        await Task.Delay(300);
        Assert.False(secondSave.IsCompleted);

        await firstTransaction.CommitAsync();
        await secondSave;
        await secondTransaction.CommitAsync();

        Assert.True(secondChange.Sequence > firstChange.Sequence);
    }

    private static InventoryDbContext CreateContext(IsolatedPostgresDatabase database)
    {
        // Sin EnableRetryOnFailure: el test controla transacciones manuales; la producción
        // envuelve las suyas en la execution strategy (ver InventoryDbContext.SaveChangesAsync).
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseNpgsql(database.ConnectionString)
            .Options;
        return new InventoryDbContext(options);
    }

    private static SyncChange NewChange() => new()
    {
        DeviceId = Guid.NewGuid(),
        ClientChangeId = Guid.NewGuid(),
        EntityType = "Test",
        EntitySyncId = Guid.NewGuid(),
        Operation = SyncOperation.Upsert,
        PayloadJson = "{}",
        AppliedAtUtc = DateTime.UtcNow
    };
}
