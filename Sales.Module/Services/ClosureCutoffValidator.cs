using System;

namespace Sales.Module.Services;

/// <summary>
/// Validación compartida por los dos endpoints de cierre (turno y cierre diario). El servicio de
/// cierre repite la validación dentro de su transacción para no confiar solo en el controlador.
/// </summary>
public static class ClosureCutoffValidator
{
    public static DateTime NormalizeToUtc(DateTime value)
        => value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();

    public static void Validate(DateTime requestedUtc, DateTime nowUtc, DateTime? lastClosureDateUtc)
    {
        var requested = NormalizeToUtc(requestedUtc);
        var now = NormalizeToUtc(nowUtc);

        if (requested > now.AddMinutes(5))
        {
            throw new InvalidOperationException("La fecha de cierre no puede ser en el futuro.");
        }

        if (now - requested > TimeSpan.FromHours(24))
        {
            throw new InvalidOperationException("No se permite registrar cierres con más de 24 horas de retroactividad.");
        }

        if (lastClosureDateUtc.HasValue && requested <= NormalizeToUtc(lastClosureDateUtc.Value))
        {
            throw new InvalidOperationException("La fecha de cierre no puede ser anterior o igual al cierre anterior.");
        }
    }
}
