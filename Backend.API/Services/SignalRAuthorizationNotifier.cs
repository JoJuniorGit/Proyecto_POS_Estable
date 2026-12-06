using System.Text.Json;
using Backend.API.Hubs;
using Core.Entities;
using Microsoft.AspNetCore.SignalR;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;

namespace Backend.API.Services;

/// <summary>
/// 8.150 (T4, design D4): traduce los eventos de dominio a SignalR. Las solicitudes se emiten
/// solo a role:elevated; la resolucion viaja al solicitante (con token) y a los elevados (sin
/// token, para cerrar sus modales); la expiracion viaja a ambos grupos.
/// </summary>
public class SignalRAuthorizationNotifier : IAuthorizationNotifier
{
    public const string RequestedEvent = "AuthorizationRequested";
    public const string ResolvedEvent = "AuthorizationResolved";
    public const string ExpiredEvent = "AuthorizationExpired";

    private readonly IHubContext<AuthorizationHub> _hubContext;
    private readonly Core.Interfaces.IManualPricePolicy? _manualPricePolicy;

    public SignalRAuthorizationNotifier(
        IHubContext<AuthorizationHub> hubContext,
        Core.Interfaces.IManualPricePolicy? manualPricePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(hubContext);
        _hubContext = hubContext;
        _manualPricePolicy = manualPricePolicy;
    }

    public async Task NotifyRequestCreatedAsync(AuthorizationRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var targetGroup = await ResolveApproverGroupAsync(request.ActionType, cancellationToken);
        await _hubContext.Clients.Group(targetGroup)
            .SendAsync(RequestedEvent, BuildRequestedPayload(request), cancellationToken);
    }

    private async Task<string> ResolveApproverGroupAsync(AuthorizationActionType actionType, CancellationToken cancellationToken)
    {
        if (actionType == AuthorizationActionType.CustomerAdvanceRefund)
        {
            return AuthorizationHub.AdminGroup;
        }

        if (actionType == AuthorizationActionType.ManualPriceOverride && _manualPricePolicy is not null)
        {
            var managerAllowed = await _manualPricePolicy.IsRoleAllowedToApproveAsync(UserRole.Manager, cancellationToken);
            return managerAllowed ? AuthorizationHub.ElevatedGroup : AuthorizationHub.AdminGroup;
        }

        return AuthorizationHub.ElevatedGroup;
    }

    /// <summary>
    /// Lote 11 (S3): mismo payload del push de creacion, reutilizado por el replay dirigido al
    /// supervisor recien conectado (ConnectionId) sin duplicar la forma del contrato.
    /// </summary>
    public static object BuildRequestedPayload(AuthorizationRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return new
        {
            requestId = request.Id,
            actionType = request.ActionType.ToString(),
            saleId = request.SaleId,
            requestedByName = request.RequestedByName,
            terminal = request.Terminal,
            context = ParseDisplayContext(request.ContextJson),
            createdAt = request.CreatedAt,
            expiresAt = request.ExpiresAt
        };
    }

    public async Task NotifyResolvedAsync(AuthorizationRequestDto request, string? token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requesterPayload = new
        {
            requestId = request.Id,
            status = request.Status.ToString(),
            approved = request.Status == AuthorizationStatus.Approved,
            resolvedByName = request.ResolvedByName,
            resolutionMode = request.ResolutionMode?.ToString(),
            reason = request.ResolutionReason,
            token
        };

        await _hubContext.Clients.Group(AuthorizationHub.UserGroup(request.RequestedByUserId))
            .SendAsync(ResolvedEvent, requesterPayload, cancellationToken);

        var closurePayload = new
        {
            requestId = request.Id,
            status = request.Status.ToString(),
            resolvedByName = request.ResolvedByName,
            resolutionMode = request.ResolutionMode?.ToString(),
            reason = request.ResolutionReason
        };

        await _hubContext.Clients.Group(AuthorizationHub.ElevatedGroup)
            .SendAsync(ResolvedEvent, closurePayload, cancellationToken);
    }

    public async Task NotifyExpiredAsync(AuthorizationRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var payload = new
        {
            requestId = request.Id,
            status = request.Status.ToString(),
            expiresAt = request.ExpiresAt,
            expiredAt = request.ResolvedAt
        };

        await _hubContext.Clients.Group(AuthorizationHub.UserGroup(request.RequestedByUserId))
            .SendAsync(ExpiredEvent, payload, cancellationToken);
        await _hubContext.Clients.Group(AuthorizationHub.ElevatedGroup)
            .SendAsync(ExpiredEvent, payload, cancellationToken);
    }

    private static JsonElement? ParseDisplayContext(string contextJson)
    {
        if (string.IsNullOrWhiteSpace(contextJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(contextJson);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
