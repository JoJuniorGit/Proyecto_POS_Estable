using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Core.Entities;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;

namespace Sales.Module.Services;

/// <summary>
/// Contadores thread-safe acumulados en singleton para exponer métricas reales de
/// idempotencia entre múltiples scopes HTTP sin perder el ciclo Scoped de DbContext.
/// </summary>
public sealed class IdempotencyMetrics
{
    private long _hits;
    private long _misses;
    private long _conflicts;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Conflicts => Interlocked.Read(ref _conflicts);

    public void RecordHit() => Interlocked.Increment(ref _hits);
    public void RecordMiss() => Interlocked.Increment(ref _misses);
    public void RecordConflict() => Interlocked.Increment(ref _conflicts);
}

public class IdempotencyService : IIdempotencyService
{
    private static readonly Regex KeyRegex = new(@"^[a-zA-Z0-9_\-\.]{1,128}$", RegexOptions.Compiled);
    private readonly SalesDbContext _context;

    // 8.14-W4: TTL configurable (horas). Default 24 h = comportamiento histórico; las
    // instalaciones pueden alargarlo (retención forense de reintentos) vía appsettings
    // "Idempotency:TtlHours" sin tocar el código.
    private readonly TimeSpan _ttl;
    private readonly IdempotencyMetrics _metrics;

    public long Hits => _metrics.Hits;
    public long Misses => _metrics.Misses;
    public long Conflicts => _metrics.Conflicts;

    public IdempotencyService(SalesDbContext context, TimeSpan? ttl = null, IdempotencyMetrics? metrics = null)
    {
        _context = context;
        // 8.14-W4: si TtlHours <= 0 se ignora y se usa el default de 24 h.
        var configured = ttl ?? TimeSpan.FromHours(24);
        _ttl = configured > TimeSpan.Zero ? configured : TimeSpan.FromHours(24);
        _metrics = metrics ?? new IdempotencyMetrics();
    }

    public static bool IsValidKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        if (key.Length > 128) return false;
        return KeyRegex.IsMatch(key);
    }

    public bool ValidateKeyFormat(string? key, out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            errorMessage = "El encabezado Idempotency-Key no puede estar vacío.";
            return false;
        }

        if (key.Length > 128)
        {
            errorMessage = "El encabezado Idempotency-Key excede la longitud máxima permitida de 128 caracteres.";
            return false;
        }

        if (!KeyRegex.IsMatch(key))
        {
            errorMessage = "El encabezado Idempotency-Key contiene caracteres no permitidos. Solo se admiten caracteres alfanuméricos, guiones, puntos y guiones bajos.";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public static byte[] ComputePayloadHash(string method, string path, byte[] bodyBytes)
    {
        var prefix = Encoding.UTF8.GetBytes($"{method.ToUpperInvariant()}:{path.ToLowerInvariant()}:");
        var combined = new byte[prefix.Length + (bodyBytes?.Length ?? 0)];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        if (bodyBytes != null && bodyBytes.Length > 0)
        {
            Buffer.BlockCopy(bodyBytes, 0, combined, prefix.Length, bodyBytes.Length);
        }
        return SHA256.HashData(combined);
    }

    byte[] IIdempotencyService.ComputePayloadHash(string method, string path, byte[] bodyBytes)
    {
        return ComputePayloadHash(method, path, bodyBytes);
    }

    public async Task<IdempotencyCheckResult> CheckAsync(string key, string requestPath, byte[] payloadHash, int? userId = null, CancellationToken cancellationToken = default)
    {
        var existing = await _context.IdempotentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Key == key && r.RequestPath == requestPath, cancellationToken);

        if (existing == null)
        {
            _metrics.RecordMiss();
            return IdempotencyCheckResult.New();
        }

        if (existing.ExpiresAtUtc <= DateTime.UtcNow)
        {
            await PurgeExpiredRecordAsync(existing.Id, cancellationToken);
            _metrics.RecordMiss();
            return IdempotencyCheckResult.New();
        }

        if (existing.UserId != userId)
        {
            _metrics.RecordConflict();
            return IdempotencyCheckResult.Mismatch();
        }

        bool match = CryptographicOperations.FixedTimeEquals(existing.PayloadHash, payloadHash);
        if (match)
        {
            _metrics.RecordHit();
            return IdempotencyCheckResult.Replay(existing.StatusCode, existing.ResponseBody);
        }

        _metrics.RecordConflict();
        return IdempotencyCheckResult.Mismatch();
    }

    public async Task RegisterSuccessAsync(string key, string requestPath, byte[] payloadHash, int statusCode, string responseBody, int? userId = null, CancellationToken cancellationToken = default)
    {
        var record = new IdempotentRequest
        {
            Key = key,
            RequestPath = requestPath,
            PayloadHash = payloadHash,
            StatusCode = statusCode,
            ResponseBody = responseBody,
            UserId = userId,
            CreatedAtUtc = DateTime.UtcNow,
            // 8.14-W4: TTL configurable en vez del 24 h fijo.
            ExpiresAtUtc = DateTime.UtcNow.Add(_ttl)
        };

        _context.IdempotentRequests.Add(record);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task<IdempotencyCheckResult> HandleConcurrentCollisionAsync(string key, string requestPath, byte[] payloadHash, int? userId = null, CancellationToken cancellationToken = default)
    {
        _metrics.RecordConflict();

        // Intento de lectura de la fila confirmada por la transacción paralela
        var existing = await _context.IdempotentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Key == key && r.RequestPath == requestPath, cancellationToken);

        if (existing != null)
        {
            if (existing.ExpiresAtUtc <= DateTime.UtcNow)
            {
                await PurgeExpiredRecordAsync(existing.Id, cancellationToken);
                return IdempotencyCheckResult.New();
            }

            if (existing.UserId != userId)
            {
                return IdempotencyCheckResult.Mismatch();
            }

            if (CryptographicOperations.FixedTimeEquals(existing.PayloadHash, payloadHash))
            {
                _metrics.RecordHit();
                return IdempotencyCheckResult.Replay(existing.StatusCode, existing.ResponseBody);
            }
            return IdempotencyCheckResult.Mismatch();
        }

        return IdempotencyCheckResult.Conflict();
    }

    private async Task PurgeExpiredRecordAsync(int id, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        if (_context.Database.IsRelational())
        {
            await _context.IdempotentRequests
                .Where(r => r.Id == id && r.ExpiresAtUtc <= nowUtc)
                .ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            var tracked = await _context.IdempotentRequests.FindAsync(new object[] { id }, cancellationToken);
            if (tracked != null && tracked.ExpiresAtUtc <= nowUtc)
            {
                _context.IdempotentRequests.Remove(tracked);
                await _context.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
