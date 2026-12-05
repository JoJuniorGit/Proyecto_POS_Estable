using Core.DTOs;
using Core.Interfaces;
using Backend.API.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.API.Controllers;

public partial class ProductsController
{

    [HttpPost("bulk-import")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> BulkImportAsync([FromBody] Core.DTOs.BulkImportRequestDto request, System.Threading.CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateCatalog)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para realizar importaciones.");
        }
        const int maxBatch = 5000;
        if (request == null || request.Products == null || request.Products.Count == 0)
        {
            return this.ApiBadRequest("La solicitud de importación no contiene productos.");
        }
        if (request.Products.Count > maxBatch)
        {
            return this.ApiBadRequest($"El lote de importación excede el máximo permitido ({maxBatch} productos).");
        }

        const string requestPath = "/api/products/bulk-import";
        string bodyJson = System.Text.Json.JsonSerializer.Serialize(request);
        var idempotency = await _idempotencyResolver.ResolveIfPresentAsync(this, requestPath, bodyJson);
        if (idempotency.ShouldStop)
        {
            return idempotency.BlockingResult!;
        }

        Core.DTOs.BulkImportIdempotency? bulkIdempotency = null;
        if (!string.IsNullOrWhiteSpace(idempotency.Key) && idempotency.PayloadHash != null)
        {
            bulkIdempotency = new Core.DTOs.BulkImportIdempotency(
                idempotency.Key,
                requestPath,
                idempotency.PayloadHash,
                _idempotencyResolver.GetActorUserId(),
                TimeSpan.FromHours(24));
        }

        try
        {
            var result = await _inventoryService.BulkImportProductsAsync(
                request.Products,
                request.OverwriteMerge,
                cancellationToken,
                bulkIdempotency);

            if (bulkIdempotency?.IsMismatch == true)
            {
                return this.ApiUnprocessableEntity(Backend.API.Services.IdempotencyRequestResolver.PayloadMismatchMessage);
            }

            var response = new Core.DTOs.BulkImportResponseDto { Added = result.added, Updated = result.updated };
            if (bulkIdempotency?.WasReplay == true)
            {
                if (Response?.Headers != null)
                {
                    Response.Headers["X-Cache-Lookup"] = "HIT";
                }
                return Ok(response);
            }

            if (bulkIdempotency is null || !bulkIdempotency.PersistedInTransaction)
            {
                await _idempotencyResolver.RegisterSuccessAsync(
                    idempotency,
                    requestPath,
                    System.Text.Json.JsonSerializer.Serialize(response),
                    cancellationToken);
            }
            return Ok(response);
        }
        catch (System.UnauthorizedAccessException unEx)
        {
            return this.ApiForbidden(unEx.Message);
        }
        catch (DbUpdateException ex) when (Backend.API.Services.IdempotencyRequestResolver.IsIdempotencyUniqueViolation(ex))
        {
            return await _idempotencyResolver.HandleCollisionAsync(this, ex, requestPath, idempotency.Key, idempotency.PayloadHash);
        }
        catch (System.ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
    }

    [HttpGet("export")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> ExportProductsAsync([FromQuery] string format = "xlsx", [FromQuery] bool activeOnly = true, [FromQuery] string? filter = null, System.Threading.CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateCatalog)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para exportar el catálogo de productos.");
        }
        try
        {
            var bytes = await _inventoryService.ExportProductsAsync(format, activeOnly, filter, cancellationToken);
            bool isXlsx = string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase) || string.Equals(format, "excel", StringComparison.OrdinalIgnoreCase);
            var contentType = isXlsx ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" : "text/csv; charset=utf-8";
            var ext = isXlsx ? "xlsx" : "csv";
            var filename = $"Productos_Catalogo_{DateTime.UtcNow:yyyyMMdd_HHmmss}.{ext}";
            return File(bytes, contentType, filename);
        }
        catch (System.UnauthorizedAccessException unEx)
        {
            return this.ApiForbidden(unEx.Message);
        }
    }

    [HttpGet("export-template")]
    [Authorize(Roles = "Admin,Manager")]
    public async Task<IActionResult> ExportTemplateAsync([FromQuery] string format = "xlsx", System.Threading.CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateCatalog)
        {
            return this.ApiForbidden("El rol Cajero no tiene permisos para descargar la plantilla de importación.");
        }
        try
        {
            var bytes = await _inventoryService.GenerateTemplateAsync(format, cancellationToken);
            bool isXlsx = string.Equals(format, "xlsx", StringComparison.OrdinalIgnoreCase) || string.Equals(format, "excel", StringComparison.OrdinalIgnoreCase);
            var contentType = isXlsx ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" : "text/csv; charset=utf-8";
            var ext = isXlsx ? "xlsx" : "csv";
            var filename = $"Productos_Plantilla_Importacion.{ext}";
            return File(bytes, contentType, filename);
        }
        catch (System.UnauthorizedAccessException unEx)
        {
            return this.ApiForbidden(unEx.Message);
        }
    }
}
