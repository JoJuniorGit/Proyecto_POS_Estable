using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Logging;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public class AuthService : IAuthService
{
    private static readonly string _dummyPasswordHash = PasswordHasher.HashPassword("dummy-ooac0f8b");

    private readonly SalesDbContext _db;
    private readonly IPasswordPolicyService _passwordPolicyService;
    private readonly ILogger<AuthService>? _logger;

    // #4 follow-up: seam interno para que las pruebas fijen que las rutas tempranas
    // (bloqueada/inactiva/sin contraseña) ejecutan la verificación dummy con el mismo
    // costo PBKDF2; null usa PasswordHasher directamente (sin costo en producción).
    internal Func<string, string, bool>? PasswordVerifier { get; set; }

    private bool VerifyPassword(string password, string storedHash)
        => (PasswordVerifier ?? PasswordHasher.VerifyPassword)(password, storedHash);

    public AuthService(
        SalesDbContext db,
        IPasswordPolicyService? passwordPolicyService = null,
        ILogger<AuthService>? logger = null)
    {
        _db = db;
        _passwordPolicyService = passwordPolicyService ?? new Core.Services.PasswordPolicyService();
        _logger = logger;
    }

    // AUD-12: this lookup MUST keep change tracking. The returned entity is mutated by the login
    // and change-password flows (AccessFailedCount, LockoutEndUtc, LastLoginUtc, SecurityStamp)
    // and persisted via SaveChangesAsync; AsNoTracking here would silently disable the
    // failed-attempt counter and the brute-force lockout.
    private async Task<bool> RegisterFailedAttemptAtomicallyAsync(User user, DateTime utcNow, CancellationToken cancellationToken)
    {
        bool lockedNow = LoginLockoutPolicy.RegisterFailedAttempt(user, utcNow);

        if (!_db.Database.IsRelational())
        {
            // InMemory (tests unitarios) no soporta ExecuteUpdate: se conserva el SaveChanges.
            await _db.SaveChangesAsync(cancellationToken);
            return lockedNow;
        }

        // LockoutEndUtc doubles as the window marker: both SET expressions read the pre-update
        // row, so an expired window restarts the counter at 1 instead of re-locking on the
        // stale count (immediate lockout only applies when the policy allows a single attempt).
        await _db.Users
            .Where(candidate => candidate.Id == user.Id
                && (candidate.LockoutEndUtc == null || candidate.LockoutEndUtc <= utcNow))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(
                    candidate => candidate.AccessFailedCount,
                    candidate => candidate.LockoutEndUtc != null && candidate.LockoutEndUtc <= utcNow
                        ? 1
                        : candidate.AccessFailedCount + 1)
                .SetProperty(
                    candidate => candidate.LockoutEndUtc,
                    candidate => candidate.LockoutEndUtc != null && candidate.LockoutEndUtc <= utcNow
                        ? (LoginLockoutPolicy.MaxFailedAttempts <= 1
                            ? utcNow.AddMinutes(LoginLockoutPolicy.LockoutMinutes)
                            : (DateTime?)null)
                        : (candidate.AccessFailedCount + 1 >= LoginLockoutPolicy.MaxFailedAttempts
                            ? utcNow.AddMinutes(LoginLockoutPolicy.LockoutMinutes)
                            : candidate.LockoutEndUtc)),
                cancellationToken);

        // La mutacion en memoria solo sirve para el log; el valor autoritativo es el UPDATE.
        _db.ChangeTracker.Clear();
        return lockedNow;
    }

    private async Task<User?> FindUserByCedulaAsync(string searchInput, CancellationToken cancellationToken = default)
    {
        var searchLower = searchInput.ToLower();
        var withV = searchInput.StartsWith("V-", StringComparison.OrdinalIgnoreCase) ? searchLower : "v-" + searchLower;
        var digitsOnly = Regex.Replace(searchInput, @"[^\d]", "");

        return await _db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == searchLower ||
                                                       u.Cedula.ToLower() == searchLower ||
                                                       u.Cedula.ToLower() == withV ||
                                                       (digitsOnly.Length > 0 && (u.Cedula.ToLower() == "v-" + digitsOnly || u.Cedula == digitsOnly)), cancellationToken);
    }

    public async Task<AuthenticationResult> AuthenticateAsync(string cedula, string password, CancellationToken cancellationToken = default)
    {
        var user = await FindUserByCedulaAsync(cedula, cancellationToken);
        var obfCedula = ObfuscateCedula(cedula);

        if (user == null)
        {
            VerifyPassword(password, _dummyPasswordHash);
            _logger?.LogWarning("Intento fallido de inicio de sesión: usuario {Username} no encontrado.", obfCedula);
            return new AuthenticationResult(AuthenticationOutcome.InvalidCredentials);
        }

        if (LoginLockoutPolicy.IsLockedOut(user, DateTime.UtcNow))
        {
            // #4: mismo costo PBKDF2 que la ruta de contraseña incorrecta, sin alterar el resultado.
            VerifyPassword(password ?? string.Empty, _dummyPasswordHash);
            _logger?.LogWarning(
                "Intento de acceso a cuenta bloqueada: usuario {Username}, bloqueada hasta {LockoutEndUtc}.",
                obfCedula,
                user.LockoutEndUtc);
            return new AuthenticationResult(AuthenticationOutcome.InvalidCredentials);
        }

        LoginLockoutPolicy.ClearExpiredLockout(user, DateTime.UtcNow);

        if (!user.IsActive)
        {
            // #4: mismo costo PBKDF2 que la ruta de contraseña incorrecta, sin alterar el resultado.
            VerifyPassword(password ?? string.Empty, _dummyPasswordHash);
            _logger?.LogWarning("Intento fallido de inicio de sesión: usuario {Username} inactivo.", obfCedula);
            return new AuthenticationResult(AuthenticationOutcome.InvalidCredentials);
        }

        if (string.IsNullOrWhiteSpace(user.PasswordHash))
        {
            // #4: mismo costo PBKDF2 que la ruta de contraseña incorrecta, sin alterar el resultado.
            VerifyPassword(password ?? string.Empty, _dummyPasswordHash);
            _logger?.LogWarning("Intento fallido de inicio de sesión: usuario {Username} sin contraseña configurada.", obfCedula);
            return new AuthenticationResult(AuthenticationOutcome.InvalidCredentials);
        }

        bool passwordMatches = !string.IsNullOrWhiteSpace(password) && VerifyPassword(password, user.PasswordHash);

        if (!passwordMatches)
        {
            // Lote 10 (S5): el contador y el lockout se persisten en un unico UPDATE atomico;
            // con User.xmin configurado, dos logins concurrentes ya no pueden pisarse.
            bool lockedNow = await RegisterFailedAttemptAtomicallyAsync(user, DateTime.UtcNow, cancellationToken);
            if (lockedNow)
            {
                _logger?.LogWarning(
                    "Usuario {Username} alcanzó {MaxAttempts} intentos fallidos; cuenta bloqueada por {LockoutMinutes} minutos.",
                    obfCedula,
                    LoginLockoutPolicy.MaxFailedAttempts,
                    LoginLockoutPolicy.LockoutMinutes);
            }
            _logger?.LogWarning(
                "Contraseña incorrecta para usuario {Username} (intento {Attempt}/{MaxAttempts}).",
                obfCedula,
                user.AccessFailedCount,
                LoginLockoutPolicy.MaxFailedAttempts);
            return new AuthenticationResult(AuthenticationOutcome.InvalidCredentials);
        }

        // Lote 10 residual: conservar los valores leídos para no pisar un cambio concurrente
        // de contraseña/security stamp con un UPDATE ciego.
        string originalPasswordHash = user.PasswordHash!;
        string? originalSecurityStamp = user.SecurityStamp;

        LoginLockoutPolicy.ResetOnSuccess(user);
        user.LastLoginUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(user.SecurityStamp))
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
        }

        // 8.204: rehash transparente de credenciales emitidas con la política anterior.
        if (PasswordHasher.NeedsRehash(user.PasswordHash))
        {
            user.PasswordHash = PasswordHasher.HashPassword(password);
        }

        if (!await PersistSuccessfulLoginAsync(user, originalPasswordHash, originalSecurityStamp, cancellationToken))
        {
            return new AuthenticationResult(AuthenticationOutcome.InvalidCredentials);
        }

        if (user.MustChangePassword)
        {
            return new AuthenticationResult(AuthenticationOutcome.PasswordChangeRequired);
        }

        return new AuthenticationResult(AuthenticationOutcome.Success, user);
    }

    /// <summary>
    /// Lote 10 (S5) + residual: persiste el exito del login con UPDATEs atomicos. Las columnas
    /// PasswordHash/SecurityStamp solo se escriben si el login realmente las cambio, y siempre
    /// con compare-and-swap contra el valor leido, para no revertir un reset/cambio de contraseña
    /// concurrente. Devuelve false si otra operacion gano la carrera (el login falla cerrado).
    /// </summary>
    private async Task<bool> PersistSuccessfulLoginAsync(
        User user,
        string originalPasswordHash,
        string? originalSecurityStamp,
        CancellationToken cancellationToken)
    {
        if (!_db.Database.IsRelational())
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }

        if (!string.Equals(user.PasswordHash, originalPasswordHash, StringComparison.Ordinal))
        {
            int passwordUpdated = await _db.Users
                .Where(candidate => candidate.Id == user.Id && candidate.PasswordHash == originalPasswordHash)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(candidate => candidate.PasswordHash, user.PasswordHash),
                    cancellationToken);
            if (passwordUpdated == 0)
            {
                _db.ChangeTracker.Clear();
                return false;
            }
        }

        if (!string.Equals(user.SecurityStamp, originalSecurityStamp, StringComparison.Ordinal))
        {
            int stampUpdated = await _db.Users
                .Where(candidate => candidate.Id == user.Id && candidate.SecurityStamp == originalSecurityStamp)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(candidate => candidate.SecurityStamp, user.SecurityStamp),
                    cancellationToken);
            if (stampUpdated == 0)
            {
                _db.ChangeTracker.Clear();
                return false;
            }
        }

        int sessionUpdated = await _db.Users
            .Where(candidate => candidate.Id == user.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(candidate => candidate.AccessFailedCount, 0)
                .SetProperty(candidate => candidate.LockoutEndUtc, (DateTime?)null)
                .SetProperty(candidate => candidate.LastLoginUtc, user.LastLoginUtc),
                cancellationToken);

        _db.ChangeTracker.Clear();
        return sessionUpdated > 0;
    }

    public async Task<PasswordChangeResult> ChangePasswordAsync(string cedula, string currentPassword, string newPassword, CancellationToken cancellationToken = default)
    {
        var user = await FindUserByCedulaAsync(cedula, cancellationToken);
        if (user == null)
        {
            PasswordHasher.VerifyPassword(currentPassword, _dummyPasswordHash);
            return new PasswordChangeResult(PasswordChangeOutcome.InvalidCredentials);
        }

        if (LoginLockoutPolicy.IsLockedOut(user, DateTime.UtcNow))
        {
            _logger?.LogWarning(
                "Cambio de contraseña denegado: usuario {Username} bloqueado temporalmente.",
                ObfuscateCedula(user.Username));
            return new PasswordChangeResult(PasswordChangeOutcome.InvalidCredentials);
        }

        LoginLockoutPolicy.ClearExpiredLockout(user, DateTime.UtcNow);

        if (!user.IsActive)
        {
            return new PasswordChangeResult(PasswordChangeOutcome.InvalidCredentials);
        }

        if (!PasswordHasher.VerifyPassword(currentPassword, user.PasswordHash))
        {
            bool lockedNow = await RegisterFailedAttemptAtomicallyAsync(user, DateTime.UtcNow, cancellationToken);
            if (lockedNow)
            {
                AppLogger.LogStructuredSecurity(
                    "ACCOUNT_LOCKED",
                    user.Id,
                    "auth/change-password",
                    (string?)null,
                    "Lockout",
                    new { Username = ObfuscateCedula(user.Username), LockoutMinutes = LoginLockoutPolicy.LockoutMinutes });
            }
            _logger?.LogWarning(
                "Contraseña actual incorrecta en change-password para usuario {Username} (intento {Attempt}/{MaxAttempts}).",
                ObfuscateCedula(user.Username),
                user.AccessFailedCount,
                LoginLockoutPolicy.MaxFailedAttempts);
            return new PasswordChangeResult(PasswordChangeOutcome.InvalidCredentials);
        }

        var (isPolicyValid, policyError) = _passwordPolicyService.ValidatePassword(newPassword, user.Username);
        if (!isPolicyValid)
        {
            return new PasswordChangeResult(PasswordChangeOutcome.PolicyViolation, PolicyError: policyError);
        }

        if (PasswordHasher.VerifyPassword(newPassword, user.PasswordHash))
        {
            return new PasswordChangeResult(
                PasswordChangeOutcome.PolicyViolation,
                PolicyError: "La nueva contraseña debe ser diferente a la actual.");
        }

        var newPasswordHash = PasswordHasher.HashPassword(newPassword);
        string newSecurityStamp = Guid.NewGuid().ToString("N");

        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(cancellationToken) : null;
            if (_db.Database.IsRelational())
            {
                await _db.Users
                    .Where(candidate => candidate.Id == user.Id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(candidate => candidate.AccessFailedCount, 0)
                        .SetProperty(candidate => candidate.LockoutEndUtc, (DateTime?)null)
                        .SetProperty(candidate => candidate.PasswordHash, newPasswordHash)
                        .SetProperty(candidate => candidate.MustChangePassword, false)
                        .SetProperty(candidate => candidate.SecurityStamp, newSecurityStamp),
                        cancellationToken);
                _db.ChangeTracker.Clear();
            }
            else
            {
                user.AccessFailedCount = 0;
                user.LockoutEndUtc = null;
                user.PasswordHash = newPasswordHash;
                user.MustChangePassword = false;
                user.SecurityStamp = newSecurityStamp;
                await _db.SaveChangesAsync(cancellationToken);
            }

            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }
        });

        AppLogger.LogStructuredSecurity(
            "PASSWORD_CHANGED",
            user.Id,
            "auth/change-password",
            (string?)null,
            "PasswordChanged",
            new { Username = ObfuscateCedula(user.Username) });
        return new PasswordChangeResult(PasswordChangeOutcome.Success, user.Id);
    }

    public async Task<UserDto?> GetCurrentUserAsync(int userId, CancellationToken cancellationToken = default)
    {
        // Read-only path: nothing mutates the entity afterwards, so AsNoTracking is safe here.
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user == null || !user.IsActive)
        {
            return null;
        }

        return UserDto.FromEntity(user);
    }

    private static string ObfuscateCedula(string? cedula)
    {
        if (string.IsNullOrWhiteSpace(cedula)) return "***";
        var c = cedula.Trim();
        if (c.Length <= 4) return new string('*', c.Length);
        var isPrefixed = c.Length > 2 && c[1] == '-';
        var prefix = isPrefixed ? c.Substring(0, 2) : "";
        var numberPart = isPrefixed ? c.Substring(2) : c;
        if (numberPart.Length <= 4) return prefix + new string('*', numberPart.Length);
        return prefix + "***" + numberPart.Substring(numberPart.Length - 4);
    }
}
