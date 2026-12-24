using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Core.Interfaces;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;
using System.Linq;
using Backend.API.Attributes;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize]
[ApiController]
[Route("api/shifts")]
public class ShiftsController : ControllerBase
{
    private readonly IDailyClosureService _dailyClosureService;
    private readonly ICurrentUserService _currentUserService;
    private readonly ISystemSettingsService? _settingsService;
    private readonly Backend.API.Services.IdempotencyRequestResolver _idempotencyResolver;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ShiftsController(
        IDailyClosureService dailyClosureService,
        ICurrentUserService currentUserService,
        IIdempotencyService? idempotencyService = null,
        ISystemSettingsService? settingsService = null)
    {
        _dailyClosureService = dailyClosureService;
        _currentUserService = currentUserService;
        _settingsService = settingsService;
        _idempotencyResolver = new Backend.API.Services.IdempotencyRequestResolver(idempotencyService, currentUserService);
    }

    [RequireSecurityStampValidation]
    [HttpPost("close")]
    public async Task<ActionResult> CloseShiftAsync([FromBody] CloseShiftRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.DeclaredAmounts);

        if (User.IsInRole("Driver"))
        {
            return this.ApiForbidden("El rol Driver no tiene permisos para cerrar turnos.");
        }

        var duplicatedMethodIds = request.DeclaredAmounts
            .GroupBy(d => d.PaymentMethodId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (duplicatedMethodIds.Count > 0)
        {
            return this.ApiBadRequest($"El desglose contiene métodos de pago duplicados: {string.Join(", ", duplicatedMethodIds)}.");
        }

        const string requestPath = "/api/shifts/close";
        var idempotency = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            System.Text.Json.JsonSerializer.Serialize(request));
        if (idempotency.ShouldStop)
        {
            return idempotency.BlockingResult!;
        }

