namespace Core.Constants;

/// <summary>
/// Shared row caps for server-side file exports. Keeping one value prevents the CSV/XLSX/PDF
/// exporters from drifting apart when the memory budget changes.
/// </summary>
public static class ExportLimits
{
    public const int MaxRows = 50_000;
}
