using Core.Constants;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Security;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

public class UserService : IUserService
{
    private const int AdminUsersAdvisoryLockClass = 11;
    private const int AdminUsersAdvisoryLockKey = 0;

    private readonly SalesDbContext _db;
    private readonly IPasswordPolicyService _passwordPolicyService;

    public UserService(SalesDbContext db, IPasswordPolicyService? passwordPolicyService = null)
    {
        _db = db;
        _passwordPolicyService = passwordPolicyService ?? new Core.Services.PasswordPolicyService();
    }

    public async Task<IEnumerable<UserDto>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        return await _db.Users
            .AsNoTracking()
            .OrderBy(u => u.Name)
            .Select(u => new UserDto
            {
                Id = u.Id,
                Cedula = u.Cedula,
                Name = string.IsNullOrWhiteSpace(u.Name) ? u.FullName : u.Name,
                Role = u.Role,
                IsActive = u.IsActive,
                // Model A (S3): same normalization as UserDto.FromEntity, expressed for SQL
                // translation so the list read stays a single projection.
                CanCloseCashDrawer = u.Role == UserRole.Admin
                    || (u.Role != UserRole.Driver && u.CanCloseCashDrawer),
                CanCloseDailySales = u.Role == UserRole.Admin
                    || (u.Role != UserRole.Driver && u.CanCloseDailySales)
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<UserDto?> GetUserAsync(int id, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == id, cancellationToken);

        if (user == null) return null;

        return UserDto.FromEntity(user);
    }

    public async Task<string?> GetUserNameByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == id)
            .Select(u => string.IsNullOrWhiteSpace(u.Name) ? u.FullName : u.Name)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<UserCreatedDto> CreateUserAsync(CreateUserDto dto, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Cedula) || string.IsNullOrWhiteSpace(dto.Name))
        {
            throw new ArgumentException("Usuario y Nombre son campos requeridos.");
        }

        var usernameClean = dto.Cedula.Trim();
        var usernameLower = usernameClean.ToLower();
        var existing = _db.Database.IsNpgsql()
            ? await _db.Users.AnyAsync(
                u => EF.Functions.ILike(u.Cedula, usernameClean) || EF.Functions.ILike(u.Username, usernameClean),
                cancellationToken)
            : await _db.Users.AnyAsync(
                u => u.Cedula.ToLower() == usernameLower || u.Username.ToLower() == usernameLower,
                cancellationToken);
        if (existing)
        {
            throw new InvalidOperationException("Ya existe un usuario registrado con ese nombre de usuario.");
        }

        string rawPassword;
        bool mustChange;
        if (!string.IsNullOrWhiteSpace(dto.Password))
        {
            var (isPolicyValid, policyError) = _passwordPolicyService.ValidatePassword(dto.Password, usernameClean);
            if (!isPolicyValid)
            {
                throw new ArgumentException(policyError ?? "La contraseña no cumple con la política de seguridad.");
            }
            rawPassword = dto.Password.Trim();
            mustChange = false;
        }
        else
        {
            rawPassword = _passwordPolicyService.GenerateSecureTemporaryPassword(12);
            mustChange = true;
        }

        var user = new User
        {
            Cedula = usernameClean,
            Name = dto.Name.Trim(),
            FullName = dto.Name.Trim(),
            Username = usernameClean,
            Role = dto.Role,
            PasswordHash = PasswordHasher.HashPassword(rawPassword),
            IsActive = true,
            MustChangePassword = mustChange,
            // Model A (S3): Admin always true, Driver always false, others persist the grant.
            CanCloseCashDrawer = UserDto.NormalizeClosePermission(dto.Role, dto.CanCloseCashDrawer),
            CanCloseDailySales = UserDto.NormalizeClosePermission(dto.Role, dto.CanCloseDailySales),
            SecurityStamp = Guid.NewGuid().ToString("N")
        };

        _db.Users.Add(user);
        await _db.SaveChangesAsync(cancellationToken);

        return new UserCreatedDto
        {
            Id = user.Id,
            Cedula = user.Cedula,
            Name = user.Name,
            Role = user.Role,
            IsActive = user.IsActive,
            CanCloseCashDrawer = user.CanCloseCashDrawer,
            CanCloseDailySales = user.CanCloseDailySales,
            MustChangePassword = mustChange,
            TemporaryPassword = mustChange ? rawPassword : null
        };
    }

    public async Task<(UserDto User, bool CredentialsOrRoleChanged)> UpdateUserAsync(int id, UpdateUserDto dto, int? currentUserId, CancellationToken cancellationToken = default)
    {
        // Lote 10 residual: un intento de login fallido concurrente cambia xmin. Se reintenta una
        // sola vez con el usuario recargado; si el conflicto persiste, se propaga.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return await UpdateUserAsyncCoreAsync(id, dto, currentUserId, cancellationToken);
            }
            catch (DbUpdateConcurrencyException) when (attempt == 0)
            {
                _db.ChangeTracker.Clear();
            }
        }

        throw new DbUpdateConcurrencyException("El usuario fue modificado por otra operación. Reintente.");
    }

    private async Task AcquireAdminMutationLockAsync(CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            await _db.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock({0}, {1})",
                new object[] { AdminUsersAdvisoryLockClass, AdminUsersAdvisoryLockKey },
                cancellationToken);
        }
    }

    private async Task EnsureAnotherActiveAdminExistsAsync(int excludedUserId, string errorMessage, CancellationToken cancellationToken)
    {
        bool anotherActiveAdminExists = await _db.Users.AnyAsync(
            candidate => candidate.Id != excludedUserId && candidate.IsActive && candidate.Role == UserRole.Admin,
            cancellationToken);
        if (!anotherActiveAdminExists)
        {
            throw new InvalidOperationException(errorMessage);
        }
    }

    private async Task<(UserDto User, bool CredentialsOrRoleChanged)> UpdateUserAsyncCoreAsync(int id, UpdateUserDto dto, int? currentUserId, CancellationToken cancellationToken)
    {
        bool isRetry = false;
        return await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (isRetry)
            {
                _db.ChangeTracker.Clear();
            }
            isRetry = true;

            await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(cancellationToken) : null;

            await AcquireAdminMutationLockAsync(cancellationToken);

            var user = await _db.Users.FindAsync(new object[] { id }, cancellationToken);
            if (user == null) throw new KeyNotFoundException("Usuario no encontrado.");

            // LOTE 22B (S2): un update parcial (solo nombre/cédula) conserva el rol y el estado
            // persistidos. Los guardas y la rotación del sello usan los valores efectivos; los
            // defaults del DTO ya no degradan ni reactivan cuentas.
            var effectiveRole = dto.Role ?? user.Role;
            bool effectiveIsActive = dto.IsActive ?? user.IsActive;

            // Model A (S3): omitted flags keep the stored grant; Admin/Driver roles then
            // normalize the result (Admin always true, Driver always false).
            bool effectiveCanCloseCashDrawer = UserDto.NormalizeClosePermission(
                effectiveRole,
                dto.CanCloseCashDrawer ?? user.CanCloseCashDrawer);
            bool effectiveCanCloseDailySales = UserDto.NormalizeClosePermission(
                effectiveRole,
                dto.CanCloseDailySales ?? user.CanCloseDailySales);

            bool isMainAdmin = SecurityConstants.IsRootAdmin(user.Cedula, user.Username);
            if (isMainAdmin)
            {
                if (!effectiveIsActive)
                {
                    throw new InvalidOperationException("El Administrador principal del sistema no puede ser desactivado.");
                }
                if (effectiveRole != UserRole.Admin)
                {
                    throw new InvalidOperationException("El Administrador principal del sistema no puede cambiar de rol.");
                }
                if (!string.Equals(dto.Cedula.Trim(), user.Cedula, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("El Administrador principal del sistema no puede cambiar su cédula o nombre de usuario.");
                }
            }

            if (currentUserId.HasValue && id == currentUserId.Value && !effectiveIsActive)
            {
                throw new InvalidOperationException("No puede desactivar su propia cuenta de usuario en sesión.");
            }

            // Lote 14A (S8): protect every active Admin, including installer-created accounts;
            // the root checks above cover only the hardcoded owner.
            bool wasActiveAdmin = user.IsActive && user.Role == UserRole.Admin;

            if (wasActiveAdmin && (effectiveRole != UserRole.Admin || !effectiveIsActive))
            {
                await EnsureAnotherActiveAdminExistsAsync(
                    id,
                    "No se puede degradar ni desactivar al último Administrador activo del sistema.",
                    cancellationToken);
            }

            var usernameClean = dto.Cedula.Trim();
            var usernameLower = usernameClean.ToLower();
            var existingUser = _db.Database.IsNpgsql()
                ? await _db.Users.AnyAsync(
                    u => (EF.Functions.ILike(u.Cedula, usernameClean) || EF.Functions.ILike(u.Username, usernameClean)) && u.Id != id,
                    cancellationToken)
                : await _db.Users.AnyAsync(
                    u => (u.Cedula.ToLower() == usernameLower || u.Username.ToLower() == usernameLower) && u.Id != id,
                    cancellationToken);
            if (existingUser)
            {
                throw new InvalidOperationException("El nombre de usuario especificado ya pertenece a otro usuario.");
            }

            bool credentialsOrRoleChanged = false;
            if (!string.IsNullOrWhiteSpace(dto.Password))
            {
                var (isPolicyValid, policyError) = _passwordPolicyService.ValidatePassword(dto.Password, user.Username);
                if (!isPolicyValid)
                {
                    throw new ArgumentException(policyError ?? "La contraseña no cumple con la política de seguridad.");
                }
                user.PasswordHash = PasswordHasher.HashPassword(dto.Password.Trim());
                user.MustChangePassword = false;
                credentialsOrRoleChanged = true;
            }

            // Model A (S3): a close-permission change rotates the SecurityStamp exactly like a
            // role/active change, so a revoked grant kills the live session instead of the JWT.
            if (user.Role != effectiveRole
                || user.IsActive != effectiveIsActive
                || user.CanCloseCashDrawer != effectiveCanCloseCashDrawer
                || user.CanCloseDailySales != effectiveCanCloseDailySales)
            {
                credentialsOrRoleChanged = true;
            }

            user.Cedula = isMainAdmin ? user.Cedula : usernameClean;
            user.Username = isMainAdmin ? user.Username : usernameClean;
            user.Name = dto.Name.Trim();
            user.FullName = dto.Name.Trim();
            if (dto.Role.HasValue)
            {
                user.Role = effectiveRole;
            }
            if (dto.IsActive.HasValue)
            {
                user.IsActive = effectiveIsActive;
            }
            user.CanCloseCashDrawer = effectiveCanCloseCashDrawer;
            user.CanCloseDailySales = effectiveCanCloseDailySales;

            if (credentialsOrRoleChanged)
            {
                user.SecurityStamp = Guid.NewGuid().ToString("N");
            }
            await _db.SaveChangesAsync(cancellationToken);
            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }

            return (UserDto.FromEntity(user), credentialsOrRoleChanged);
        });
    }

    public async Task SoftDeleteUserAsync(int id, int? currentUserId, CancellationToken cancellationToken = default)
    {
        bool isRetry = false;
        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (isRetry)
            {
                _db.ChangeTracker.Clear();
            }
            isRetry = true;

            await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(cancellationToken) : null;

            await AcquireAdminMutationLockAsync(cancellationToken);

            var user = await _db.Users.FindAsync(new object[] { id }, cancellationToken);
            if (user == null) throw new KeyNotFoundException("Usuario no encontrado.");

            if (SecurityConstants.IsRootAdmin(user.Cedula, user.Username))
            {
                throw new InvalidOperationException("El Administrador principal del sistema no puede ser desactivado.");
            }

            if (currentUserId.HasValue && id == currentUserId.Value)
            {
                throw new InvalidOperationException("No puede desactivar su propia cuenta de usuario en sesión.");
            }

            // Lote 14A (S8): soft-deleting must never leave the system without an active Admin.
            if (user.IsActive && user.Role == UserRole.Admin)
            {
                await EnsureAnotherActiveAdminExistsAsync(
                    id,
                    "No se puede desactivar al último Administrador activo del sistema.",
                    cancellationToken);
            }

            string newStamp = Guid.NewGuid().ToString("N");
            if (_db.Database.IsRelational())
            {
                await _db.Users
                    .Where(candidate => candidate.Id == id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(candidate => candidate.IsActive, false)
                        .SetProperty(candidate => candidate.SecurityStamp, newStamp),
                        cancellationToken);
                _db.ChangeTracker.Clear();
            }
            else
            {
                user.IsActive = false;
                user.SecurityStamp = newStamp;
                await _db.SaveChangesAsync(cancellationToken);
            }

            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }
        });
    }

    public async Task ReactivateUserAsync(int id, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.FindAsync(new object[] { id }, cancellationToken);
        if (user == null) throw new KeyNotFoundException("Usuario no encontrado.");

        string newStamp = Guid.NewGuid().ToString("N");
        if (_db.Database.IsRelational())
        {
            await _db.Users
                .Where(candidate => candidate.Id == id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(candidate => candidate.IsActive, true)
                    .SetProperty(candidate => candidate.SecurityStamp, newStamp),
                    cancellationToken);
            _db.ChangeTracker.Clear();
        }
        else
        {
            user.IsActive = true;
            user.SecurityStamp = newStamp;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<string> UnlockUserAsync(int id, int? adminId, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.FindAsync(new object[] { id }, cancellationToken);
        if (user == null) throw new KeyNotFoundException("Usuario no encontrado.");

        if (!user.IsActive)
        {
            throw new InvalidOperationException("No se puede desbloquear una cuenta de usuario inactiva o deshabilitada.");
        }

        // Lote 10 residual: un intento de login fallido concurrente cambia xmin; un UPDATE
        // atómico evita un DbUpdateConcurrencyException espurio al desbloquear.
        if (_db.Database.IsRelational())
        {
            await _db.Users
                .Where(candidate => candidate.Id == id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(candidate => candidate.AccessFailedCount, 0)
                    .SetProperty(candidate => candidate.LockoutEndUtc, (DateTime?)null),
                    cancellationToken);
            _db.ChangeTracker.Clear();
        }
        else
        {
            user.AccessFailedCount = 0;
            user.LockoutEndUtc = null;
            await _db.SaveChangesAsync(cancellationToken);
        }

        return user.Username;
    }

    public async Task<ResetTemporaryPasswordResponseDto> ResetTemporaryPasswordAsync(int id, int? adminId, CancellationToken cancellationToken = default)
    {
        var user = await _db.Users.FindAsync(new object[] { id }, cancellationToken);
        if (user == null) throw new KeyNotFoundException("Usuario no encontrado.");

        if (!user.IsActive)
        {
            throw new InvalidOperationException("No se puede restablecer la contraseña de un usuario inactivo o deshabilitado.");
        }

        var temporaryPassword = _passwordPolicyService.GenerateSecureTemporaryPassword(12);
        var temporaryPasswordHash = PasswordHasher.HashPassword(temporaryPassword);
        string newSecurityStamp = Guid.NewGuid().ToString("N");

        await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(cancellationToken) : null;
            if (_db.Database.IsRelational())
            {
                // Lote 10 residual: reset autoritativo con UPDATE atómico; no compite con el
                // contador de intentos que un login fallido concurrente pueda estar tocando.
                await _db.Users
                    .Where(candidate => candidate.Id == id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(candidate => candidate.PasswordHash, temporaryPasswordHash)
                        .SetProperty(candidate => candidate.MustChangePassword, true)
                        .SetProperty(candidate => candidate.SecurityStamp, newSecurityStamp)
                        .SetProperty(candidate => candidate.AccessFailedCount, 0)
                        .SetProperty(candidate => candidate.LockoutEndUtc, (DateTime?)null),
                        cancellationToken);
                _db.ChangeTracker.Clear();
            }
            else
            {
                user.PasswordHash = temporaryPasswordHash;
                user.MustChangePassword = true;
                user.SecurityStamp = newSecurityStamp;
                user.AccessFailedCount = 0;
                user.LockoutEndUtc = null;
                await _db.SaveChangesAsync(cancellationToken);
            }
            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }
        });

        return new ResetTemporaryPasswordResponseDto
        {
            UserId = user.Id,
            TemporaryPassword = temporaryPassword,
            Message = "Contraseña temporal regenerada exitosamente. Debe ser cambiada en el próximo inicio de sesión."
        };
    }
}
