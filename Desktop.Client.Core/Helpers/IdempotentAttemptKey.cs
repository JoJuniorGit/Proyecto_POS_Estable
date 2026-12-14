using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace Desktop.Client.Helpers;

/// <summary>
/// Keeps one idempotency key per payload signature until the caller confirms the operation.
/// Retrying the same signature reuses the key; changing the payload rotates it.
/// </summary>
public sealed class IdempotentAttemptKey
{
    private readonly object _gate = new();
    private string? _signature;
    private string? _key;

    public string? CurrentKey
    {
        get
        {
            lock (_gate)
            {
                return _key;
            }
        }
    }

    public string GetOrCreate(string signature)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signature);
        lock (_gate)
        {
            if (_key == null || !string.Equals(_signature, signature, StringComparison.Ordinal))
            {
                _signature = signature;
                _key = Guid.NewGuid().ToString("N");
            }

            return _key;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _signature = null;
            _key = null;
        }
    }

    /// <summary>
    /// Resets only on confirmed 4xx rejections; preserves the key on network, 5xx, or
    /// cancellation outcomes so retries replay the same idempotency key.
    /// </summary>
    public bool ResetIfConfirmedRejection(Exception exception)
    {
        bool shouldReset = exception switch
        {
            OperationCanceledException => false,
            HttpRequestException httpEx => httpEx.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError,
            ArgumentException or KeyNotFoundException or InvalidOperationException => true,
            _ => false
        };

        if (shouldReset)
        {
            Reset();
        }

        return shouldReset;
    }
}

/// <summary>Deterministic payload serialization used to fingerprint an attempt.</summary>
internal static class IdempotentAttemptSignature
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Build(object payload) => JsonSerializer.Serialize(payload, Options);
}
