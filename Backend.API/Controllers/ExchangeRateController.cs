using Core.Entities;
using Core.Interfaces;
using Core.Logging;
using Inventory.Module.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Backend.API.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Backend.API.Attributes;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize(Roles = "Admin,Manager,Cashier")]
[ApiController]
[Route("api/exchange-rate")]
public class ExchangeRateController : ControllerBase
{
    private readonly IExchangeRateHistoryService _historyService;
    private readonly IExchangeRateWriteService? _writeService;
    private readonly ITimeZoneProvider _timeZoneProvider;
    private readonly Core.Interfaces.ICurrentUserService _currentUserService;
    private readonly IMonetaryProfileService? _monetaryProfileService;
    private readonly ICurrencyRateService? _currencyRateService;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ExchangeRateController(
        IExchangeRateHistoryService historyService,
        IExchangeRateWriteService writeService,
        ITimeZoneProvider timeZoneProvider,
        Core.Interfaces.ICurrentUserService currentUserService,
        IMonetaryProfileService? monetaryProfileService = null,
        ICurrencyRateService? currencyRateService = null)
    {
        _historyService = historyService;
        _writeService = writeService;
        _timeZoneProvider = timeZoneProvider;
        _currentUserService = currentUserService;
        _monetaryProfileService = monetaryProfileService;
        _currencyRateService = currencyRateService;
    }

    [AllowAnonymous]
    [HttpGet("today")]
    public async Task<ActionResult> GetTodayAsync(CancellationToken cancellationToken = default)
    {
        var result = await EffectiveExchangeRateHelper.GetTodayEffectiveRateAsync(
            _historyService,
            _timeZoneProvider,
            _monetaryProfileService,
            _currencyRateService,
            cancellationToken);

        return Ok(result);
    }

    [HttpGet("history")]
    public async Task<ActionResult> GetHistoryAsync([FromQuery] int limit = 365, CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 365);
        var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
        var history = await _historyService.GetHistoryAsync(limit, cancellationToken);

        var result = history.Select(r =>
        {
            var utc = r.UpdatedAt.Kind == DateTimeKind.Utc
                ? r.UpdatedAt
                : DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc);
            var local = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);

