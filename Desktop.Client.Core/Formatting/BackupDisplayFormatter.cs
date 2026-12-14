using System.Globalization;
using Core.Helpers;

namespace Desktop.Client.Formatting;

/// <summary>
/// Presentation-only translations for the backup section. Everything the business owner sees is
/// built here so the DTOs and backend contracts keep their technical vocabulary untouched.
/// </summary>
public static class BackupDisplayFormatter
{
    private const string MissingValue = "—";

    private static readonly CultureInfo Culture = MoneyFormat.Culture;

    public static string LocalDateTime(DateTime utc, TimeZoneInfo? storeTimeZone)
    {
        var zone = storeTimeZone ?? TimeZoneHelper.GetVenezuelaTimeZone();
        var utcValue = utc.Kind == DateTimeKind.Utc
            ? utc
            : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(utcValue, zone);
        // Non-breaking meridiem keeps "a. m." together when a narrow column wraps the date.
        var meridiem = local.Hour < 12 ? "a.\u00A0m." : "p.\u00A0m.";

        return $"{local.ToString("dd/MM/yyyy", Culture)} · {local.ToString("hh:mm", Culture)} {meridiem}";
    }

    public static string TimeOfDayLabel(string? localTime)
    {
        if (string.IsNullOrWhiteSpace(localTime))
        {
            return MissingValue;
        }

        var raw = localTime.Trim();
        if (!TimeSpan.TryParseExact(raw, @"hh\:mm", CultureInfo.InvariantCulture, out var span)
            && !TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out span))
        {
            return raw;
        }

        var hours = span.Hours % 12;
        if (hours == 0)
        {
            hours = 12;
        }

        var meridiem = span.Hours < 12 ? "a.\u00A0m." : "p.\u00A0m.";
        return $"{hours:00}:{span.Minutes:00} {meridiem}";
    }

    public static string Duration(long? milliseconds)
    {
        if (milliseconds is null || milliseconds < 0)
        {
            return MissingValue;
        }

        var ms = milliseconds.Value;
        if (ms < 1000)
        {
            return "< 1 s";
        }

        if (ms < 60_000)
        {
            var seconds = Math.Round(ms / 1000m, 1, MidpointRounding.AwayFromZero);
            return $"{seconds.ToString("0.#", Culture)} s";
        }

        var totalSeconds = (long)Math.Round(ms / 1000m, 0, MidpointRounding.AwayFromZero);
        var minutes = totalSeconds / 60;
        var secondsPart = totalSeconds % 60;
        if (minutes < 60)
        {
            return secondsPart == 0 ? $"{minutes} m" : $"{minutes} m {secondsPart} s";
        }

        var hoursPart = minutes / 60;
        var minutesPart = minutes % 60;
        return minutesPart == 0 ? $"{hoursPart} h" : $"{hoursPart} h {minutesPart} m";
    }

    public static string FileSize(long? bytes)
    {
        if (bytes is null)
        {
            return MissingValue;
        }

        if (bytes.Value <= 0)
        {
            return "0 KB";
        }

        if (bytes.Value < 1024)
        {
            return $"{bytes.Value} B";
        }

        var kilobytes = bytes.Value / 1024d;
        if (kilobytes < 1024)
        {
            return $"{Math.Round(kilobytes).ToString("0", Culture)} KB";
        }

        var megabytes = kilobytes / 1024d;
        return $"{megabytes.ToString("0.#", Culture)} MB";
    }

    public static string Detail(long? fileSizeBytes, long? durationMs)
    {
        var size = fileSizeBytes is > 0 ? FileSize(fileSizeBytes) : null;
        var time = durationMs is null ? null : Duration(durationMs.Value);

        var parts = new[] { size, time }.Where(part => !string.IsNullOrEmpty(part)).ToArray();
        return parts.Length == 0 ? MissingValue : string.Join(" · ", parts);
    }

    public static string OperationTypeLabel(string? operationType) => operationType?.Trim() switch
    {
        "ScheduledBackup" => "Automática",
        "CatchUpBackup" => "Automática (al iniciar)",
        "ManualBackup" => "Manual",
        "WeeklyRestoreVerify" => "Verificación semanal",
        "ManualRestoreVerify" => "Verificación manual",
        _ => "Otra operación"
    };

    public static string StatusLabel(string? status) => status?.Trim() switch
    {
        "Succeeded" => "Completada",
        "Failed" => "No completada",
        "Running" => "En curso",
        _ => "Desconocido"
    };

    public static string DayOfWeekLabel(string? dayOfWeek) => dayOfWeek?.Trim() switch
    {
        "Sunday" => "Domingo",
        "Monday" => "Lunes",
        "Tuesday" => "Martes",
        "Wednesday" => "Miércoles",
        "Thursday" => "Jueves",
        "Friday" => "Viernes",
        "Saturday" => "Sábado",
        _ => MissingValue
    };

    private static string WeekdayPlural(string? dayOfWeek) => dayOfWeek?.Trim() switch
    {
        "Sunday" => "domingos",
        "Monday" => "lunes",
        "Tuesday" => "martes",
        "Wednesday" => "miércoles",
        "Thursday" => "jueves",
        "Friday" => "viernes",
        "Saturday" => "sábados",
        _ => string.Empty
    };

    public static string IntervalLabel(int intervalHours) => $"Cada {intervalHours} h";

    public static string RetentionLabel(int retentionDays)
        => retentionDays == 1 ? "1 día" : $"{retentionDays} días";

    public static string ScheduleSummary(
        int intervalHours,
        string? preferredLocalTime,
        string? verifyDayOfWeek,
        int retentionDays)
    {
        var interval = intervalHours == 1 ? "Cada hora" : $"Cada {intervalHours} horas";
        var time = TimeOfDayLabel(preferredLocalTime);
        var weekday = WeekdayPlural(verifyDayOfWeek);
        var verification = string.IsNullOrEmpty(weekday)
            ? "Verificación programada"
            : $"Verificación los {weekday}";

        return $"Programación: {interval} a las {time} · {verification} · Conserva {RetentionLabel(retentionDays)}";
    }

    public static string HealthLabel(bool isHealthy)
        => isHealthy ? "● Protegido" : "● Atención requerida";

    public static string StorageSummary(int totalFiles, long totalBytes)
    {
        var copies = totalFiles == 1 ? "1 copia" : $"{totalFiles} copias";
        return $"{copies} · {FileSize(totalBytes)}";
    }

    public static string StorageDetail(int retentionDays)
        => $"Historial de {RetentionLabel(retentionDays)}";
}
