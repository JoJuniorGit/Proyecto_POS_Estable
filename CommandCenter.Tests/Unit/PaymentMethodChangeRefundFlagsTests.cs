using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

// Backend S1/S2/S5: AllowForChange and AllowForRefund are independent capabilities, persisted
// by every PaymentMethodService write path, and the provider-neutral backfill only disables
// card-like electronic methods.
public class PaymentMethodChangeRefundFlagsTests
{
    // Exact SQL from migration 20261219123744_AddPaymentMethodChangeRefundFlags.
    private const string BackfillSql =
        "UPDATE \"PaymentMethods\" SET \"AllowForChange\" = false, \"AllowForRefund\" = false "
        + "WHERE \"IsCash\" = false AND ("
        + "LOWER(\"Name\") LIKE '%tarjeta%' OR LOWER(\"Name\") LIKE '%biopago%' "
        + "OR LOWER(\"Name\") LIKE '%punto%' OR LOWER(\"Name\") LIKE '%tdd%' "
        + "OR LOWER(\"Name\") LIKE '%tdc%' OR LOWER(\"Name\") LIKE '%pos%' "
        + "OR LOWER(\"Name\") LIKE '%card%');";

    private static SalesDbContext CreateInMemoryDbContext()
        => new(new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .ConfigureWarnings(x => x.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    [Fact]
    public async Task CreateAsync_Dto_PersistsEachFlagIndependently()
    {
        using var context = CreateInMemoryDbContext();
        var service = new PaymentMethodService(context);

        var changeDisabled = await service.CreateAsync(new PaymentMethodDto
        {
            Name = "Biopago Flags",
            IsActive = true,
            AllowForChange = false,
            AllowForRefund = true
        });

        Assert.False(changeDisabled.AllowForChange);
        Assert.True(changeDisabled.AllowForRefund);
        var reloaded = await service.GetByIdAsync(changeDisabled.Id);
        Assert.False(reloaded.AllowForChange);
        Assert.True(reloaded.AllowForRefund);

        var refundDisabled = await service.CreateAsync(new PaymentMethodDto
        {
            Name = "Transferencia Flags",
            IsActive = true,
            AllowForChange = true,
            AllowForRefund = false
        });

        Assert.True(refundDisabled.AllowForChange);
        Assert.False(refundDisabled.AllowForRefund);
    }

    [Fact]
    public async Task UpdateAsync_Dto_UpdatesEachFlagIndependently()
    {
        using var context = CreateInMemoryDbContext();
        var service = new PaymentMethodService(context);
        var created = await service.CreateAsync(new PaymentMethod
        {
            Name = "Punto Flags",
            IsActive = true,
            AllowForChange = true,
            AllowForRefund = true
        });

        var changeOff = await service.UpdateAsync(new PaymentMethodDto
        {
            Id = created.Id,
            Name = created.Name,
            IsActive = true,
            AllowForChange = false,
            AllowForRefund = true
        });
        Assert.False(changeOff.AllowForChange);
        Assert.True(changeOff.AllowForRefund);

        var refundOff = await service.UpdateAsync(new PaymentMethodDto
        {
            Id = created.Id,
            Name = created.Name,
            IsActive = true,
            AllowForChange = true,
            AllowForRefund = false
        });
        Assert.True(refundOff.AllowForChange);
        Assert.False(refundOff.AllowForRefund);
    }

    [Fact]
    public async Task EntityOverloads_PersistFlagsOnCreateAndUpdate()
    {
        using var context = CreateInMemoryDbContext();
        var service = new PaymentMethodService(context);

        var created = await service.CreateAsync(new PaymentMethod
        {
            Name = "TDD Flags",
            IsActive = true,
            AllowForChange = false,
            AllowForRefund = true
        });
        Assert.False(created.AllowForChange);
        Assert.True(created.AllowForRefund);

        var updated = await service.UpdateAsync(new PaymentMethod
        {
            Id = created.Id,
            Name = created.Name,
            IsActive = true,
            Currency = created.Currency,
            AllowForChange = true,
            AllowForRefund = false
        });
        Assert.True(updated.AllowForChange);
        Assert.False(updated.AllowForRefund);
    }

    [Fact]
    public async Task BackfillSql_OnSqlite_DisablesOnlyCardLikeElectronicMethods()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var context = new SalesDbContext(
            new DbContextOptionsBuilder<SalesDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();

        context.PaymentMethods.AddRange(
            new PaymentMethod { Name = "Efectivo Test", IsCash = true, IsActive = true, Currency = "Bs.S", DisplayOrder = 20 },
            new PaymentMethod { Name = "Divisas (USD) Test", IsCash = true, IsActive = true, Currency = "USD", DisplayOrder = 21 },
            new PaymentMethod { Name = "Transferencia / Pago Móvil Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 22 },
            new PaymentMethod { Name = "Tarjeta Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 23 },
            new PaymentMethod { Name = "BioPago Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 24 },
            new PaymentMethod { Name = "Punto Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 25 },
            new PaymentMethod { Name = "TDD Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 26 },
            new PaymentMethod { Name = "TDC Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 27 },
            new PaymentMethod { Name = "POS Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 28 },
            new PaymentMethod { Name = "Card Test", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 29 });
        await context.SaveChangesAsync();

        await context.Database.ExecuteSqlRawAsync(BackfillSql);

        context.ChangeTracker.Clear();
        var methods = await context.PaymentMethods.AsNoTracking().ToListAsync();
        foreach (var enabledName in new[] { "Efectivo Test", "Divisas (USD) Test", "Transferencia / Pago Móvil Test" })
        {
            var method = methods.Single(m => m.Name == enabledName);
            Assert.True(method.AllowForChange, enabledName);
            Assert.True(method.AllowForRefund, enabledName);
        }

        foreach (var disabledName in new[] { "Tarjeta Test", "BioPago Test", "Punto Test", "TDD Test", "TDC Test", "POS Test", "Card Test" })
        {
            var method = methods.Single(m => m.Name == disabledName);
            Assert.False(method.AllowForChange, disabledName);
            Assert.False(method.AllowForRefund, disabledName);
        }

        // HasData seed: cash keeps both capabilities, the card-like method loses both.
        var seededCash = methods.Single(m => m.Id == 1);
        Assert.True(seededCash.AllowForChange);
        Assert.True(seededCash.AllowForRefund);
        var seededCard = methods.Single(m => m.Id == 2);
        Assert.False(seededCard.AllowForChange);
        Assert.False(seededCard.AllowForRefund);
    }

    [Fact]
    public async Task Insert_ExplicitFalseFlags_ArePersistedDespiteColumnDefaultTrue()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var context = new SalesDbContext(
            new DbContextOptionsBuilder<SalesDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();

        context.PaymentMethods.AddRange(
            new PaymentMethod { Name = "Explicit False", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 40, AllowForChange = false, AllowForRefund = false },
            new PaymentMethod { Name = "Explicit True", IsCash = false, IsActive = true, Currency = "Bs.S", DisplayOrder = 41, AllowForChange = true, AllowForRefund = true });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var disabled = await context.PaymentMethods.AsNoTracking().SingleAsync(m => m.Name == "Explicit False");
        Assert.False(disabled.AllowForChange);
        Assert.False(disabled.AllowForRefund);

        var enabled = await context.PaymentMethods.AsNoTracking().SingleAsync(m => m.Name == "Explicit True");
        Assert.True(enabled.AllowForChange);
        Assert.True(enabled.AllowForRefund);
    }
}
