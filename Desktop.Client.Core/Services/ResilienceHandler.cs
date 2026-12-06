using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Logging;

namespace Desktop.Client.Services;

public class FatalDbAuthenticationException : Exception
{
    public FatalDbAuthenticationException(string message) : base(message) { }
}

public class ResilienceRetriesExhaustedException : Exception
{
    public string RequestUri { get; }
    public string HttpMethod { get; }

    public ResilienceRetriesExhaustedException(string requestUri, string httpMethod, string message)
        : base(message)
    {
        RequestUri = requestUri;
        HttpMethod = httpMethod;
    }
}

public class ResilienceHandler : DelegatingHandler
{
    private readonly IHealthPollingService _healthPollingService;
    private readonly IClientStateService? _clientStateService;
    private readonly TimeSpan _normalAttemptTimeout;
    private readonly TimeSpan _heavyAttemptTimeout;
    private readonly TimeSpan _quickRetryDelay;
    private const int MaxRetries = 3;
    private const int MaxInteractiveAttempts = 2;

    public ResilienceHandler(
        IHealthPollingService healthPollingService,
        IClientStateService? clientStateService = null,
        TimeSpan? normalAttemptTimeout = null,
        TimeSpan? heavyAttemptTimeout = null,
        TimeSpan? quickRetryDelay = null)
    {
        _healthPollingService = healthPollingService;
        _clientStateService = clientStateService;
        _normalAttemptTimeout = normalAttemptTimeout ?? TimeSpan.FromSeconds(20);
        _heavyAttemptTimeout = heavyAttemptTimeout ?? TimeSpan.FromSeconds(45);
        _quickRetryDelay = quickRetryDelay ?? TimeSpan.FromMilliseconds(350);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var requestUri = request.RequestUri?.ToString() ?? string.Empty;
        var method = request.Method.Method;

        bool isExemptEndpoint = requestUri.EndsWith("/health", StringComparison.OrdinalIgnoreCase) ||
                                requestUri.Contains("/api/auth/", StringComparison.OrdinalIgnoreCase) ||
                                requestUri.Contains("/api/version/", StringComparison.OrdinalIgnoreCase) ||
                                requestUri.Contains("/api/exchange-rate/today", StringComparison.OrdinalIgnoreCase);

        // Exempt health, auth, and version check endpoints from retry policy and circuit breaker fail-fast
        if (isExemptEndpoint)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        // Circuit Breaker Fail-Fast: if the system is in active fatal error mode, short-circuit immediately
        if (_clientStateService?.IsFatalErrorActive == true)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                ReasonPhrase = "Circuit breaker active – backend unavailable",
                RequestMessage = request,
                Content = new StringContent("{\"message\":\"El servidor backend no está disponible temporalmente (cortacircuitos activo).\"}", System.Text.Encoding.UTF8, "application/json")
            };
        }

        // H-DCC-1: only GET/HEAD or requests carrying an Idempotency-Key may retry. Keyed writes are
        // interactive money mutations: bound their attempts so a half-open socket cannot freeze the
        // register or trip the fatal breaker after a retry the cashier can safely trigger again.
        bool isReadOnlyIdempotent = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
        bool hasIdempotencyKey = request.Headers.Contains("Idempotency-Key");
        bool isKeyedWrite = !isReadOnlyIdempotent && hasIdempotencyKey;
        bool isRetryable = isReadOnlyIdempotent || isKeyedWrite;

        int effectiveMaxAttempts = isReadOnlyIdempotent
            ? MaxRetries
            : isKeyedWrite ? MaxInteractiveAttempts : 1;
        TimeSpan attemptTimeout = IsHeavyMutation(requestUri)
            ? _heavyAttemptTimeout
            : _normalAttemptTimeout;

        HttpResponseMessage? response = null;
        Exception? lastException = null;

        for (int attempt = 1; attempt <= effectiveMaxAttempts; attempt++)
        {
            CancellationTokenSource? attemptCts = null;
            try
            {
                // Per-attempt timeout, linked to the caller: a stalled socket aborts at 20/45s while
                // the retry delay below stays attached to the caller token only.
                attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(attemptTimeout);

                response = await base.SendAsync(request, attemptCts.Token);

                // Only 5xx errors (infrastructure/server failures) trigger retry policy.
                // 2xx, 3xx, and 4xx (business/validation errors) return immediately without triggering the circuit breaker.
                if ((int)response.StatusCode < 500)
                {
                    return response;
                }

                // Buffer stream so reading does not exhaust the body for caller or subsequent inspections
                if (response.Content != null)
                {
                    await response.Content.LoadIntoBufferAsync();
                    var contentString = await response.Content.ReadAsStringAsync(CancellationToken.None);
                    if (IsFatalDbAuthError(contentString))
                    {
                        ClientStateLogger.LogFatalDbAuth();
                        _clientStateService?.TryActivateFatalError();
                        response.Dispose();
                        throw new FatalDbAuthenticationException("Fallo crítico de credenciales en PostgreSQL. Se aborta la auto-recuperación.");
                    }
                }

                // If not retryable, do not retry non-safe mutations to avoid duplicates
                if (!isRetryable)
                {
                    return response;
                }

                // Log transient retry
                ClientStateLogger.LogRetry(attempt, effectiveMaxAttempts, requestUri, method);

                if (attempt < effectiveMaxAttempts)
                {
                    response.Dispose();
                    response = null;
                    await Task.Delay(GetRetryDelay(attempt, isKeyedWrite), cancellationToken);
                }
            }
            catch (FatalDbAuthenticationException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The operator/dialog cancelled; never relabel it as a network failure.
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // The per-attempt timeout fired (or a transport abort). Keyed writes surface a
                // TaskCanceledException so the caller can keep its dialog and key unchanged.
                lastException = new TaskCanceledException(
                    "La solicitud excedió el tiempo de espera permitido.", ex);

                if (!isRetryable)
                {
                    throw lastException;
                }

                if (response != null && attempt < effectiveMaxAttempts)
                {
                    response.Dispose();
                    response = null;
                }

                ClientStateLogger.LogRetry(attempt, effectiveMaxAttempts, requestUri, method);

                if (attempt < effectiveMaxAttempts)
                {
                    await Task.Delay(GetRetryDelay(attempt, isKeyedWrite), cancellationToken);
                }
            }
            catch (Exception ex)
            {
                lastException = ex;

                if (!isRetryable)
                {
                    throw;
                }

                if (response != null && attempt < effectiveMaxAttempts)
                {
                    response.Dispose();
                    response = null;
                }

                ClientStateLogger.LogRetry(attempt, effectiveMaxAttempts, requestUri, method);

                if (attempt < effectiveMaxAttempts)
                {
                    await Task.Delay(GetRetryDelay(attempt, isKeyedWrite), cancellationToken);
                }
            }
            finally
            {
                attemptCts?.Dispose();
            }
        }

        // Keyed writes must not freeze the terminal behind the fatal breaker: return control to the
        // dialog, preserving its key so the cashier can retry without duplicating the operation.
        if (isKeyedWrite)
        {
            if (response != null)
            {
                return response;
            }

            throw lastException ?? new HttpRequestException(
                "Reintentos agotados. El servidor backend no responde.");
        }

        // Retries Exhausted: Activate fatal error state and transition to HealthPollingService exclusively
        ClientStateLogger.LogRetriesExhausted(requestUri, method);
        _clientStateService?.TryActivateFatalError();
        _healthPollingService.StartPolling();

        if (response != null)
        {
            return response;
        }

        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            ReasonPhrase = "Reintentos agotados – backend no disponible",
            RequestMessage = request,
            Content = new StringContent("{\"message\":\"Reintentos agotados. El servidor backend no responde.\"}", System.Text.Encoding.UTF8, "application/json")
        };
    }

    private TimeSpan GetRetryDelay(int attempt, bool isKeyedWrite)
    {
        if (isKeyedWrite)
        {
            return _quickRetryDelay + TimeSpan.FromMilliseconds(Random.Shared.Next(50, 200));
        }

        return TimeSpan.FromMilliseconds(Math.Pow(2, attempt) * 1000 + Random.Shared.Next(100, 500));
    }

    private static bool IsHeavyMutation(string requestUri)
    {
        return requestUri.Contains("/api/sales-returns", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/api/dailyclosure", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/api/cashdrawer/close", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/api/cashdrawer/transaction", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/complete-credit", StringComparison.OrdinalIgnoreCase)
            || requestUri.EndsWith("/complete", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/payments/batch", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/credit-return", StringComparison.OrdinalIgnoreCase)
            || requestUri.Contains("/credit-payments", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFatalDbAuthError(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return false;

        return content.Contains("DB_AUTH_FAILED", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("28P01", StringComparison.OrdinalIgnoreCase) ||
               content.Contains("Fallo de autenticación en PostgreSQL", StringComparison.OrdinalIgnoreCase);
    }
}
