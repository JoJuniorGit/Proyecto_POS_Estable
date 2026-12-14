using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.Fixtures;
using Core.Entities;
using Core.Interfaces;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 10 residual: el login exitoso no debe reescribir PasswordHash/SecurityStamp cuando no
/// cambiaron, para no revertir un reset/cambio de contraseña concurrente.
/// </summary>
public class AuthServiceLoginPersistenceTests
{
    [Fact]
    public void LoginLockoutPolicy_ExpiredWindow_RestartsCounterWithoutRelocking()
    {
        var now = new DateTime(2026, 10, 7, 12, 0, 0, DateTimeKind.Utc);
        var user = new User
        {
            AccessFailedCount = LoginLockoutPolicy.MaxFailedAttempts,
            LockoutEndUtc = now.AddMinutes(-1)
        };

        bool lockedNow = LoginLockoutPolicy.RegisterFailedAttempt(user, now);

        Assert.False(lockedNow);
        Assert.Equal(1, user.AccessFailedCount);
        Assert.Null(user.LockoutEndUtc);
    }

    [Fact]
    public async Task AuthenticateAsync_ExpiredLockout_WrongPassword_RestartsCounterWithoutRelocking()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = db;
        using var __ = connection;

        var now = DateTime.UtcNow;
        var user = new User
        {
            Id = 92,
            Cedula = "V-00000092",
            Name = "Supervisor 92",
            Username = "usuario92",
            FullName = "Supervisor 92",
            Role = UserRole.Admin,
            IsActive = true,
            PasswordHash = TestPasswordHashes.GetOrCreate("ClaveCorrecta123!"),
            AccessFailedCount = LoginLockoutPolicy.MaxFailedAttempts,
            LockoutEndUtc = now.AddMinutes(-1)
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var service = new AuthService(db);
        var result = await service.AuthenticateAsync(user.Cedula, "ClaveIncorrecta123!");

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, result.Outcome);
        var stored = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == user.Id);
        Assert.Equal(1, stored.AccessFailedCount);
        Assert.Null(stored.LockoutEndUtc);
    }

    [Fact]
    public async Task AuthenticateAsync_Success_DoesNotRewriteUnchangedPasswordHashOrSecurityStamp()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = db;
        using var __ = connection;

        string originalHash = TestPasswordHashes.GetOrCreate("ClaveCorrecta123!");
        var user = new User
        {
            Id = 91,
            Cedula = "V-00000091",
            Name = "Supervisor 91",
            Username = "usuario91",
            FullName = "Supervisor 91",
            Role = UserRole.Admin,
            IsActive = true,
            PasswordHash = originalHash,
            SecurityStamp = "stamp-original"
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var service = new AuthService(db);
        var result = await service.AuthenticateAsync(user.Cedula, "ClaveCorrecta123!");

        Assert.Equal(AuthenticationOutcome.Success, result.Outcome);
        var stored = await db.Users.AsNoTracking().SingleAsync(candidate => candidate.Id == user.Id);
        Assert.Equal(originalHash, stored.PasswordHash);
        Assert.Equal("stamp-original", stored.SecurityStamp);
        Assert.Equal(0, stored.AccessFailedCount);
    }

    [Fact]
    public async Task AuthenticateAsync_LockedAccountWithCorrectPassword_StillReturnsInvalidCredentials()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = db;
        using var __ = connection;

        var user = new User
        {
            Id = 93,
            Cedula = "V-00000093",
            Name = "Supervisor 93",
            Username = "usuario93",
            FullName = "Supervisor 93",
            Role = UserRole.Admin,
            IsActive = true,
            PasswordHash = TestPasswordHashes.GetOrCreate("ClaveCorrecta123!"),
            LockoutEndUtc = DateTime.UtcNow.AddMinutes(5)
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        // #4 follow-up: pin the dummy verify — locked accounts must run exactly one
        // PBKDF2 check against the dummy hash (never the real hash), so removing the
        // dummy call (timing side-channel) fails this test even though outcome is unchanged.
        var calls = new List<(string Password, string Hash)>();
        var result = await CreateServiceWithSpy(db, calls).AuthenticateAsync(user.Cedula, "ClaveCorrecta123!");

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, result.Outcome);
        var (password, hash) = Assert.Single(calls);
        Assert.Equal("ClaveCorrecta123!", password);
        Assert.False(string.IsNullOrWhiteSpace(hash));
        Assert.NotEqual(user.PasswordHash, hash);
    }

    [Fact]
    public async Task AuthenticateAsync_InactiveAccountWithCorrectPassword_StillReturnsInvalidCredentials()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = db;
        using var __ = connection;

        var user = new User
        {
            Id = 94,
            Cedula = "V-00000094",
            Name = "Inactivo 94",
            Username = "usuario94",
            FullName = "Inactivo 94",
            Role = UserRole.Admin,
            IsActive = false,
            PasswordHash = TestPasswordHashes.GetOrCreate("ClaveCorrecta123!")
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var calls = new List<(string Password, string Hash)>();
        var result = await CreateServiceWithSpy(db, calls).AuthenticateAsync(user.Cedula, "ClaveCorrecta123!");

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, result.Outcome);
        var (password, hash) = Assert.Single(calls);
        Assert.Equal("ClaveCorrecta123!", password);
        Assert.False(string.IsNullOrWhiteSpace(hash));
        Assert.NotEqual(user.PasswordHash, hash);
    }

    [Fact]
    public async Task AuthenticateAsync_PasswordlessAccount_RunsDummyVerificationAndReturnsInvalidCredentials()
    {
        var (db, connection) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using var _ = db;
        using var __ = connection;

        var user = new User
        {
            Id = 95,
            Cedula = "V-00000095",
            Name = "Sin Clave 95",
            Username = "usuario95",
            FullName = "Sin Clave 95",
            Role = UserRole.Admin,
            IsActive = true,
            PasswordHash = string.Empty
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var calls = new List<(string Password, string Hash)>();
        var result = await CreateServiceWithSpy(db, calls).AuthenticateAsync(user.Cedula, "ClaveCorrecta123!");

        Assert.Equal(AuthenticationOutcome.InvalidCredentials, result.Outcome);
        var (password, hash) = Assert.Single(calls);
        Assert.Equal("ClaveCorrecta123!", password);
        Assert.False(string.IsNullOrWhiteSpace(hash));
    }

    private static AuthService CreateServiceWithSpy(
        SalesDbContext db,
        List<(string Password, string Hash)> calls)
    {
        var service = new AuthService(db);
        service.PasswordVerifier = (password, hash) =>
        {
            calls.Add((password, hash));
            return PasswordHasher.VerifyPassword(password, hash);
        };
        return service;
    }
}
