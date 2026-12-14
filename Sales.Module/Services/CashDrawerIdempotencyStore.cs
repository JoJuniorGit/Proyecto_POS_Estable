using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.DTOs;
using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sales.Module.Services;

/// <summary>
/// 8.204 (extracción del God object de caja): persistencia y replay de la respuesta idempotente
/// de un movimiento manual. Vive separado del ciclo de sesión para que la transacción de caja no
/// mezcle transporte, serialización y reglas de estado.
/// </summary>
internal sealed class CashDrawerIdempotencyStore
{
    private readonly SalesDbContext _context;

    public CashDrawerIdempotencyStore(SalesDbContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public Task<CashTransactionResponseDto?> TryReadAsync(
        CashTransactionIdempotency idempotency,
        CancellationToken cancellationToken)
        => TryReadAsync<CashTransactionResponseDto>(
            idempotency.Key,
            idempotency.RequestPath,
            idempotency.PayloadHash,
            idempotency.UserId,
            cancellationToken);

    public Task<CashDrawerSessionResponseDto?> TryReadAsync(
        CashDrawerSessionIdempotency idempotency,
        CancellationToken cancellationToken)
        => TryReadAsync<CashDrawerSessionResponseDto>(
            idempotency.Key,
            idempotency.RequestPath,
            idempotency.PayloadHash,
            idempotency.UserId,
            cancellationToken);

    public async Task<TDto?> TryReadAsync<TDto>(
        string key,
        string requestPath,
        byte[] payloadHash,
        int? userId,
        CancellationToken cancellationToken) where TDto : class
    {
        var existing = await _context.IdempotentRequests
            .AsNoTracking()
            .FirstOrDefaultAsync(
                record => record.Key == key && record.RequestPath == requestPath,
                cancellationToken);

        if (existing is null || existing.ExpiresAtUtc <= DateTime.UtcNow)
        {
            return null;
        }

        if (existing.UserId != userId
            || existing.PayloadHash.Length != payloadHash.Length
            || !CryptographicOperations.FixedTimeEquals(existing.PayloadHash, payloadHash)
            || string.IsNullOrWhiteSpace(existing.ResponseBody))
        {
            return null;
        }

        return JsonSerializer.Deserialize<TDto>(existing.ResponseBody);
    }

    public Task PersistAsync(
        CashTransactionIdempotency idempotency,
        CashTransactionResponseDto dto,
        CancellationToken cancellationToken)
        => PersistAsync(
            idempotency.Key,
            idempotency.RequestPath,
            idempotency.PayloadHash,
            idempotency.UserId,
            idempotency.SerializeResponse(dto),
            cancellationToken);

    public Task PersistAsync(
        CashDrawerSessionIdempotency idempotency,
        CashDrawerSessionResponseDto dto,
        CancellationToken cancellationToken)
        => PersistAsync(
            idempotency.Key,
            idempotency.RequestPath,
            idempotency.PayloadHash,
            idempotency.UserId,
            idempotency.SerializeResponse(dto),
            cancellationToken);

    public async Task PersistAsync(
        string key,
        string requestPath,
        byte[] payloadHash,
        int? userId,
        string responseBody,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        _context.IdempotentRequests.Add(new IdempotentRequest
        {
            Key = key,
            RequestPath = requestPath,
            PayloadHash = payloadHash,
            StatusCode = 200,
            ResponseBody = responseBody,
            UserId = userId,
            CreatedAtUtc = now,
            ExpiresAtUtc = now.AddHours(24)
        });

        await _context.SaveChangesAsync(cancellationToken);
    }

    public Task<bool> ExistsAsync(
        CashTransactionIdempotency? idempotency,
        CancellationToken cancellationToken)
        => idempotency is null
            ? Task.FromResult(false)
            : ExistsAsync(idempotency.Key, idempotency.RequestPath, cancellationToken);

    public Task<bool> ExistsAsync(
        CashDrawerSessionIdempotency? idempotency,
        CancellationToken cancellationToken)
        => idempotency is null
            ? Task.FromResult(false)
            : ExistsAsync(idempotency.Key, idempotency.RequestPath, cancellationToken);

    public async Task<bool> ExistsAsync(
        string key,
        string requestPath,
        CancellationToken cancellationToken)
    {
        return await _context.IdempotentRequests
            .AsNoTracking()
            .AnyAsync(
                record => record.Key == key && record.RequestPath == requestPath,
                cancellationToken);
    }

    public static bool IsUniqueViolation(DbUpdateException ex)
    {
        if (ex.InnerException is Npgsql.PostgresException postgresException)
        {
            return postgresException.SqlState == "23505"
                && (string.IsNullOrEmpty(postgresException.ConstraintName)
                    || postgresException.ConstraintName.Contains("IdempotentRequests", StringComparison.Ordinal));
        }

        return ex.Message.Contains("IdempotentRequests", StringComparison.Ordinal)
            || ex.InnerException?.Message.Contains("IdempotentRequests", StringComparison.Ordinal) == true;
    }
}
