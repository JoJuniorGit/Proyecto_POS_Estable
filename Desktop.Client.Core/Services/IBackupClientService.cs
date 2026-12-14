using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public interface IBackupClientService
{
    Task<BackupOverviewDto> GetOverviewAsync(int page = 1, int pageSize = 20, CancellationToken cancellationToken = default);
    Task<BackupSettingsDto> UpdateSettingsAsync(UpdateBackupSettingsDto dto, CancellationToken cancellationToken = default);
    Task<BackupExecutionLogDto> RunManualBackupAsync(CancellationToken cancellationToken = default);
    Task<BackupExecutionLogDto> VerifyLatestBackupAsync(CancellationToken cancellationToken = default);
    Task DownloadBackupAsync(int id, string destinationPath, CancellationToken cancellationToken = default);
}