            return new ExchangeRateHistoryResponseDto
            {
                Date = r.Date,
                Rate = r.Rate,
                UpdatedAt = r.UpdatedAt,
                UpdatedAtLocal = local
            };
        });

        return Ok(result);
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> UpsertRateAsync(
        [FromBody] UpsertExchangeRateRequest request,
        [FromServices] IExchangeRateWriteService? rateWriteService = null,
        [FromServices] InventoryDbContext? inventoryDbContext = null,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateExchangeRate)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para actualizar la tasa de cambio.");
        }
        var nonBcvError = await EffectiveExchangeRateHelper.ValidateBcvMutationAllowedAsync(
            _monetaryProfileService,
            cancellationToken);
        if (nonBcvError is not null)
        {
            return this.ApiBadRequest(nonBcvError);
        }
        const string invalidRateMessage = "Exchange rate must be greater than zero and less than 1,000,000.";
        if (request.Value <= 0m || request.Value >= ExchangeRateWriteService.MaxExclusiveRate)
            return this.ApiBadRequest(invalidRateMessage);

        var roundedRate = Core.Helpers.PricingCalculator.RoundExchangeRateCeiling(request.Value);
        // Validar el valor redondeado: el ceiling puede empujar 999_999.999 hasta la cota exclusiva 1_000_000.
        if (!ExchangeRateWriteService.IsValidRoundedRate(roundedRate))
            return this.ApiBadRequest(invalidRateMessage);
        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();

        var effectiveWriteService = rateWriteService ?? _writeService;

        // Audit Round 2 (#2): same advisory lock as sync-bcv/BcvExchangeRateJob so a manual
        // upsert cannot race an automatic insert for today's date (PK violation). On
        // non-Postgres providers TryAcquireAsync is a safe no-op. Direct constructions
        // without DI (unit tests) pass no context and keep the previous unlocked behavior.
        ExchangeRateWriteResult? writeResult = null;
        if (inventoryDbContext != null)
        {
            bool lockAcquired = await BcvSyncAdvisoryLock.TryAcquireAsync(inventoryDbContext, cancellationToken);
            if (!lockAcquired)
            {
                await BcvSyncAdvisoryLock.ReleaseAsync(inventoryDbContext, lockAcquired);
                return this.ApiProblem(
                    "Ya hay una sincronización del BCV en curso. Intente nuevamente en unos segundos.",
                    StatusCodes.Status409Conflict,
                    "Conflict");
            }

            try
            {
                if (effectiveWriteService != null)
                {
                    writeResult = await effectiveWriteService.UpsertRateAsync(
                        roundedRate,
                        today,
                        isManualOverride: true,
                        allowSpike: true,
                        cancellationToken);
                }
            }
            finally
            {
                await BcvSyncAdvisoryLock.ReleaseAsync(inventoryDbContext, lockAcquired);
            }
        }
        else if (effectiveWriteService != null)
        {
            writeResult = await effectiveWriteService.UpsertRateAsync(
                roundedRate,
                today,
                isManualOverride: true,
                allowSpike: true,
                cancellationToken);
        }

        // InvalidRate es un rechazo explícito (400), nunca un 200 silencioso; Unchanged (re-guardado idempotente) sí es 200.
        if (writeResult?.Outcome == ExchangeRateWriteOutcome.InvalidRate)
        {
            return this.ApiBadRequest(invalidRateMessage);
        }

        var tz = await _timeZoneProvider.GetTimeZoneInfoAsync();
        var nowUtc = DateTime.UtcNow;
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, tz);

        return Ok(new ExchangeRateTodayResponseDto { Value = roundedRate, Date = today, UpdatedAt = nowUtc, UpdatedAtLocal = nowLocal });
    }

    [HttpPost("sync-bcv")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult> SyncBcvAsync(
        [FromServices] Backend.API.Services.BcvScraperService scraperService,
        [FromServices] IExchangeRateWriteService? rateWriteService = null,
        [FromServices] InventoryDbContext? inventoryDbContext = null,
        [FromQuery] bool confirmSpike = false,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateExchangeRate)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para sincronizar la tasa de cambio.");
        }

        var nonBcvError = await EffectiveExchangeRateHelper.ValidateBcvMutationAllowedAsync(
            _monetaryProfileService,
            cancellationToken);
        if (nonBcvError is not null)
        {
            return this.ApiBadRequest(nonBcvError);
        }

        if (inventoryDbContext == null)
        {
            return this.ApiProblem(
                "La sincronización del BCV requiere el contexto de inventario para coordinar el bloqueo entre instancias.",
                StatusCodes.Status500InternalServerError,
                "Internal Server Error");
        }

        // Lote 12 (S5): mismo advisory lock que BcvExchangeRateJob; nunca dos syncs simultáneos.
        bool lockAcquired = await BcvSyncAdvisoryLock.TryAcquireAsync(inventoryDbContext, cancellationToken);
        if (!lockAcquired)
        {
            return this.ApiProblem(
                "Ya hay una sincronización del BCV en curso. Intente nuevamente en unos segundos.",
                StatusCodes.Status409Conflict,
                "Conflict");
        }

        try
        {
            BcvOfficialUsdQuote? quote;
            try
            {
                quote = await scraperService.GetOfficialUsdQuoteAsync(cancellationToken);
                if (quote == null)
                {
                    return this.ApiProblem("No se pudo extraer la tasa oficial del BCV. Verifique el portal o ingrese la tasa manualmente.", StatusCodes.Status502BadGateway, "Bad Gateway");
                }
            }
            catch (TimeoutException ex)
            {
                AppLogger.LogCrash(ex, "ExchangeRateController.SyncBcvRate.Timeout");
                return this.ApiProblem("Tiempo de espera agotado al conectar con el portal del BCV. Puede reintentar la sincronización o ingresar la tasa manualmente.", StatusCodes.Status504GatewayTimeout, "Gateway Timeout");
            }
            catch (InvalidOperationException ex)
            {
                AppLogger.LogCrash(ex, "ExchangeRateController.SyncBcvRate.InvalidOperation");
                return this.ApiProblem("La estructura del portal del BCV ha cambiado o no contiene el formato esperado. Por favor, reintente o ingrese la tasa manualmente.", StatusCodes.Status502BadGateway, "Bad Gateway");
            }
            catch (HttpRequestException ex)
            {
                AppLogger.LogCrash(ex, "ExchangeRateController.SyncBcvRate.HttpRequest");
                return this.ApiProblem("Error de red o conexión al consultar el portal del BCV. Verifique el acceso a internet o ingrese la tasa manualmente.", StatusCodes.Status502BadGateway, "Bad Gateway");
            }
            catch (Exception ex)
            {
                AppLogger.LogCrash(ex, "ExchangeRateController.SyncBcvRate");
                return this.ApiProblem("Error inesperado al sincronizar con el BCV. Intente más tarde o ingrese la tasa manualmente.", StatusCodes.Status500InternalServerError, "Internal Server Error");
            }

            var effectiveDate = quote.EffectiveDate ?? Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
            var effectiveWriteService = rateWriteService ?? _writeService;
            if (effectiveWriteService == null)
            {
                return this.ApiProblem(
                    "El servicio de escritura de tasa no está disponible.",
                    StatusCodes.Status500InternalServerError,
                    "Internal Server Error");
            }

            var writeResult = await effectiveWriteService.UpsertRateAsync(
                quote.Rate,
                effectiveDate,
                isManualOverride: false,
                allowSpike: confirmSpike,
                cancellationToken);

            if (writeResult.Outcome == ExchangeRateWriteOutcome.SpikeRejected)
            {
                return this.ApiProblem(
                    $"La tasa sincronizada ({writeResult.Rate:F4}) varía más del 25% contra la última tasa persistida ({writeResult.PreviousRate:F4}). Confirme la sincronización como Admin para aceptarla.",
                    StatusCodes.Status409Conflict,
                    "Conflict");
            }

            if (writeResult.Outcome == ExchangeRateWriteOutcome.InvalidRate)
            {
                return this.ApiBadRequest("La tasa extraída del BCV se encuentra fuera del rango válido (0, 1.000.000).");
            }

            // La respuesta refleja la tasa ACTIVA de hoy, no una Fecha Valor futura.
            var (activeRate, activeDate, updatedAt) = await _historyService.GetTodayRateWithMetadataAsync(cancellationToken);
            var tz = await _timeZoneProvider.GetTimeZoneInfoAsync(cancellationToken);
            DateTime? utc = updatedAt.HasValue
                ? (updatedAt.Value.Kind == DateTimeKind.Utc ? updatedAt.Value : DateTime.SpecifyKind(updatedAt.Value, DateTimeKind.Utc))
                : null;
            DateTime? local = utc.HasValue ? TimeZoneInfo.ConvertTimeFromUtc(utc.Value, tz) : null;

            return Ok(new ExchangeRateTodayResponseDto
            {
                Value = activeRate,
                Date = activeDate,
                UpdatedAt = utc,
                UpdatedAtLocal = local
            });
        }
        finally
        {
            await BcvSyncAdvisoryLock.ReleaseAsync(inventoryDbContext, lockAcquired);
        }
    }
}

public class UpsertExchangeRateRequest
{
    public decimal Value { get; set; }
}

public class ExchangeRateTodayResponseDto
{
    public decimal Value { get; set; }
    public DateOnly Date { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? UpdatedAtLocal { get; set; }
}

public class ExchangeRateHistoryResponseDto
{
    public DateOnly Date { get; set; }
    public decimal Rate { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime UpdatedAtLocal { get; set; }
}
