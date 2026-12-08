using System;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 14A (S8): UpdateUserAsync, SoftDeleteUserAsync, and HardDeleteUserAsync must never leave
/// the system without an active Admin. The guard protects any Admin account (e.g.
/// installer-created), not only the hardcoded root credentials, and serializes concurrent
/// mutations via transactional advisory lock (11, 0) on PostgreSQL.
/// </summary>
public class UserServiceLastAdminProtectionTests
{
    private static User NewAdmin(int id, string cedula) => new()
    {
        Id = id,
        Cedula = cedula,
        Username = cedula,
        Name = $"Admin {id}",
        FullName = $"Admin {id}",
        PasswordHash = "hash",
        Role = UserRole.Admin,
        IsActive = true
    };

    private static UpdateUserDto Update(int id, string cedula, UserRole role, bool isActive) => new()
    {
        Cedula = cedula,
        Name = $"Admin {id} Updated",
        Role = role,
        IsActive = isActive
    };

    [Fact]
    public async Task UpdateUserAsync_DegradingLastActiveAdmin_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(NewAdmin(1, "ADM-COST-1"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateUserAsync(
                1,
                Update(1, "ADM-COST-1", UserRole.Cashier, isActive: true),
                currentUserId: 999));

        Assert.Contains("último Administrador activo", ex.Message);
        var unchanged = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 1);
        Assert.Equal(UserRole.Admin, unchanged.Role);
        Assert.True(unchanged.IsActive);
    }

    [Fact]
    public async Task UpdateUserAsync_DeactivatingLastActiveAdmin_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(NewAdmin(1, "ADM-COST-2"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UpdateUserAsync(
                1,
                Update(1, "ADM-COST-2", UserRole.Admin, isActive: false),
                currentUserId: 999));

        Assert.Contains("último Administrador activo", ex.Message);
        var unchanged = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 1);
        Assert.True(unchanged.IsActive);
    }

    [Fact]
    public async Task UpdateUserAsync_WithAnotherActiveAdmin_AllowsDegradingOne()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.AddRange(NewAdmin(1, "ADM-COST-3"), NewAdmin(2, "ADM-COST-4"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var (user, changed) = await service.UpdateUserAsync(
            1,
            Update(1, "ADM-COST-3", UserRole.Cashier, isActive: true),
            currentUserId: 999);

        Assert.True(changed);
        Assert.Equal(UserRole.Cashier, user.Role);
        var persisted = await context.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 1);
        Assert.Equal(UserRole.Cashier, persisted.Role);
    }

    [Fact]
    public async Task SoftDeleteUserAsync_DeletingLastActiveAdmin_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(NewAdmin(1, "ADM-COST-5"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SoftDeleteUserAsync(1, currentUserId: 999));

        Assert.Contains("último Administrador activo", ex.Message);
        var unchanged = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 1);
        Assert.True(unchanged.IsActive);
    }

    [Fact]
    public async Task SoftDeleteUserAsync_WithAnotherActiveAdmin_SoftDeletesOne()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.AddRange(NewAdmin(1, "ADM-COST-6"), NewAdmin(2, "ADM-COST-7"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        await service.SoftDeleteUserAsync(1, currentUserId: 999);

        var deleted = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 1);
        var remaining = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 2);
        Assert.False(deleted.IsActive);
        Assert.True(remaining.IsActive);
        Assert.Equal(UserRole.Admin, remaining.Role);
    }

    [Fact]
    public async Task HardDeleteUserAsync_DeletingLastActiveAdmin_Throws()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(NewAdmin(1, "ADM-COST-8"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.HardDeleteUserAsync(1, currentUserId: 999));

        Assert.Contains("último Administrador activo", ex.Message);
        var unchanged = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 1);
        Assert.True(unchanged.IsActive);
        Assert.Equal(UserRole.Admin, unchanged.Role);
    }

    [Fact]
    public async Task HardDeleteUserAsync_WithAnotherActiveAdmin_HardDeletesOne()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.AddRange(NewAdmin(1, "ADM-COST-9"), NewAdmin(2, "ADM-COST-10"));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        await service.HardDeleteUserAsync(1, currentUserId: 999);

        var deleted = await context.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == 1);
        var remaining = await context.Users.AsNoTracking().SingleAsync(user => user.Id == 2);
        Assert.Null(deleted);
        Assert.True(remaining.IsActive);
        Assert.Equal(UserRole.Admin, remaining.Role);
    }
}
