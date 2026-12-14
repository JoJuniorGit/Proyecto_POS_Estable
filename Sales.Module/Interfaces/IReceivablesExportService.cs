using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;

namespace Sales.Module.Interfaces;

public sealed record ReceivablesExportFile(byte[] Content, string ContentType, string FileName);

/// <summary>
/// Exportacion server-side del historial realizado de CxC y de la constancia de cancelacion.
/// </summary>
public interface IReceivablesExportService
{
    Task<ReceivablesExportFile> ExportPaidAsync(
        PaidReceivablesFilterDto filter,
        string mode,
        string format,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the CSV page by page into <paramref name="destination"/> so the controller can
    /// stream it to the response without buffering the full history.
    /// </summary>
    Task ExportPaidCsvAsync(
        PaidReceivablesFilterDto filter,
        string mode,
        Stream destination,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Preflight for the streaming CSV path: validates mode/format and the row cap before any
    /// response header is committed, and returns the time-zone-aware file name.
    /// </summary>
    Task<string> ValidatePaidExportAsync(
        PaidReceivablesFilterDto filter,
        string mode,
        string format,
        CancellationToken cancellationToken = default);

    Task<ReceivablesExportFile> ExportStatementAsync(
        int obligationId,
        CancellationToken cancellationToken = default);
}
