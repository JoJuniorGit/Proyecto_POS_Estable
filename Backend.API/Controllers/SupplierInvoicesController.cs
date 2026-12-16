using System.Text.Json;
using Backend.API.Attributes;
using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Services.Ocr;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace Backend.API.Controllers;

[ApiController]
[Authorize(Roles = "Admin,Manager")]
[RequireSecurityStampValidation]
[Route("api/supplier-invoices")]
public sealed class SupplierInvoicesController : ControllerBase
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ISupplierInvoiceService _supplierInvoiceService;
    private readonly IOcrExtractionService _ocrExtractionService;
    private readonly Services.IdempotencyRequestResolver _idempotencyResolver;

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SupplierInvoicesController(
        ISupplierInvoiceService supplierInvoiceService,
        IOcrExtractionService ocrExtractionService,
        ICurrentUserService currentUserService,
        IIdempotencyService? idempotencyService = null)
    {
        ArgumentNullException.ThrowIfNull(supplierInvoiceService);
        ArgumentNullException.ThrowIfNull(ocrExtractionService);
        ArgumentNullException.ThrowIfNull(currentUserService);
        _supplierInvoiceService = supplierInvoiceService;
        _ocrExtractionService = ocrExtractionService;
        _idempotencyResolver = new Services.IdempotencyRequestResolver(idempotencyService, currentUserService);
    }

    [HttpPost]
    [ProducesResponseType(typeof(SupplierInvoiceDetailDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SupplierInvoiceDetailDto>> StageAsync(
        [FromBody] StageSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken)
    {
        // SRE-10: idempotencia opcional para reintentos de red del staging.
        string requestPath = "/api/supplier-invoices";
        string bodyJson = _idempotencyResolver.GetActorUserId() + "|" + JsonSerializer.Serialize(request, WebJsonOptions);
        var configuration = HttpContext?.RequestServices?.GetService(typeof(IConfiguration)) as IConfiguration;
        var idempotency = await _idempotencyResolver.ResolveWithPolicyAsync(
            this,
            requestPath,
            bodyJson,
            configuration?.GetValue<bool>("Idempotency:RequireCashSessionAndInvoiceStage") == true);
        if (idempotency.ShouldStop)
        {
            return ResolveBlockingIdempotencyResult(idempotency.BlockingResult!);
        }

        var stageIdempotency = CreateIdempotencyContext(idempotency, requestPath);

        SupplierInvoiceDetailDto invoice;
        try
        {
            invoice = stageIdempotency is null
                ? await _supplierInvoiceService.StageAsync(request, cancellationToken)
                : await _supplierInvoiceService.StageAsync(request, cancellationToken, stageIdempotency);
        }
        catch (InvalidOperationException) when (stageIdempotency?.IsMismatch == true)
        {
            return this.ApiConflict(Services.IdempotencyRequestResolver.PayloadMismatchMessage);
        }
        catch (InvalidOperationException ex) when (stageIdempotency is not null && ex.Message == SupplierInvoiceStageIdempotency.InProgressMessage)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (Services.IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return this.ApiConflict("Operación concurrente en progreso para esta clave de idempotencia.");
        }

        if (stageIdempotency?.WasReplay == true)
        {
            return CreateReplayContentResult(invoice);
        }

        return CreatedAtAction(nameof(GetAsync), new { id = invoice.Id }, invoice);
    }

    [HttpGet("{id:int}")]
    [ProducesResponseType(typeof(SupplierInvoiceDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierInvoiceDetailDto>> GetAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var invoice = await _supplierInvoiceService.GetInvoiceAsync(id, cancellationToken);
        if (invoice is null)
        {
            return Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Supplier invoice not found.",
                detail: $"Supplier invoice {id} was not found.");
        }

        return Ok(invoice);
    }

    [HttpPost("{id:int}/confirm")]
    [ProducesResponseType(typeof(SupplierInvoiceDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SupplierInvoiceDetailDto>> ConfirmAsync(
        int id,
        [FromBody] ConfirmSupplierInvoiceRequestDto request,
        CancellationToken cancellationToken)
    {
        string requestPath = $"/api/supplier-invoices/{id}/confirm";
        string bodyJson = JsonSerializer.Serialize(request, WebJsonOptions);
        var idempotency = await _idempotencyResolver.ResolveIfPresentAsync(
            this,
            requestPath,
            bodyJson);
        if (idempotency.ShouldStop)
        {
            return ResolveBlockingIdempotencyResult(idempotency.BlockingResult!);
        }

        var confirmIdempotency = CreateIdempotencyContext(idempotency, requestPath);

        SupplierInvoiceDetailDto invoice;
        try
        {
            invoice = confirmIdempotency is null
                ? await _supplierInvoiceService.ConfirmAsync(id, request, cancellationToken)
                : await _supplierInvoiceService.ConfirmAsync(id, request, cancellationToken, confirmIdempotency);
        }
        catch (InvalidOperationException) when (confirmIdempotency?.IsMismatch == true)
        {
            return this.ApiConflict(Services.IdempotencyRequestResolver.PayloadMismatchMessage);
        }
        catch (InvalidOperationException ex) when (confirmIdempotency is not null && ex.Message == SupplierInvoiceStageIdempotency.InProgressMessage)
        {
            return this.ApiConflict(ex.Message);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (Services.IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return this.ApiConflict("Operación concurrente en progreso para esta clave de idempotencia.");
        }

        if (confirmIdempotency?.WasReplay == true)
        {
            return CreateReplayContentResult(invoice);
        }

        return Ok(invoice);
    }

    private ActionResult ResolveBlockingIdempotencyResult(ActionResult blockingResult)
    {
        // Wave 1 S4: staging y confirmacion reportan el conflicto de payload como 409 (el resolutor
        // compartido conserva 422 para los demas flujos).
        if (blockingResult is ObjectResult { StatusCode: StatusCodes.Status422UnprocessableEntity })
        {
            return this.ApiConflict(Services.IdempotencyRequestResolver.PayloadMismatchMessage);
        }

        return blockingResult;
    }

    private SupplierInvoiceStageIdempotency? CreateIdempotencyContext(
        Services.IdempotencyResolution idempotency,
        string requestPath)
    {
        if (string.IsNullOrWhiteSpace(idempotency.Key) || idempotency.PayloadHash is null)
        {
            return null;
        }

        var ttl = (HttpContext?.RequestServices?.GetService(typeof(Sales.Module.Services.IdempotencyTtl)) as Sales.Module.Services.IdempotencyTtl)?.Value
            ?? Sales.Module.Services.IdempotencyTtl.Default;
        return new SupplierInvoiceStageIdempotency(
            idempotency.Key,
            requestPath,
            idempotency.PayloadHash,
            _idempotencyResolver.GetActorUserId(),
            ttl);
    }

    private ActionResult CreateReplayContentResult(SupplierInvoiceDetailDto invoice)
    {
        if (Response?.Headers != null)
        {
            Response.Headers["X-Cache-Lookup"] = "HIT";
        }

        return Content(JsonSerializer.Serialize(invoice, WebJsonOptions), "application/json");
    }

    [HttpPost("{id:int}/lines/{lineId:int}/create-product")]
    [ProducesResponseType(typeof(SupplierInvoiceDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SupplierInvoiceDetailDto>> CreateProductFromLineAsync(
        int id,
        int lineId,
        [FromBody] CreateInvoiceProductRequestDto request,
        CancellationToken cancellationToken)
    {
        var invoice = await _supplierInvoiceService.CreateProductFromLineAsync(id, lineId, request, cancellationToken);
        return Ok(invoice);
    }

    [HttpPost("{id:int}/lines/{lineId:int}/link-product")]
    [ProducesResponseType(typeof(SupplierInvoiceDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SupplierInvoiceDetailDto>> LinkProductToLineAsync(
        int id,
        int lineId,
        [FromBody] LinkInvoiceProductRequestDto request,
        CancellationToken cancellationToken)
    {
        var invoice = await _supplierInvoiceService.LinkProductToLineAsync(id, lineId, request, cancellationToken);
        return Ok(invoice);
    }

    [HttpPost("catalog-products/batch")]
    [ProducesResponseType(typeof(IReadOnlyList<ProductDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<ProductDto>>> GetCatalogProductsBatchAsync(
        [FromBody] BatchCatalogProductsRequestDto? request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || request.ProductIds is null)
        {
            return this.ApiBadRequest(
                "Solicitud de consulta por lote inválida.",
                "Debe especificar la lista de identificadores de productos.");
        }

        try
        {
            Inventory.Module.Services.SupplierInvoiceService.NormalizeBatchCatalogProductIds(request.ProductIds);
            var products = await _supplierInvoiceService.GetCatalogProductsByIdsAsync(
                request.ProductIds,
                cancellationToken);
            return Ok(products);
        }
        catch (ArgumentException)
        {
            return this.ApiBadRequest(
                "Solicitud de consulta por lote inválida.",
                $"No se pueden consultar más de {Inventory.Module.Services.SupplierInvoiceService.MaxBatchCatalogProductIds} productos por lote.");
        }
    }

    [HttpGet("suppliers/{supplierId:int}/ocr-template")]
    [ProducesResponseType(typeof(SupplierOcrTemplateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult<SupplierOcrTemplateDto>> GetSupplierOcrTemplateAsync(
        int supplierId,
        CancellationToken cancellationToken)
    {
        var template = await _supplierInvoiceService.GetSupplierOcrTemplateAsync(supplierId, cancellationToken);
        if (template is null)
        {
            return NoContent();
        }

        return Ok(template);
    }

    [HttpPut("suppliers/{supplierId:int}/ocr-template")]
    [ProducesResponseType(typeof(SupplierOcrTemplateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierOcrTemplateDto>> SaveSupplierOcrTemplateAsync(
        int supplierId,
        [FromBody] SupplierOcrTemplateDto? request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return this.ApiBadRequest("Plantilla OCR inválida.", "El cuerpo de la plantilla OCR es obligatorio.");
        }

        try
        {
            var saved = await _supplierInvoiceService.SaveSupplierOcrTemplateAsync(supplierId, request, cancellationToken);
            return Ok(saved);
        }
        catch (KeyNotFoundException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Supplier not found.",
                detail: ex.Message);
        }
    }

    [HttpPost("ocr-extract")]
    [RequestSizeLimit(OcrExtractionService.MaxFileBytes + 5L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = OcrExtractionService.MaxFileBytes + 4L * 1024 * 1024)]
    [ProducesResponseType(typeof(OcrExtractionResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<OcrExtractionResultDto>> OcrExtractAsync(
        [FromForm] IFormFile? file,
        [FromForm] int? supplierId,
        [FromForm] string? nameColumn,
        [FromForm] string? quantityColumn,
        [FromForm] string? unitCostColumn,
        [FromForm] string? supplierCodeColumn,
        [FromForm] string? barcodeColumn,
        [FromForm] string? ocrTemplateJson = null,
        CancellationToken cancellationToken = default)
    {
        // 8.147-T4/D12: guardas rápidas (archivo, tipo y tamaño) antes de tocar el pipeline OCR;
        // los mismos límites vuelven a validarse en OcrExtractionService (zero-trust).
        if (file is null)
        {
            return this.ApiBadRequest("Solicitud de extracción OCR inválida.", "El archivo es obligatorio.");
        }

        if (file.Length == 0)
        {
            return this.ApiBadRequest("Solicitud de extracción OCR inválida.", "El archivo está vacío.");
        }

        var extension = Path.GetExtension(file.FileName);
        if (!OcrExtractionService.AllowedExtensions.Contains(extension.ToLowerInvariant()))
        {
            return this.ApiBadRequest(
                "Solicitud de extracción OCR inválida.",
                OcrExtractionService.UnsupportedExtensionMessage(extension));
        }

        if (file.Length > OcrExtractionService.MaxFileBytes)
        {
            return this.ApiBadRequest(
                "Solicitud de extracción OCR inválida.",
                $"El archivo supera el tamaño máximo permitido de {OcrExtractionService.MaxFileBytes / (1024 * 1024)} MB.");
        }

        SupplierOcrTemplateDto? ocrTemplate = null;
        if (!string.IsNullOrWhiteSpace(ocrTemplateJson))
        {
            try
            {
                ocrTemplate = JsonSerializer.Deserialize<SupplierOcrTemplateDto>(ocrTemplateJson, WebJsonOptions);
            }
            catch (JsonException)
            {
                return this.ApiBadRequest(
                    "Solicitud de extracción OCR inválida.",
                    "El formato JSON de la plantilla OCR es inválido.");
            }
        }
        else if (supplierId.HasValue)
        {
            ocrTemplate = await _supplierInvoiceService.GetSupplierOcrTemplateAsync(supplierId.Value, cancellationToken);
        }

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);

        // El mapping solo se arma cuando el cliente envía las tres columnas obligatorias de la
        // plantilla; si falta alguna, se usa el fallback genérico del parser (D7).
        var columnMapping = string.IsNullOrWhiteSpace(nameColumn)
            || string.IsNullOrWhiteSpace(quantityColumn)
            || string.IsNullOrWhiteSpace(unitCostColumn)
            ? null
            : new SupplierColumnMappingDto(barcodeColumn, supplierCodeColumn, nameColumn, quantityColumn, unitCostColumn);

        try
        {
            var result = await _ocrExtractionService.ExtractAsync(
                new OcrExtractionRequestDto(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), file.FileName, supplierId, columnMapping, ocrTemplate),
                cancellationToken);

            return Ok(result);
        }
        catch (OcrBusyException)
        {
            return this.ApiProblem(
                message: "Servicio OCR ocupado, intente nuevamente.",
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Service Unavailable",
                detail: "Servicio OCR ocupado, intente nuevamente.");
        }
    }
}
