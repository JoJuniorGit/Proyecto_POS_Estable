using System;

namespace Core.Helpers;

/// <summary>
/// 8.9-M11/Ola3-S1: única fuente canónica del patrón LIKE/ILIKE "%term%"; escapa
/// los comodines del usuario (\, %, _ en ese orden) para búsqueda de texto plano.
/// </summary>
public static class LikePattern
{
    // Null or empty term => "%%"; callers guard whitespace, so this is a safe superset.
    public static string ToLikePattern(string? term)
    {
        if (string.IsNullOrEmpty(term))
        {
            return "%%";
        }

        var escaped = term
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        return $"%{escaped}%";
    }
}
