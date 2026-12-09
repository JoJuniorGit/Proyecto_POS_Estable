using Backend.API.Attributes;
using Backend.API.Services.Sync;
using Core.DTOs;
using Core.Logging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Backend.API.Controllers;

/// <summary>
/// Protocolo de sync del hub (handoff 01). El dispositivo se identifica con deviceId ligado al
/// usuario del JWT; un dispositivo revocado no puede pull ni push. La aplicación de cada cambio
/// la resuelve el handler de su entityType (política por entidad).
/// </summary>
[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager,Cashier")]
[ApiController]
[Route("api/sync")]
public class SyncController : ControllerBase
{
    private readonly SyncService _syncService;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;

    public SyncController(SyncService syncService, Core.Interfaces.ICurrentUserService currentUserService)
    {
        _syncService = syncService;
        _currentUserService = currentUserService;
    }

    [HttpPost("push")]
    public async Task<ActionResult<SyncPushResponse>> PushAsync(
        [FromBody] SyncPushRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || request.DeviceId == Guid.Empty)
        {
            return this.ApiBadRequest("deviceId es obligatorio.");
        }

        if (request.Changes is null)
        {
            return this.ApiBadRequest("changes es obligatorio.");
        }

        return Ok(await _syncService.PushAsync(request, cancellationToken));
    }

    [HttpGet("pull")]
    public async Task<ActionResult<SyncPullResponse>> PullAsync(
        [FromQuery] Guid deviceId,
        [FromQuery] long? afterSequence = null,
        [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty)
        {
            return this.ApiBadRequest("deviceId es obligatorio.");
        }

        return Ok(await _syncService.PullAsync(deviceId, afterSequence, limit, cancellationToken));
    }

    [HttpGet("snapshot")]
    public async Task<ActionResult<SyncSnapshotDto>> SnapshotAsync(
        [FromQuery] Guid deviceId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = SyncService.DefaultSnapshotPageSize,
        CancellationToken cancellationToken = default)
    {
        if (deviceId == Guid.Empty)
        {
            return this.ApiBadRequest("deviceId es obligatorio.");
        }

        return Ok(await _syncService.SnapshotAsync(deviceId, page, pageSize, cancellationToken));
    }

    /// <summary>Handoff 05: dispositivos activos y revocados para el panel de administración.</summary>
    [HttpGet("devices")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<IReadOnlyList<SyncDeviceDto>>> ListDevicesAsync(
        CancellationToken cancellationToken = default)
        => Ok(await _syncService.ListDevicesAsync(cancellationToken));

    [HttpPost("devices/{id:guid}/revoke")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<SyncDeviceDto>> RevokeAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var revoked = await _syncService.RevokeAsync(id, cancellationToken);

        AppLogger.LogSecurityAudit(
            $"[SYNC_DEVICE_REVOKED] Usuario '{_currentUserService.UserId ?? "desconocido"}' revocó el dispositivo '{id}' ({revoked.Name}/{revoked.Platform}).");

        return Ok(revoked);
    }

    /// <summary>
    /// Handoff 03: conciliación read-only de ventas offline aplicadas, movimientos, cuarentenas,
    /// negativos y diferencias entre el stock vivo y el derivado de los movimientos.
    /// </summary>
    [HttpGet("reconciliation")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<ActionResult<SyncReconciliationDto>> ReconciliationAsync(
        [FromServices] SyncReconciliationService reconciliationService,
        CancellationToken cancellationToken = default)
        => Ok(await reconciliationService.GetAsync(cancellationToken));
}