        try
        {
            string? userId = _currentUserService.UserId
                ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? User.Identity?.Name;

            var now = DateTime.UtcNow;
            DateTime closureDate = now;
            bool applyCutoff = false;

            // Con facturación apagada el corte elegido manda y la ventana termina en esa hora.
            // Con facturación encendida se ignora cualquier corte custom y se conserva now.
            bool invoicingEnabled = await Core.Helpers.InvoicingSettings.IsEnabledAsync(_settingsService);
            if (!invoicingEnabled)
            {
                applyCutoff = true;
                if (request.ClosureDate.HasValue)
                {
                    var requestedDateUtc = Sales.Module.Services.ClosureCutoffValidator.NormalizeToUtc(request.ClosureDate.Value);
                    var latestClosure = await _dailyClosureService.GetLatestClosureAsync(cancellationToken);
                    Sales.Module.Services.ClosureCutoffValidator.Validate(
                        requestedDateUtc,
                        now,
                        latestClosure?.ClosureDate);

                    closureDate = requestedDateUtc;
                    Core.Logging.AppLogger.LogSecurityAudit(
                        $"[DAILY_CLOSURE_BACKDATE] Usuario '{userId ?? "desconocido"}' registró un cierre de turno con corte {requestedDateUtc:O} (Actual: {now:O}, Facturación: OFF).");
                }
            }

            var command = new CreateClosureCommand(
                ClosureDateUtc: closureDate,
                UserId: userId ?? "Cajero",
                Observation: "",
                Declarations: request.DeclaredAmounts
                    .Select(d => new DeclaredPaymentAmount(d.PaymentMethodId, d.Amount))
                    .ToList(),
                ActualClosingBalanceUsd: request.ActualClosingBalanceUsd,
                ApplyCutoff: applyCutoff);

            var result = await _dailyClosureService.CreateClosureFromCommandAsync(command, cancellationToken);
            bool isElevated = User.IsInRole(nameof(Core.Entities.UserRole.Admin)) || User.IsInRole(nameof(Core.Entities.UserRole.Manager));

            var report = new ShiftReportDto
            {
                ShiftId = result.ClosureId,
                CashierName = result.CashierName,
                CashierCedula = result.CashierCedula,
                ClosedAt = result.ClosedAt,
                ExchangeRate = result.ExchangeRate,
                BusinessDay = result.BusinessDay,
                UsedCutoff = result.UsedCutoff,
                // Blind 8.153: esperado y diferencia USD solo para supervisores; el contado
                // informado por el usuario se conserva siempre.
                ExpectedClosingBalanceUsd = isElevated ? result.ExpectedClosingBalanceUsd : null,
                ActualClosingBalanceUsd = result.ActualClosingBalanceUsd,
                DifferenceUsd = isElevated ? result.DifferenceUsd : null,
                Details = result.Details.Select(d => new ShiftReportDetailDto
                {
                    PaymentMethodId = d.PaymentMethodId,
                    PaymentMethodName = d.PaymentMethodName,
                    Currency = d.Currency,
                    DeclaredAmount = d.DeclaredAmount,
                    SystemAmount = isElevated ? d.SystemAmount : 0m,
                    Difference = isElevated ? d.Difference : 0m,
                    Status = isElevated ? d.Status : "Blind"
                }).ToList()
            };

            await _idempotencyResolver.RegisterSuccessAsync(
                idempotency,
                requestPath,
                System.Text.Json.JsonSerializer.Serialize(report),
                cancellationToken);

            return Ok(report);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
        catch (DbUpdateException ex)
        {
            if (Backend.API.Services.IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
            {
                return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
            }
            return this.ApiConflict("Conflicto de concurrencia al registrar el cierre del turno. Es posible que ya se haya ejecutado otro cierre en paralelo.");
        }
    }

    [HttpGet("current/report")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult> GetCurrentReportAsync(CancellationToken cancellationToken)
    {
        var latestClosure = await _dailyClosureService.GetLatestClosureAsync(cancellationToken);

        if (latestClosure != null)
        {
            return await GetReportByIdAsync(latestClosure.Id, cancellationToken);
        }

        return this.ApiNotFound("No existe ningún cierre de caja registrado todavía.");
    }

    [HttpGet("current-business-day")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult<CurrentBusinessDayDto>> GetCurrentBusinessDayAsync(CancellationToken cancellationToken = default)
    {
        var businessDay = await _dailyClosureService.GetCurrentBusinessDayAsync(cancellationToken);
        return Ok(new CurrentBusinessDayDto(businessDay));
    }

    [HttpGet("{id}/report")]
    [Authorize(Roles = "Admin,Manager,Cashier")]
    public async Task<ActionResult> GetReportByIdAsync(int id, CancellationToken cancellationToken)
    {
        var closure = await _dailyClosureService.GetClosureAsync(id, cancellationToken);

        if (closure == null)
        {
            return this.ApiNotFound("El reporte de cierre solicitado no existe.");
        }

        bool isElevated = User.IsInRole(nameof(Core.Entities.UserRole.Admin)) || User.IsInRole(nameof(Core.Entities.UserRole.Manager));
        if (!isElevated)
        {
            var identityId = _currentUserService.UserId ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            var identityName = User.Identity?.Name;
            var identityCedula = User.FindFirst(System.Security.Claims.ClaimTypes.SerialNumber)?.Value;
            bool isOwner = (!string.IsNullOrEmpty(closure.UserId) && !string.IsNullOrEmpty(identityId) && closure.UserId == identityId)
                        || (!string.IsNullOrEmpty(closure.UserId) && !string.IsNullOrEmpty(identityName)
                                && string.Equals(closure.UserId, identityName, System.StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(closure.Observation) && !string.IsNullOrEmpty(identityCedula)
                                && string.Equals(closure.Observation, identityCedula, System.StringComparison.OrdinalIgnoreCase));

            if (!isOwner)
            {
                return this.ApiForbidden("Acceso denegado: no tiene permisos para consultar este reporte.");
            }
        }

        var details = ShiftReportMapper.MapDetails(closure.Details, closure.ExchangeRate);
        if (!isElevated)
        {
            foreach (var d in details)
            {
                d.SystemAmount = 0m;
                d.Difference = 0m;
                d.Status = "Blind";
            }
        }

        string cashierName = closure.UserId ?? "Cajero Activo";
        if (int.TryParse(closure.UserId, out int parsedId))
        {
            var displayName = await _dailyClosureService.GetCashierDisplayNameAsync(parsedId, cancellationToken);
            if (displayName != null) cashierName = displayName;
        }

        return Ok(new ShiftReportDto
        {
            ShiftId = closure.Id,
            CashierName = cashierName,
            CashierCedula = closure.Observation ?? "V-00000000",
            ClosedAt = closure.ClosureDate,
            ExchangeRate = closure.ExchangeRate,
            BusinessDay = closure.BusinessDay,
            UsedCutoff = closure.UsedCutoff,
            // Blind 8.153 al releer: el cajero dueno ve su conteo, nunca el esperado/diferencia.
            ExpectedClosingBalanceUsd = isElevated ? closure.ExpectedClosingBalanceUsd : null,
            ActualClosingBalanceUsd = closure.ActualClosingBalanceUsd,
            DifferenceUsd = isElevated ? closure.DifferenceUsd : null,
            Details = details
        });
    }
}

