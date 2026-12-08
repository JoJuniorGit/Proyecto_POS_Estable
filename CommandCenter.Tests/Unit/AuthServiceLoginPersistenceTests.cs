using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.Fixtures;
using Core.Entities;
using Core.Interfaces;
using Core.Security;
using Microsoft.EntityFrameworkCore;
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
}
