using System;
using System.Collections.Generic;
using System.Security.Claims;
using Core.Entities;

namespace Core.Helpers;

public readonly record struct ClosureRoleAssessment(
    bool HasRoleIdentity,
    bool IsElevated,
    bool IsSupervisor,
    bool IsAdminOrManager,
    bool IsCashier);

/// <summary>
/// Shared role-string assessment for blind daily closure authorization. Supervisor exists only
/// as a claim/role string because <see cref="UserRole"/> has no Supervisor member.
/// </summary>
public static class ClosureAuthorizationPolicy
{
    public const string ElevatedRoles = "Admin,Manager,Supervisor";
    public const string ManualCloseRoles = "Admin,Manager,Supervisor";
    public const string ShiftPaymentMethodsRoles = "Admin,Manager,Cashier";

    public static ClosureRoleAssessment Assess(ClaimsPrincipal? user, UserRole? currentUserRole)
    {
        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (user is not null)
        {
            foreach (var identity in user.Identities)
            {
                foreach (var claim in identity.Claims)
                {
                    if (!IsRoleClaimType(claim.Type))
                    {
                        continue;
                    }

                    foreach (string part in claim.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        roles.Add(part);
                    }
                }
            }
        }

        if (currentUserRole.HasValue)
        {
            roles.Add(currentUserRole.Value.ToString());
        }

        bool isSupervisor = roles.Contains("Supervisor");
        bool isAdminOrManager = roles.Contains("Admin") || roles.Contains("Manager");
        return new ClosureRoleAssessment(
            HasRoleIdentity: roles.Count > 0,
            IsElevated: isAdminOrManager || isSupervisor,
            IsSupervisor: isSupervisor,
            IsAdminOrManager: isAdminOrManager,
            IsCashier: roles.Contains("Cashier") || roles.Contains("Cajero"));
    }

    public static string? ResolveActorId(string? currentUserId, ClaimsPrincipal? user)
    {
        if (!string.IsNullOrWhiteSpace(currentUserId))
        {
            return currentUserId;
        }

        return user?.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? user?.FindFirst("sub")?.Value;
    }

    private static bool IsRoleClaimType(string? type)
        => string.Equals(type, ClaimTypes.Role, StringComparison.Ordinal)
            || string.Equals(type, "role", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "roles", StringComparison.OrdinalIgnoreCase);
}
