using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 18: deactivating a user must be a soft delete. It may revoke credentials, but it must
/// never remove the row or break historical sale attribution through Sales.CashierId.
/// </summary>
public class UserDeactivationSoftDeleteTests
{
    [Fact]
    public async Task SoftDeleteUserAsync_PreservesUserRowAndSaleCashierId()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = db;
        using var __ = connection;

        db.Users.Add(new User
        {
            Id = 3,
            Cedula = "V-00000003",
            Name = "Cajero Tres",
            Username = "cajero3",
            FullName = "Cajero Tres",
            Role = UserRole.Cashier,
            IsActive = true,
            PasswordHash = Core.Security.PasswordHasher.HashPassword("ClaveCorrecta123!")
        });
        db.Sales.Add(new Sale
        {
            Id = 10,
            CashierId = 3,
            Status = SaleStatus.Completed,
            Date = DateTime.UtcNow,
            TotalUSD = 12.50m,
            TotalBsS = 1250.00m
        });
        await db.SaveChangesAsync();

        var service = new UserService(db);
        await service.SoftDeleteUserAsync(3, currentUserId: 1);

        db.ChangeTracker.Clear();
        var persistedUser = await db.Users.AsNoTracking().SingleAsync(user => user.Id == 3);
        var persistedSale = await db.Sales.AsNoTracking().SingleAsync(sale => sale.Id == 10);

        Assert.False(persistedUser.IsActive);
        Assert.Equal(3, persistedSale.CashierId);
        Assert.Equal(SaleStatus.Completed, persistedSale.Status);
    }

    [Fact]
    public void UsersApiAndUserContracts_ExposeNoHardOrPermanentDeleteSurface()
    {
        var controllerMethods = typeof(UsersController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        var controllerRoutes = controllerMethods
            .SelectMany(method => method.GetCustomAttributes(inherit: true))
            .OfType<IRouteTemplateProvider>()
            .Select(route => route.Template)
            .Where(template => template is not null)
            .ToList();

        Assert.DoesNotContain(controllerRoutes, template =>
            template!.Contains("permanent", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(controllerMethods, method =>
            method.Name.Contains("permanent", StringComparison.OrdinalIgnoreCase)
            || method.Name.Contains("harddelete", StringComparison.OrdinalIgnoreCase));

        AssertHasOnlySoftDelete(typeof(Core.Interfaces.IUserService));
        AssertHasOnlySoftDelete(typeof(Desktop.Client.Services.IUserService));
    }

    private static void AssertHasOnlySoftDelete(Type contract)
    {
        foreach (var method in contract.GetMethods())
        {
            Assert.False(
                method.Name.Contains("permanent", StringComparison.OrdinalIgnoreCase),
                $"{contract.Name}.{method.Name} exposes a permanent delete.");
            Assert.False(
                method.Name.Contains("harddelete", StringComparison.OrdinalIgnoreCase),
                $"{contract.Name}.{method.Name} exposes a hard delete.");
            if (method.Name.Contains("Delete", StringComparison.Ordinal))
            {
                Assert.Contains("SoftDelete", method.Name, StringComparison.Ordinal);
            }
        }
    }
}
