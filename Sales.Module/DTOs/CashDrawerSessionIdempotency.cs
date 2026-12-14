using System;

namespace Sales.Module.DTOs;

/// <summary>
/// Datos para persistir la respuesta idempotente de apertura o cierre de sesión dentro de la
/// MISMA transacción que muta <c>CashDrawerSession</c>. El serializador congela la hora local.
/// </summary>
public sealed record CashDrawerSessionIdempotency(
    string Key,
    string RequestPath,
    byte[] PayloadHash,
    int? UserId,
    Func<CashDrawerSessionResponseDto, string> SerializeResponse);
