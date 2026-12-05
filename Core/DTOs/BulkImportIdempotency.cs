using System;

namespace Core.DTOs;

/// <summary>
/// Micro-Lote 9.5: contexto de idempotencia atómica dentro de la transacción de importación masiva.
/// Evita carreras concurrentes donde dos reintentos con el mismo Idempotency-Key superan el chequeo
/// previo del controlador y duplican stock.
/// </summary>
public sealed class BulkImportIdempotency
{
    public BulkImportIdempotency(
        string key,
        string requestPath,
        byte[] payloadHash,
        int? userId,
        TimeSpan ttl)
    {
        Key = key;
        RequestPath = requestPath;
        PayloadHash = payloadHash;
        UserId = userId;
        Ttl = ttl;
    }

    public string Key { get; }
    public string RequestPath { get; }
    public byte[] PayloadHash { get; }
    public int? UserId { get; }
    public TimeSpan Ttl { get; }
    public bool PersistedInTransaction { get; set; }
    public bool WasReplay { get; set; }
    public bool IsMismatch { get; set; }
}
