using System;

namespace Sales.Module.Services;

/// <summary>
/// Lote 12 (S9): TTL configurado de idempotencia ("Idempotency:TtlHours"). Se registra como
/// singleton en el arranque y lo consumen los flujos que persisten IdempotentRequests dentro de
/// la transacción de negocio; sin registro explícito el fallback histórico es 24 h.
/// </summary>
public sealed class IdempotencyTtl
{
    public static readonly TimeSpan Default = TimeSpan.FromHours(24);

    public IdempotencyTtl(TimeSpan value)
    {
        Value = value > TimeSpan.Zero ? value : Default;
    }

    public TimeSpan Value { get; }
}
