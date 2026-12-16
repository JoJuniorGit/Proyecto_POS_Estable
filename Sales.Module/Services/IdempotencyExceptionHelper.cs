using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sales.Module.Services;

/// <summary>
/// Lote 12: detección unificada de colisión de clave única sobre IdempotentRequests,
/// compartida por caja, cierre diario, adelanto de efectivo y controladores.
/// </summary>
public static class IdempotencyExceptionHelper
{
    public static bool IsIdempotentRequestUniqueViolation(DbUpdateException ex)
    {
        ArgumentNullException.ThrowIfNull(ex);

        var chain = EnumerateChain(ex).ToList();
        var postgresUnique = chain
            .OfType<Npgsql.PostgresException>()
            .FirstOrDefault(pg => pg.SqlState == "23505");

        if (postgresUnique is not null)
        {
            if (!string.IsNullOrEmpty(postgresUnique.ConstraintName))
            {
                return postgresUnique.ConstraintName.Contains("IdempotentRequests", StringComparison.OrdinalIgnoreCase);
            }

            return chain.Any(current =>
                current.Message.Contains("IdempotentRequests", StringComparison.OrdinalIgnoreCase));
        }

        return chain.Any(current =>
            current.Message.Contains("IdempotentRequests", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<Exception> EnumerateChain(Exception exception)
    {
        var visited = new HashSet<Exception>();
        for (Exception? current = exception; current is not null && visited.Add(current); current = current.InnerException)
        {
            yield return current;
        }
    }
}
