using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Core.DTOs;
using Sales.Module.DTOs;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

public partial class SalesController
{
    [HttpPost("{id}/claim")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<SaleDto>> ClaimSaleAsync(int id, [FromBody] ClaimSaleRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            return this.ApiBadRequest("La acción debe ser 'Editing' o 'Checkout'.");
        }

        var actionValue = request.Action?.Trim();
        SaleClaimAction action;
        if (string.Equals(actionValue, nameof(SaleClaimAction.Editing), StringComparison.OrdinalIgnoreCase))
        {
            action = SaleClaimAction.Editing;
        }
        else if (string.Equals(actionValue, nameof(SaleClaimAction.Checkout), StringComparison.OrdinalIgnoreCase))
        {
            action = SaleClaimAction.Checkout;
        }
        else
        {
            return this.ApiBadRequest("La acción debe ser 'Editing' o 'Checkout'.");
        }

        if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para retomar esta venta.");
        }

        try
        {
            var sale = await _salesService.ClaimSaleAsync(id, action, GetActorUserId(), cancellationToken);
            return Ok(sale);
        }
        catch (SaleLockedException ex)
        {
            var pd = new SaleLockedProblemDetails
            {
                Status = Microsoft.AspNetCore.Http.StatusCodes.Status409Conflict,
                Title = "Conflict",
                Detail = ex.Message,
                Type = "https://httpstatuses.com/409",
                Instance = HttpContext?.Request.Path.Value,
                ClaimedByUserId = ex.ClaimedByUserId,
                ClaimedByUserName = ex.ClaimedByUserName,
                ClaimAction = ex.ClaimAction,
                ClaimedAtUtc = ex.ClaimedAtUtc
            };
            pd.Extensions["message"] = ex.Message;
            pd.Extensions["claimedByUserId"] = ex.ClaimedByUserId;
            pd.Extensions["claimedByUserName"] = ex.ClaimedByUserName;
            pd.Extensions["claimAction"] = ex.ClaimAction;
            pd.Extensions["claimedAtUtc"] = ex.ClaimedAtUtc;
            pd.Extensions["traceId"] = System.Diagnostics.Activity.Current?.Id ?? HttpContext?.TraceIdentifier;
            return new ConflictObjectResult(pd);
        }
    }

    [HttpPost("{id}/release")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<SaleDto>> ReleaseSaleAsync(int id, [FromQuery] bool force = false, CancellationToken cancellationToken = default)
    {
        if (force && !User.IsInRole("Admin") && !User.IsInRole("Manager"))
        {
            return this.ApiForbidden("Solo Administradores o Supervisores pueden liberar el bloqueo de otro cajero.");
        }

        if (!await IsAuthorizedForSaleAsync(id, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para liberar esta venta.");
        }

        var sale = await _salesService.ReleaseSaleAsync(id, GetActorUserId(), force, cancellationToken);
        return Ok(sale);
    }

    [HttpPost("pending-pickups/{saleId:int}/claim")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<ResourceClaimDto>> ClaimPendingPickupAsync(
        int saleId,
        [FromBody] ClaimResourceRequestDto? request = null,
        [FromQuery] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_claimService == null)
        {
            return this.ApiBadRequest("El servicio de bloqueo de gestión no está disponible.");
        }

        if (!await IsAuthorizedForSaleAsync(saleId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para gestionar este retiro pendiente.");
        }

        var canForce = IsClaimForceAuthorized();
        var effectiveForce = force || (request?.Takeover ?? false);
        if (effectiveForce && !canForce)
        {
            return this.ApiForbidden("Solo Administradores o Supervisores pueden tomar el control del reclamo de otro cajero.");
        }

        var normalizedRequest = NormalizeClaimRequest(request, effectiveForce);
        try
        {
            var claim = await _claimService.ClaimAsync(
                ClaimResourceTypes.PendingPickup,
                saleId,
                GetActorUserId() ?? 0,
                normalizedRequest,
                canForce,
                cancellationToken);
            return Ok(claim);
        }
        catch (ResourceLockedException ex)
        {
            return BuildResourceLockedConflictResult(ex);
        }
        catch (System.Collections.Generic.KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiConflict(ex.Message);
        }
    }

    [HttpPost("pending-pickups/{saleId:int}/heartbeat")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<ResourceClaimDto>> HeartbeatPendingPickupAsync(
        int saleId,
        [FromBody] HeartbeatClaimRequestDto? request = null,
        CancellationToken cancellationToken = default)
    {
        if (_claimService == null)
        {
            return this.ApiBadRequest("El servicio de bloqueo de gestión no está disponible.");
        }

        if (!await IsAuthorizedForSaleAsync(saleId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para renovar este retiro pendiente.");
        }

        var normalizedRequest = NormalizeHeartbeatRequest(request);
        try
        {
            var claim = await _claimService.HeartbeatAsync(
                ClaimResourceTypes.PendingPickup,
                saleId,
                GetActorUserId() ?? 0,
                normalizedRequest,
                cancellationToken);
            return Ok(claim);
        }
        catch (ResourceLockedException ex)
        {
            return BuildResourceLockedConflictResult(ex);
        }
    }

    [HttpPost("pending-pickups/{saleId:int}/release")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<IActionResult> ReleasePendingPickupAsync(
        int saleId,
        [FromQuery] bool force = false,
        [FromBody] ReleaseClaimRequestDto? request = null,
        CancellationToken cancellationToken = default)
    {
        if (_claimService == null)
        {
            return this.ApiBadRequest("El servicio de bloqueo de gestión no está disponible.");
        }

        var canForce = IsClaimForceAuthorized();
        var effectiveForce = force;
        if (effectiveForce && !canForce)
        {
            return this.ApiForbidden("Solo Administradores o Supervisores pueden liberar el bloqueo de otro cajero.");
        }

        if (!await IsAuthorizedForSaleAsync(saleId, cancellationToken))
        {
            return this.ApiForbidden("Acceso denegado: no tiene permisos para liberar este retiro pendiente.");
        }

        var normalizedRequest = NormalizeReleaseRequest(request);
        try
        {
            var result = await _claimService.ReleaseAsync(
                ClaimResourceTypes.PendingPickup,
                saleId,
                GetActorUserId() ?? 0,
                effectiveForce,
                canForce,
                normalizedRequest,
                cancellationToken);
            return Ok(new { released = true, claim = result });
        }
        catch (ResourceLockedException ex)
        {
            return BuildResourceLockedConflictResult(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            return this.ApiForbidden(ex.Message);
        }
    }

    [HttpPost("customers/{customerId:int}/credit-claim")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<ResourceClaimDto>> ClaimCustomerCreditAsync(
        int customerId,
        [FromBody] ClaimResourceRequestDto? request = null,
        [FromQuery] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_claimService == null)
        {
            return this.ApiBadRequest("El servicio de bloqueo de gestión no está disponible.");
        }

        var canForce = IsClaimForceAuthorized();
        var effectiveForce = force || (request?.Takeover ?? false);
        if (effectiveForce && !canForce)
        {
            return this.ApiForbidden("Solo Administradores o Supervisores pueden tomar el control del reclamo de otro cajero.");
        }

        var normalizedRequest = NormalizeClaimRequest(request, effectiveForce);
        try
        {
            var claim = await _claimService.ClaimAsync(
                ClaimResourceTypes.CreditCustomer,
                customerId,
                GetActorUserId() ?? 0,
                normalizedRequest,
                canForce,
                cancellationToken);
            return Ok(claim);
        }
        catch (ResourceLockedException ex)
        {
            return BuildResourceLockedConflictResult(ex);
        }
        catch (System.Collections.Generic.KeyNotFoundException ex)
        {
            return this.ApiNotFound(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiConflict(ex.Message);
        }
    }

    [HttpPost("customers/{customerId:int}/credit-heartbeat")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<ResourceClaimDto>> HeartbeatCustomerCreditAsync(
        int customerId,
        [FromBody] HeartbeatClaimRequestDto? request = null,
        CancellationToken cancellationToken = default)
    {
        if (_claimService == null)
        {
            return this.ApiBadRequest("El servicio de bloqueo de gestión no está disponible.");
        }

        var normalizedRequest = NormalizeHeartbeatRequest(request);
        try
        {
            var claim = await _claimService.HeartbeatAsync(
                ClaimResourceTypes.CreditCustomer,
                customerId,
                GetActorUserId() ?? 0,
                normalizedRequest,
                cancellationToken);
            return Ok(claim);
        }
        catch (ResourceLockedException ex)
        {
            return BuildResourceLockedConflictResult(ex);
        }
    }

    [HttpPost("customers/{customerId:int}/credit-release")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<IActionResult> ReleaseCustomerCreditAsync(
        int customerId,
        [FromQuery] bool force = false,
        [FromBody] ReleaseClaimRequestDto? request = null,
        CancellationToken cancellationToken = default)
    {
        if (_claimService == null)
        {
            return this.ApiBadRequest("El servicio de bloqueo de gestión no está disponible.");
        }

        var canForce = IsClaimForceAuthorized();
        var effectiveForce = force;
        if (effectiveForce && !canForce)
        {
            return this.ApiForbidden("Solo Administradores o Supervisores pueden liberar el bloqueo de otro cajero.");
        }

        var normalizedRequest = NormalizeReleaseRequest(request);
        try
        {
            var result = await _claimService.ReleaseAsync(
                ClaimResourceTypes.CreditCustomer,
                customerId,
                GetActorUserId() ?? 0,
                effectiveForce,
                canForce,
                normalizedRequest,
                cancellationToken);
            return Ok(new { released = true, claim = result });
        }
        catch (ResourceLockedException ex)
        {
            return BuildResourceLockedConflictResult(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            return this.ApiForbidden(ex.Message);
        }
    }

    private bool IsClaimForceAuthorized()
        => User.IsInRole("Admin") || User.IsInRole("Manager");

    private string? ResolveClaimSessionId()
    {
        var raw = Request?.Headers[ClaimSessionHeader].ToString();
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private string? ResolveClaimTerminal()
    {
        var raw = Request?.Headers[ClaimTerminalHeader].ToString();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            return raw.Trim();
        }

        var platform = Request?.Headers["X-Client-Platform"].ToString();
        return string.IsNullOrWhiteSpace(platform) ? null : platform.Trim();
    }

    private Guid? ResolveClaimTokenHeader(out bool hasTokenHeader)
    {
        var raw = Request?.Headers[ClaimTokenHeader].ToString();
        hasTokenHeader = !string.IsNullOrWhiteSpace(raw);
        if (!hasTokenHeader || raw == null)
        {
            return null;
        }

        return Guid.TryParse(raw.Trim(), out var parsed) ? parsed : Guid.Empty;
    }

    private ClaimExecutionContext? ResolveClaimExecutionContext(int? actingUserId)
    {
        var token = ResolveClaimTokenHeader(out bool hasTokenHeader);
        var sessionId = ResolveClaimSessionId();
        var terminal = ResolveClaimTerminal();

        if (!hasTokenHeader && string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(terminal))
        {
            return null;
        }

        return new ClaimExecutionContext
        {
            ActingUserId = actingUserId,
            ClaimToken = token,
            SessionId = sessionId,
            Terminal = terminal,
            RequireActiveClaim = hasTokenHeader
        };
    }

    private ClaimResourceRequestDto NormalizeClaimRequest(ClaimResourceRequestDto? request, bool effectiveForce)
    {
        return new ClaimResourceRequestDto
        {
            SessionId = string.IsNullOrWhiteSpace(request?.SessionId) ? ResolveClaimSessionId() : request!.SessionId,
            Terminal = string.IsNullOrWhiteSpace(request?.Terminal) ? ResolveClaimTerminal() : request!.Terminal,
            Action = request?.Action,
            Takeover = effectiveForce,
            Reason = request?.Reason
        };
    }

    private HeartbeatClaimRequestDto NormalizeHeartbeatRequest(HeartbeatClaimRequestDto? request)
    {
        var headerToken = ResolveClaimTokenHeader(out _);
        return new HeartbeatClaimRequestDto
        {
            ClaimToken = request?.ClaimToken ?? headerToken,
            Terminal = string.IsNullOrWhiteSpace(request?.Terminal) ? ResolveClaimTerminal() : request!.Terminal,
            SessionId = string.IsNullOrWhiteSpace(request?.SessionId) ? ResolveClaimSessionId() : request!.SessionId
        };
    }

    private ReleaseClaimRequestDto NormalizeReleaseRequest(ReleaseClaimRequestDto? request)
    {
        var headerToken = ResolveClaimTokenHeader(out _);
        return new ReleaseClaimRequestDto
        {
            ClaimToken = request?.ClaimToken ?? headerToken,
            Terminal = string.IsNullOrWhiteSpace(request?.Terminal) ? ResolveClaimTerminal() : request!.Terminal,
            SessionId = string.IsNullOrWhiteSpace(request?.SessionId) ? ResolveClaimSessionId() : request!.SessionId,
            Reason = request?.Reason
        };
    }

    private ConflictObjectResult BuildResourceLockedConflictResult(ResourceLockedException ex)
    {
        var pd = new ResourceLockedProblemDetails
        {
            Status = Microsoft.AspNetCore.Http.StatusCodes.Status409Conflict,
            Title = "Conflict",
            Detail = ex.Message,
            Type = "https://httpstatuses.com/409",
            Instance = HttpContext?.Request.Path.Value,
            ClaimedByUserId = ex.ClaimedByUserId,
            ClaimedByUser = ex.ClaimedByUser,
            ClaimedByTerminal = ex.ClaimedByTerminal,
            ClaimAction = ex.ClaimAction,
            ClaimedAt = ex.ClaimedAtUtc,
            ExpiresAt = ex.ExpiresAtUtc,
            IsLostClaim = ex.IsLostClaim
        };
        pd.Extensions["error"] = ex.IsLostClaim ? "ClaimLost" : "ResourceLocked";
        pd.Extensions["message"] = ex.Message;
        pd.Extensions["claimedByUserId"] = ex.ClaimedByUserId;
        pd.Extensions["claimedByUser"] = ex.ClaimedByUser;
        pd.Extensions["claimedByTerminal"] = ex.ClaimedByTerminal;
        pd.Extensions["claimAction"] = ex.ClaimAction;
        pd.Extensions["claimedAt"] = ex.ClaimedAtUtc;
        pd.Extensions["expiresAt"] = ex.ExpiresAtUtc;
        pd.Extensions["isLostClaim"] = ex.IsLostClaim;
        pd.Extensions["traceId"] = System.Diagnostics.Activity.Current?.Id ?? HttpContext?.TraceIdentifier;
        return new ConflictObjectResult(pd);
    }
}

public class ResourceLockedProblemDetails : ProblemDetails
{
    public int? ClaimedByUserId { get; set; }
    public string? ClaimedByUser { get; set; }
    public string? ClaimedByTerminal { get; set; }
    public string? ClaimAction { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public bool IsLostClaim { get; set; }
}

public class SaleLockedProblemDetails : ProblemDetails
{
    public int? ClaimedByUserId { get; set; }
    public string? ClaimedByUserName { get; set; }
    public string? ClaimAction { get; set; }
    public DateTime? ClaimedAtUtc { get; set; }
}
