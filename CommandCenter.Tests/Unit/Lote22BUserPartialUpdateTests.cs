using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// LOTE 22B (S2): un update parcial de usuario (solo nombre/cédula) conserva el rol y el estado
/// persistidos; los guardas de root-admin, autodesactivación y último admin usan los valores
/// efectivos, no los defaults del DTO.
/// </summary>
public class Lote22BUserPartialUpdateTests
{
    private static User Manager(bool isActive = false, string cedula = "V-33000111") => new()
    {
        Cedula = cedula,
        Username = cedula,
        Name = "Gerente Original",
        FullName = "Gerente Original",
        PasswordHash = "hash",
        Role = UserRole.Manager,
        IsActive = isActive,
        SecurityStamp = "stamp-original"
    };

    [Fact]
    public async Task UpdateUserAsync_OnlyNameAndCedula_PreservesManagerRoleAndInactiveState()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(Manager());
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var (user, credentialsOrRoleChanged) = await service.UpdateUserAsync(
            1,
            new UpdateUserDto
            {
                Cedula = "V-33000111",
                Name = "Gerente Renombrado"
            },
            currentUserId: 999);

        Assert.Equal(UserRole.Manager, user.Role);
        Assert.False(user.IsActive);
        Assert.False(credentialsOrRoleChanged);

        var persisted = await context.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 1);
        Assert.Equal(UserRole.Manager, persisted.Role);
        Assert.False(persisted.IsActive);
        Assert.Equal("Gerente Renombrado", persisted.Name);
        Assert.Equal("stamp-original", persisted.SecurityStamp);
    }

    [Fact]
    public async Task UpdateUserAsync_ExplicitRoleAndActive_StillApplyAndRotateStamp()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(Manager(isActive: false));
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var (user, credentialsOrRoleChanged) = await service.UpdateUserAsync(
            1,
            new UpdateUserDto
            {
                Cedula = "V-33000111",
                Name = "Gerente",
                Role = UserRole.Cashier,
                IsActive = true
            },
            currentUserId: 999);

        Assert.True(credentialsOrRoleChanged);
        Assert.Equal(UserRole.Cashier, user.Role);
        Assert.True(user.IsActive);

        var persisted = await context.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == 1);
        Assert.NotEqual("stamp-original", persisted.SecurityStamp);
    }

    [Fact]
    public async Task UpdateUserAsync_PartialPayload_DoesNotTripLastActiveAdminProtection()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(new User
        {
            Cedula = "V-33000222",
            Username = "V-33000222",
            Name = "Admin Único",
            FullName = "Admin Único",
            PasswordHash = "hash",
            Role = UserRole.Admin,
            IsActive = true
        });
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var (user, _) = await service.UpdateUserAsync(
            1,
            new UpdateUserDto
            {
                Cedula = "V-33000222",
                Name = "Admin Único Renombrado"
            },
            currentUserId: 999);

        Assert.Equal(UserRole.Admin, user.Role);
        Assert.True(user.IsActive);
    }

    [Fact]
    public async Task UpdateUserAsync_PartialPayload_DoesNotTripRootAdminGuards()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        context.Users.Add(new User
        {
            Cedula = "V-00000000",
            Username = "Admin",
            Name = "Admin Principal",
            FullName = "Admin Principal",
            PasswordHash = "hash",
            Role = UserRole.Admin,
            IsActive = true
        });
        await context.SaveChangesAsync();
        var service = new UserService(context);

        var (user, _) = await service.UpdateUserAsync(
            1,
            new UpdateUserDto
            {
                Cedula = "V-00000000",
                Name = "Admin Principal"
            },
            currentUserId: 999);

        Assert.Equal(UserRole.Admin, user.Role);
        Assert.True(user.IsActive);

        // The hardcoded guard still blocks an explicit role change on the root admin.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateUserAsync(
            1,
            new UpdateUserDto
            {
                Cedula = "V-00000000",
                Name = "Admin Principal",
                Role = UserRole.Cashier
            },
            currentUserId: 999));

        Assert.Contains("no puede cambiar de rol", ex.Message);
    }
}
