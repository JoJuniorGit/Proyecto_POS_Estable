using System.IO;
using System.Net;
using System.Net.Http;
using Desktop.Client.Services;

namespace Desktop.Client.Sync;

/// <summary>
/// Clasifica solo fallas de transporte (hub apagado, DNS, timeout, 502/503/504) como aptas para
/// el fallback offline. Un 400/401/403/404/409 o un 500 son errores de negocio/hub que deben
/// seguir visibles para no ocultar un problema real.
/// </summary>
internal static class OfflineFallback
{
    public static bool ShouldFallback(Exception exception, CancellationToken cancellationToken = default)
        => !cancellationToken.IsCancellationRequested && IsTransportFailure(exception);

    public static bool IsTransportFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is ResilienceRetriesExhaustedException)
            {
                return true;
            }

            if (current is HttpRequestException http)
            {
                return http.StatusCode is null
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.GatewayTimeout
                    or HttpStatusCode.RequestTimeout;
            }

            if (current is TaskCanceledException or IOException or System.Net.Sockets.SocketException)
            {
                return true;
            }
        }

        return false;
    }
}
