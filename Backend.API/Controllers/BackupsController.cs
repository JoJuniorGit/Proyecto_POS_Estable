using System;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Attributes;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Backend.API.Controllers;

[RequireSecurityStampValidation]
[Authorize(Roles = "Admin")]
[ApiController]
[Route("api/admin/backups")]
public class BackupsController : ControllerBase
{
    private readonly IBackupService _backupService;
    private readonly ICurrentUserService _currentUserService;

    public BackupsController(IBackupService backupService, ICurrentUserService currentUserService)
    {
        _backupService = backupService;
        _currentUserService = currentUserService;
    }

    [HttpGet]
    public async Task<ActionResult<BackupOverviewDto>> GetOverviewAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] bool includeDiskFallback = false,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Solo un Administrador puede consultar y gestionar los respaldos.");
        }

        var overview = await _backupService.GetOverviewAsync(page, pageSize, includeDiskFallback, cancellationToken);
        return Ok(overview);
    }

    [HttpPut("settings")]
    public async Task<ActionResult<BackupSettingsDto>> UpdateSettingsAsync(
        [FromBody] UpdateBackupSettingsDto dto,
        CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Solo un Administrador puede modificar la configuración de respaldos.");
        }

        try
        {
            var updated = await _backupService.UpdateSettingsAsync(dto, cancellationToken);
            return Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return this.ApiBadRequest(ex.Message);
        }
    }

    [HttpPost("run")]
    public async Task<ActionResult<BackupExecutionLogDto>> RunManualBackupAsync(CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Solo un Administrador puede ejecutar respaldos manuales.");
        }

        try
        {
            var result = await _backupService.RunBackupAsync(
                BackupOperationType.ManualBackup,
                int.TryParse(_currentUserService.UserId, out var uid) ? uid : null,
                cancellationToken);
            if (string.Equals(result.Status, nameof(BackupExecutionStatus.Failed), StringComparison.OrdinalIgnoreCase))
            {
                return BuildBackupFailedResult(
                    result,
                    "Error al ejecutar respaldo de base de datos",
                    "No se pudo completar el respaldo manual.");
            }
            return Ok(result);
        }
        catch (BackupOperationInProgressException ex)
        {
            return this.ApiConflict(ex.Message);
        }
    }

    [HttpPost("verify-latest")]
    public async Task<ActionResult<BackupExecutionLogDto>> VerifyLatestBackupAsync(CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Solo un Administrador puede ejecutar pruebas de restauración.");
        }

        try
        {
            var result = await _backupService.RunRestoreVerificationAsync(
                BackupOperationType.ManualRestoreVerify,
                int.TryParse(_currentUserService.UserId, out var uid) ? uid : null,
                cancellationToken);
            if (string.Equals(result.Status, nameof(BackupExecutionStatus.Failed), StringComparison.OrdinalIgnoreCase))
            {
                return BuildBackupFailedResult(
                    result,
                    "Error al verificar restauración del respaldo",
                    "La prueba de restauración falló.");
            }
            return Ok(result);
        }
        catch (BackupOperationInProgressException ex)
        {
            return this.ApiConflict(ex.Message);
        }
    }

    private ObjectResult BuildBackupFailedResult(BackupExecutionLogDto result, string title, string fallbackDetail)
    {
        var detail = string.IsNullOrWhiteSpace(result.ErrorSummary) ? fallbackDetail : result.ErrorSummary;
        var objectResult = this.ApiProblem(
            message: detail,
            statusCode: Microsoft.AspNetCore.Http.StatusCodes.Status503ServiceUnavailable,
            title: title,
            detail: detail);
        if (objectResult.Value is ProblemDetails problemDetails)
        {
            problemDetails.Extensions["backupLog"] = result;
        }
        return objectResult;
    }

    [HttpGet("{id:int}/download")]
    public async Task<IActionResult> DownloadBackupAsync(int id, CancellationToken cancellationToken = default)
    {
        if (!_currentUserService.CanMutateSettings)
        {
            return this.ApiForbidden("Solo un Administrador puede descargar archivos de respaldo.");
        }

        try
        {
            var descriptor = await _backupService.ResolveDownloadAsync(id, cancellationToken);
            if (descriptor == null)
            {
                return this.ApiNotFound("Respaldo no encontrado o no disponible en disco.");
            }

            return PhysicalFile(descriptor.FullPath, "application/octet-stream", descriptor.FileName, enableRangeProcessing: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            return this.ApiForbidden(ex.Message);
        }
    }
}
