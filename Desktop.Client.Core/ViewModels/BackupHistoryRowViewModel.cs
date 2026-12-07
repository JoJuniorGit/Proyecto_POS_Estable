using Core.DTOs;
using Desktop.Client.Formatting;

namespace Desktop.Client.ViewModels;

/// <summary>
/// One history row already translated for the business owner. The backend DTO stays untouched and
/// download commands still receive it through <see cref="Log"/>.
/// </summary>
public sealed class BackupHistoryRowViewModel
{
    public BackupHistoryRowViewModel(BackupExecutionLogDto log, TimeZoneInfo? storeTimeZone)
    {
        Log = log ?? throw new ArgumentNullException(nameof(log));

        LocalDateDisplay = BackupDisplayFormatter.LocalDateTime(log.StartedAtUtc, storeTimeZone);
        TypeDisplay = BackupDisplayFormatter.OperationTypeLabel(log.OperationType);
        StatusDisplay = BackupDisplayFormatter.StatusLabel(log.Status);
        DetailDisplay = BackupDisplayFormatter.Detail(log.FileSizeBytes, log.DurationMs);
        DownloadTooltip = string.IsNullOrWhiteSpace(log.FileName) ? "Descargar copia" : log.FileName;
        StatusTooltip = string.Equals(log.Status, "Failed", StringComparison.OrdinalIgnoreCase)
            ? "No se completó. Revisa el espacio disponible e inténtalo de nuevo."
            : null;
    }

    public BackupExecutionLogDto Log { get; }

    public string LocalDateDisplay { get; }

    public string TypeDisplay { get; }

    public string StatusDisplay { get; }

    public string DetailDisplay { get; }

    public string DownloadTooltip { get; }

    public string? StatusTooltip { get; }

    public bool CanDownload => Log.CanDownload;
}
