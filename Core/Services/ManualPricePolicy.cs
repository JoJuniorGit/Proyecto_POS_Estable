using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.Constants;
using Core.Entities;
using Core.Interfaces;

namespace Core.Services;

public sealed class ManualPricePolicy : IManualPricePolicy
{
    public const string DefaultAllowedRolesCsv = "Admin,Manager";

    public static readonly IReadOnlyList<UserRole> SupportedRoles = new[]
    {
        UserRole.Admin,
        UserRole.Manager,
        UserRole.Cashier
    };

    public static readonly IReadOnlyList<UserRole> DefaultAllowedRoles = new[]
    {
        UserRole.Admin,
        UserRole.Manager
    };

    private readonly ISystemSettingsService _settingsService;

    public ManualPricePolicy(ISystemSettingsService settingsService)
    {
        ArgumentNullException.ThrowIfNull(settingsService);
        _settingsService = settingsService;
    }

    public async Task<IReadOnlyList<UserRole>> GetAllowedRolesAsync(CancellationToken cancellationToken = default)
    {
        var raw = await _settingsService.GetSettingAsync(SettingKeys.ManualPriceOverrideAllowedRoles);
        return ParseStoredOrDefault(raw);
    }

    public async Task<bool> IsRoleAllowedDirectOverrideAsync(UserRole role, CancellationToken cancellationToken = default)
    {
        if (role == UserRole.Admin)
        {
            return true;
        }

        if (role is not (UserRole.Manager or UserRole.Cashier))
        {
            return false;
        }

        var allowed = await GetAllowedRolesAsync(cancellationToken);
        return allowed.Contains(role);
    }

    public async Task<bool> IsRoleAllowedToApproveAsync(UserRole role, CancellationToken cancellationToken = default)
    {
        if (role == UserRole.Admin)
        {
            return true;
        }

        if (role != UserRole.Manager)
        {
            return false;
        }

        var allowed = await GetAllowedRolesAsync(cancellationToken);
        return allowed.Contains(UserRole.Manager);
    }

    public async Task<IReadOnlyList<UserRole>> SetAllowedRolesAsync(IEnumerable<string> roles, CancellationToken cancellationToken = default)
    {
        if (!TryParseAndValidate(roles, out var normalized, out var error))
        {
            throw new ArgumentException(error ?? "Lista de roles inválida para edición de precio manual.", nameof(roles));
        }

        await _settingsService.SetSettingAsync(SettingKeys.ManualPriceOverrideAllowedRoles, FormatCsv(normalized));
        return normalized;
    }

    public static IReadOnlyList<UserRole> ParseStoredOrDefault(string? storedCsv)
    {
        if (string.IsNullOrWhiteSpace(storedCsv))
        {
            return DefaultAllowedRoles;
        }

        var parsed = new HashSet<UserRole> { UserRole.Admin };
        foreach (var token in storedCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<UserRole>(token, ignoreCase: true, out var role)
                && SupportedRoles.Contains(role))
            {
                parsed.Add(role);
            }
        }

        return SupportedRoles.Where(parsed.Contains).ToArray();
    }

    public static bool TryParseAndValidate(
        IEnumerable<string>? rawRoles,
        out IReadOnlyList<UserRole> normalizedRoles,
        out string? error)
    {
        normalizedRoles = Array.Empty<UserRole>();
        error = null;

        if (rawRoles is null)
        {
            error = "Debe especificar la lista de roles permitidos para precio manual.";
            return false;
        }

        var parsed = new HashSet<UserRole>();
        foreach (var item in rawRoles)
        {
            var token = item?.Trim();
            if (string.IsNullOrEmpty(token))
            {
                error = "La lista de roles contiene un valor vacío.";
                return false;
            }

            if (!Enum.TryParse<UserRole>(token, ignoreCase: true, out var role) || !Enum.IsDefined(role))
            {
                error = $"Rol desconocido '{token}'. Roles válidos: Admin, Manager, Cashier.";
                return false;
            }

            if (!SupportedRoles.Contains(role))
            {
                error = $"El rol '{role}' no está permitido para edición de precio manual.";
                return false;
            }

            parsed.Add(role);
        }

        if (!parsed.Contains(UserRole.Admin))
        {
            error = "El rol Administrador (Admin) es obligatorio y no puede removerse.";
            return false;
        }

        normalizedRoles = SupportedRoles.Where(parsed.Contains).ToArray();
        return true;
    }

    public static string FormatCsv(IEnumerable<UserRole> roles)
        => string.Join(",", SupportedRoles.Where(roles.Contains).Select(r => r.ToString()));
}
