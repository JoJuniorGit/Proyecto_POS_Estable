using Core.Entities;
using Sales.Module.DTOs;
using System.Collections.Generic;

namespace Sales.Module.Interfaces;

/// <summary>
/// 8.150 (T2, design D2): maquina de estados de autorizaciones remotas. Create/dedupe,
/// resolucion race-safe (remota y local), expiracion y consumo single-use del token efimero.
/// La elevacion y la emision del token quedan fuera: el llamador resuelve el rol del viewer
/// y T3 emite el token; esta capa solo valida y consume.
/// </summary>
public interface IAuthorizationService
{
    Task<CreateAuthorizationResult> CreateAsync(
        CreateAuthorizationRequestDto request,
        CancellationToken cancellationToken = default);

    Task<ResolveAuthorizationResult> ResolveAsync(
        int requestId,
        int resolverUserId,
        string resolverName,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default);

    Task<LocalResolveResult> ResolveLocalAsync(
        int requestId,
        string username,
        string password,
        string? reason = null,
        CancellationToken cancellationToken = default,
        int? callerUserId = null,
        bool callerIsElevated = false);

    Task<int> ExpireStaleAsync(CancellationToken cancellationToken = default);

    Task<ConsumeAuthorizationResult> TryConsumeAsync(
        int requestId,
        int userId,
        AuthorizationActionType actionType,
        int? saleId,
        string contextHash,
        CancellationToken cancellationToken = default);

    Task<AuthorizationRequestDto?> GetAsync(
        int requestId,
        int viewerUserId,
        bool viewerIsElevated,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lote 11 (S3): solicitudes vigentes (Pending dentro de ventana y Approved sin consumir
    /// dentro del TTL del token) para el replay de supervisores y el endpoint REST de pendientes.
    /// </summary>
    Task<IReadOnlyList<AuthorizationRequestDto>> GetPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 8.151 (W1, design D4): cancelacion exclusiva del solicitante. La transicion
    /// Pending -> Cancelled es atomica, audita con resolver nulo y nunca pisa una resolucion
    /// terminal previa (Approved/Rejected/Expired/Cancelled).
    /// </summary>
    Task<CancelAuthorizationResult> CancelAsync(
        int requestId,
        int requesterUserId,
        CancellationToken cancellationToken = default);
}
