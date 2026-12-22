using System.IO;
using Backend.API.Attributes;
using Core.DTOs;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Backend.API.Controllers;

/// <summary>
/// 06-E: listas de precio de proveedor. El preview parsea el archivo en el hub (D2=A) y el
/// apply revalida el piso del precio activo antes de crear versiones append-only.
/// </summary>
[ApiController]
[Authorize(Roles = "Admin,Manager")]
[RequireSecurityStampValidation]
[Route("api/price-lists")]
public sealed class PriceListsController : ControllerBase
{
    public const long MaxFileBytes = 10L * 1024 * 1024;
    public const long MaxMultipartBytes = MaxFileBytes + 1024 * 1024;
    private static readonly string[] AllowedExtensions = [".xlsx", ".csv"];

    private readonly IPriceListService _priceListService;
    private readonly ICurrentUserService _currentUserService;

    public PriceListsController(
        IPriceListService priceListService,
        ICurrentUserService currentUserService)
    {
        ArgumentNullException.ThrowIfNull(priceListService);
        ArgumentNullException.ThrowIfNull(currentUserService);
        _priceListService = priceListService;
        _currentUserService = currentUserService;
    }

    [HttpPost("preview")]
    [RequestSizeLimit(MaxMultipartBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxMultipartBytes)]
    [ProducesResponseType(typeof(PriceListPreviewDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<PriceListPreviewDto>> PreviewAsync(
        [FromForm] IFormFile? file,
        [FromForm] int? supplierId,
        [FromForm] bool autoCreateMissing = false,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateCatalog)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para importar listas de precios.");
        }

        if (file is null)
        {
            return this.ApiBadRequest("Solicitud de lista de precios inválida.", "El archivo es obligatorio.");
        }

        if (file.Length == 0)
        {
            return this.ApiBadRequest("Solicitud de lista de precios inválida.", "El archivo está vacío.");
        }

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (extension == ".xls")
        {
            return this.ApiBadRequest(
                "Solicitud de lista de precios inválida.",
                "El formato .xls antiguo no está soportado; guarde la lista como .xlsx o .csv.");
        }

        if (!AllowedExtensions.Contains(extension))
        {
            return this.ApiBadRequest(
                "Solicitud de lista de precios inválida.",
                $"La extensión '{extension}' no está soportada; use .xlsx o .csv.");
        }

        if (file.Length > MaxFileBytes)
        {
            return this.ApiBadRequest(
                "Solicitud de lista de precios inválida.",
                $"El archivo supera el tamaño máximo permitido de {MaxFileBytes / (1024 * 1024)} MB.");
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);

        try
        {
            var preview = await _priceListService.PreviewAsync(
                buffer.ToArray(),
                file.FileName,
                supplierId,
                autoCreateMissing,
                cancellationToken);
            return Ok(preview);
        }
        catch (UnauthorizedAccessException)
        {
            return this.ApiForbidden("No tiene permisos para importar listas de precios.");
        }
        catch (NotSupportedException exception)
        {
            return this.ApiBadRequest("Formato de lista no soportado.", exception.Message);
        }
        catch (InvalidDataException exception)
        {
            return this.ApiBadRequest("Lista de precios inválida.", exception.Message);
        }
        catch (ArgumentException exception)
        {
            return this.ApiBadRequest("Lista de precios inválida.", exception.Message);
        }
        catch (KeyNotFoundException exception)
        {
            return this.ApiNotFound(exception.Message);
        }
    }

    [HttpPost("apply")]
    [ProducesResponseType(typeof(PriceListApplyResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PriceListApplyResultDto>> ApplyAsync(
        [FromBody] PriceListApplyRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateCatalog)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para aplicar listas de precios.");
        }

        try
        {
            var result = await _priceListService.ApplyAsync(request, cancellationToken);
            return Ok(result);
        }
        catch (UnauthorizedAccessException)
        {
            return this.ApiForbidden("No tiene permisos para aplicar listas de precios.");
        }
        catch (ArgumentException exception)
        {
            return this.ApiBadRequest(exception.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            return this.ApiConflict(
                "No se aplicó la lista de precios: los precios fueron modificados por otro usuario. " +
                "Vuelva a cargar el catálogo e intente nuevamente.");
        }
    }
}
