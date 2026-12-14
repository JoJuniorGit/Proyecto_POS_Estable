using System.Diagnostics;
using System.Net;

namespace UpdaterService;

/// <summary>
/// Sonda HTTP de disponibilidad posterior al arranque del servicio para validar /health antes de
/// confirmar una actualización o un rollback.
/// </summary>
public static class HealthProbe
{
    public const string DefaultHealthUrl = "http://localhost:5000/health";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan MaxPerRequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinPerRequestTimeout = TimeSpan.FromMilliseconds(500);

    public static bool IsValidHealthUrl(string? healthUrl)
        => !string.IsNullOrWhiteSpace(healthUrl)
            && Uri.TryCreate(healthUrl.Trim(), UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static bool WaitForHealthy(
        string healthUrl,
        Func<bool> isServiceRunning,
        TimeSpan timeout,
        TimeSpan pollInterval,
        Func<string, CancellationToken, Task<HttpStatusCode?>>? httpGetStatus = null,
        Action<TimeSpan>? delay = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(isServiceRunning);

        var logger = log ?? Console.WriteLine;
        if (string.IsNullOrWhiteSpace(healthUrl)
            || !Uri.TryCreate(healthUrl.Trim(), UriKind.Absolute, out Uri? healthUri)
            || (healthUri.Scheme != Uri.UriSchemeHttp && healthUri.Scheme != Uri.UriSchemeHttps))
        {
            logger($"[Updater] ERROR CRÍTICO: URL de health inválida: '{healthUrl}'.");
            return false;
        }

        TimeSpan effectiveTimeout = timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
        TimeSpan effectivePollInterval = pollInterval < TimeSpan.Zero ? TimeSpan.Zero : pollInterval;
        Action<TimeSpan> effectiveDelay = delay ?? Thread.Sleep;
        bool useVirtualClock = delay is not null;
        TimeSpan virtualStep = effectivePollInterval > TimeSpan.Zero
            ? effectivePollInterval
            : TimeSpan.FromMilliseconds(10);

        HttpClient? ownedClient = null;
        SocketsHttpHandler? ownedHandler = null;
        if (httpGetStatus is null)
        {
            ownedHandler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = MaxPerRequestTimeout
            };
            ownedClient = new HttpClient(ownedHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
        }

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var virtualElapsed = TimeSpan.Zero;

            while (true)
            {
                if (!isServiceRunning())
                {
                    logger("[Updater] ERROR CRÍTICO: El servicio dejó de ejecutarse antes de responder saludable en /health.");
                    return false;
                }

                TimeSpan currentElapsed = stopwatch.Elapsed > virtualElapsed ? stopwatch.Elapsed : virtualElapsed;
                TimeSpan remaining = effectiveTimeout - currentElapsed;
                TimeSpan requestTimeout = remaining > MaxPerRequestTimeout
                    ? MaxPerRequestTimeout
                    : (remaining > MinPerRequestTimeout ? remaining : MinPerRequestTimeout);

                HttpStatusCode? status = ProbeOnce(healthUri, requestTimeout, httpGetStatus, ownedClient, logger);
                if (status == HttpStatusCode.OK)
                {
                    logger($"[Updater] Servicio saludable confirmado ({healthUri} -> 200 OK).");
                    return true;
                }

                if (status == HttpStatusCode.ServiceUnavailable)
                {
                    logger($"[Updater] Servicio iniciando ({healthUri} -> 503 ServiceUnavailable); esperando disponibilidad...");
                }
                else if (status.HasValue)
                {
                    logger($"[Updater] Probe /health ({healthUri}) devolvió {(int)status.Value} ({status.Value}); reintentando...");
                }

                currentElapsed = stopwatch.Elapsed > virtualElapsed ? stopwatch.Elapsed : virtualElapsed;
                if (currentElapsed >= effectiveTimeout)
                {
                    logger($"[Updater] ERROR CRÍTICO: Tiempo límite agotado ({effectiveTimeout.TotalSeconds:0.#}s) esperando 200 OK en {healthUri}.");
                    return false;
                }

                TimeSpan remainingBeforeSleep = effectiveTimeout - currentElapsed;
                TimeSpan sleepDuration = effectivePollInterval > TimeSpan.Zero && remainingBeforeSleep < effectivePollInterval
                    ? remainingBeforeSleep
                    : effectivePollInterval;

                effectiveDelay(sleepDuration);
                if (useVirtualClock)
                {
                    virtualElapsed += sleepDuration > TimeSpan.Zero ? sleepDuration : virtualStep;
                }
            }
        }
        finally
        {
            ownedClient?.Dispose();
            ownedHandler?.Dispose();
        }
    }

    private static HttpStatusCode? ProbeOnce(
        Uri healthUri,
        TimeSpan requestTimeout,
        Func<string, CancellationToken, Task<HttpStatusCode?>>? httpGetStatus,
        HttpClient? ownedClient,
        Action<string> logger)
    {
        using var cts = new CancellationTokenSource(requestTimeout);
        try
        {
            if (httpGetStatus is not null)
            {
                string url = healthUri.ToString();
                Task<HttpStatusCode?> probeTask = httpGetStatus(url, cts.Token);
                return probeTask.IsCompleted
                    ? probeTask.GetAwaiter().GetResult()
                    : Task.Run(() => probeTask, cts.Token).GetAwaiter().GetResult();
            }

            Task<HttpResponseMessage> responseTask = ownedClient!.GetAsync(
                healthUri,
                HttpCompletionOption.ResponseHeadersRead,
                cts.Token);
            using HttpResponseMessage response = responseTask.IsCompleted
                ? responseTask.GetAwaiter().GetResult()
                : Task.Run(() => responseTask, cts.Token).GetAwaiter().GetResult();
            return response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger($"[Updater] Probe /health transitorio falló ({ex.GetType().Name}: {ex.Message}); reintentando...");
            return null;
        }
    }
}
