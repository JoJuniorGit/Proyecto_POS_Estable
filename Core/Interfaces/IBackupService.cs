using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;

namespace Core.Interfaces;

public interface IBackupService
{
    Task<BackupOverviewDto> GetOverviewAsync(
        int page = 1,
        int pageSize = 20,
        bool includeDiskFallback = false,
        CancellationToken cancellationToken = default);

    Task<BackupSettingsDto> GetSettingsAsync(CancellationToken cancellationToken = default);

    Task<BackupSettingsDto> UpdateSettingsAsync(
        UpdateBackupSettingsDto dto,
        CancellationToken cancellationToken = default);

    Task<BackupExecutionLogDto> RunBackupAsync(
        BackupOperationType operationType,
        int? triggerUserId = null,
        CancellationToken cancellationToken = default);

    Task<BackupExecutionLogDto> RunRestoreVerificationAsync(
        BackupOperationType operationType,
        int? triggerUserId = null,
        CancellationToken cancellationToken = default);

    Task<BackupDownloadDescriptor?> ResolveDownloadAsync(
        int backupExecutionId,
        CancellationToken cancellationToken = default);
}
