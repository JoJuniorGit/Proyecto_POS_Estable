using System;
using System.Linq;
using Backend.API.Startup;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class DatabaseInitializerAdminSeedTests
{
    [Fact]
    public void SeedAdminUser_CleanDatabase_CreatesAdminWithHashedPasswordAndMustChangePassword()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("SeedAdmin_Clean_" + Guid.NewGuid());

        DatabaseInitializer.SeedAdminUser(
            db,
            seedUsername: "admin",
            seedName: "Administrador Principal",
            seedPassword: "StrongSeedPassword!2026",
            hasSeedPassword: true);

        var admin = Assert.Single(db.Users.AsNoTracking().ToList());
        Assert.Equal(UserRole.Admin, admin.Role);
        Assert.Equal("admin", admin.Username);
        Assert.Equal("admin", admin.Cedula);
        Assert.Equal("Administrador Principal", admin.Name);
        Assert.Equal("Administrador Principal", admin.FullName);
        Assert.True(admin.IsActive);
        Assert.True(admin.MustChangePassword);
        Assert.False(string.IsNullOrWhiteSpace(admin.SecurityStamp));
        Assert.True(PasswordHasher.VerifyPassword("StrongSeedPassword!2026", admin.PasswordHash));
    }

    [Fact]
    public void SeedAdminUser_HasDataAdminWithEmptyPasswordHash_SetsPasswordHashAndSecurityStamp()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using (connection)
        using (db)
        {
            var hasDataAdmin = Assert.Single(db.Users.AsNoTracking().ToList());
            Assert.Equal(1, hasDataAdmin.Id);
            Assert.Equal("admin", hasDataAdmin.Username);
            Assert.Equal("12345678", hasDataAdmin.Cedula);
            Assert.Equal(UserRole.Admin, hasDataAdmin.Role);
            Assert.Equal(string.Empty, hasDataAdmin.PasswordHash);

            DatabaseInitializer.SeedAdminUser(
                db,
                seedUsername: "admin",
                seedName: "Administrador",
                seedPassword: "InitialSeedPassword!2026",
                hasSeedPassword: true);

            var updatedAdmin = Assert.Single(db.Users.AsNoTracking().ToList());
            Assert.Equal(1, updatedAdmin.Id);
            Assert.Equal(UserRole.Admin, updatedAdmin.Role);
            Assert.True(updatedAdmin.MustChangePassword);
            Assert.False(string.IsNullOrWhiteSpace(updatedAdmin.SecurityStamp));
            Assert.True(PasswordHasher.VerifyPassword("InitialSeedPassword!2026", updatedAdmin.PasswordHash));
        }
    }

    [Fact]
    public void SeedAdminUser_ExistingAdminWithPasswordHash_PreservesExistingCredentials()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("SeedAdmin_Preserve_" + Guid.NewGuid());
        var existingHash = PasswordHasher.HashPassword("OriginalAdminPass!2026");

        db.Users.Add(new User
        {
            Id = 1,
            Cedula = "12345678",
            Username = "admin",
            Name = "Administrador",
            FullName = "Administrador",
            PasswordHash = existingHash,
            Role = UserRole.Admin,
            IsActive = true,
            MustChangePassword = false,
            SecurityStamp = "existing-stamp-01"
        });
        db.SaveChanges();

        DatabaseInitializer.SeedAdminUser(
            db,
            seedUsername: "admin",
            seedName: "Administrador",
            seedPassword: "DifferentSeedPassword!2026",
            hasSeedPassword: true);

        var preserved = Assert.Single(db.Users.AsNoTracking().ToList());
        Assert.Equal(existingHash, preserved.PasswordHash);
        Assert.False(preserved.MustChangePassword);
        Assert.Equal("existing-stamp-01", preserved.SecurityStamp);
        Assert.True(PasswordHasher.VerifyPassword("OriginalAdminPass!2026", preserved.PasswordHash));
    }

    [Theory]
    [InlineData(UserRole.Cashier, "admin", "V-20000001", "admin", "")]
    [InlineData(UserRole.Cashier, "Admin", "V-20000002", "admin", "PBKDF2$600000$existing$hash")]
    [InlineData(UserRole.Driver, "driver01", "admin", "admin", "PBKDF2$600000$driver$hash")]
    [InlineData(UserRole.Manager, "custom_admin", "V-20000003", "custom_admin", "")]
    public void SeedAdminUser_WhenNonAdminHoldsSeedIdentifier_ThrowsInvalidOperationExceptionWithoutMutatingUser(
        UserRole existingRole,
        string existingUsername,
        string existingCedula,
        string seedUsername,
        string existingPasswordHash)
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("SeedAdmin_NonAdminGuard_" + Guid.NewGuid());
        db.Users.Add(new User
        {
            Id = 10,
            Cedula = existingCedula,
            Username = existingUsername,
            Name = "Operador Existente",
            FullName = "Operador Existente",
            PasswordHash = existingPasswordHash,
            Role = existingRole,
            IsActive = true,
            MustChangePassword = false,
            SecurityStamp = "non-admin-stamp"
        });
        db.SaveChanges();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            DatabaseInitializer.SeedAdminUser(
                db,
                seedUsername: seedUsername,
                seedName: "Administrador",
                seedPassword: "StrongSeedPassword!2026",
                hasSeedPassword: true));

        Assert.Contains(seedUsername, ex.Message, StringComparison.OrdinalIgnoreCase);

        var persisted = Assert.Single(db.Users.AsNoTracking().ToList());
        Assert.Equal(10, persisted.Id);
        Assert.Equal(existingRole, persisted.Role);
        Assert.Equal(existingUsername, persisted.Username);
        Assert.Equal(existingCedula, persisted.Cedula);
        Assert.Equal(existingPasswordHash, persisted.PasswordHash);
        Assert.False(persisted.MustChangePassword);
        Assert.Equal("non-admin-stamp", persisted.SecurityStamp);
    }

    [Fact]
    public void SeedAdminUser_WhenHasSeedPasswordIsFalse_IsNoOp()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("SeedAdmin_NoPassword_" + Guid.NewGuid());
        db.Users.Add(new User
        {
            Id = 10,
            Cedula = "V-20000001",
            Username = "admin",
            Name = "Cajero",
            PasswordHash = "",
            Role = UserRole.Cashier,
            IsActive = true
        });
        db.SaveChanges();

        DatabaseInitializer.SeedAdminUser(
            db,
            seedUsername: "admin",
            seedName: "Administrador",
            seedPassword: "",
            hasSeedPassword: false);

        var user = Assert.Single(db.Users.AsNoTracking().ToList());
        Assert.Equal(UserRole.Cashier, user.Role);
        Assert.Equal(string.Empty, user.PasswordHash);
    }

    [Fact]
    public void SeedAdminUser_CustomUsernameWithHasDataDefaultAdmin_CreatesCustomAdminAndDeactivatesUnusedDefaultAdmin()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using (connection)
        using (db)
        {
            var hasDataAdmin = Assert.Single(db.Users.AsNoTracking().ToList());
            Assert.Equal("admin", hasDataAdmin.Username);
            Assert.Equal(string.Empty, hasDataAdmin.PasswordHash);
            Assert.True(hasDataAdmin.IsActive);

            DatabaseInitializer.SeedAdminUser(
                db,
                seedUsername: "jefe",
                seedName: "Jefe Tienda",
                seedPassword: "StrongCustomPassword!2026",
                hasSeedPassword: true);

            var users = db.Users.AsNoTracking().OrderBy(u => u.Id).ToList();
            Assert.Equal(2, users.Count);

            var defaultAdmin = Assert.Single(users, u => u.Username == "admin");
            Assert.False(defaultAdmin.IsActive);
            Assert.Equal(string.Empty, defaultAdmin.PasswordHash);

            var customAdmin = Assert.Single(users, u => u.Username == "jefe");
            Assert.True(customAdmin.IsActive);
            Assert.Equal(UserRole.Admin, customAdmin.Role);
            Assert.Equal("Jefe Tienda", customAdmin.Name);
            Assert.True(customAdmin.MustChangePassword);
            Assert.False(string.IsNullOrWhiteSpace(customAdmin.SecurityStamp));
            Assert.True(PasswordHasher.VerifyPassword("StrongCustomPassword!2026", customAdmin.PasswordHash));
        }
    }

    [Fact]
    public void SeedAdminUser_CustomUsernameWhenDefaultAdminAlreadyHasPasswordHash_PreservesActiveDefaultAdmin()
    {
        using var db = TestDatabaseFactory.CreateSalesDbContext("SeedAdmin_PreserveDefaultWithHash_" + Guid.NewGuid());
        var existingHash = PasswordHasher.HashPassword("ExistingDefaultAdmin!2026");

        db.Users.Add(new User
        {
            Id = 1,
            Cedula = "12345678",
            Username = "admin",
            Name = "Administrador",
            FullName = "Administrador",
            PasswordHash = existingHash,
            Role = UserRole.Admin,
            IsActive = true,
            MustChangePassword = false,
            SecurityStamp = "existing-stamp-default"
        });
        db.SaveChanges();

        DatabaseInitializer.SeedAdminUser(
            db,
            seedUsername: "jefe",
            seedName: "Jefe Tienda",
            seedPassword: "StrongCustomPassword!2026",
            hasSeedPassword: true);

        var defaultAdmin = db.Users.AsNoTracking().Single(u => u.Username == "admin");
        Assert.True(defaultAdmin.IsActive);
        Assert.Equal(existingHash, defaultAdmin.PasswordHash);

        var customAdmin = db.Users.AsNoTracking().Single(u => u.Username == "jefe");
        Assert.True(customAdmin.IsActive);
        Assert.True(PasswordHasher.VerifyPassword("StrongCustomPassword!2026", customAdmin.PasswordHash));
    }
}
