using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Sales.Module.DTOs;

namespace Sales.Module.Interfaces;

public interface IManagementClaimService
{
    Task<ResourceClaimDto> ClaimAsync(
        string resourceType,
        int resourceId,
        int actingUserId,
        ClaimResourceRequestDto? request,
        bool canForce,
        CancellationToken cancellationToken = default);

    Task<ResourceClaimDto> HeartbeatAsync(
        string resourceType,
        int resourceId,
        int actingUserId,
        HeartbeatClaimRequestDto? request,
        CancellationToken cancellationToken = default);

    Task<ResourceClaimDto?> ReleaseAsync(
        string resourceType,
        int resourceId,
        int actingUserId,
        bool force,
        bool canForce,
        ReleaseClaimRequestDto? request,
        CancellationToken cancellationToken = default);

    Task<int> ReleaseAllForSessionAsync(
        int actingUserId,
        string? sessionId,
        CancellationToken cancellationToken = default);

    Task<Dictionary<int, ResourceClaimDto>> GetActiveClaimsMapAsync(
        string resourceType,
        IReadOnlyCollection<int> resourceIds,
        int? currentUserId,
        string? currentSessionId,
        CancellationToken cancellationToken = default);
}
