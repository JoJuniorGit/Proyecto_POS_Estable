using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

/// <summary>
/// Wave 3 #9: rewrites each request against the CURRENT server address held by
/// <see cref="IConnectionManager"/> instead of a startup-frozen
/// <see cref="HttpClient.BaseAddress"/>, so changing the server IP in the
/// connection dialog re-targets every already-created client without a WPF restart.
/// Relative URIs are combined with the current base; absolute URIs to a stale
/// server host (absolutized by HttpClient from the startup seed BaseAddress, which
/// .NET requires before the pipeline runs) are re-anchored onto the current base
/// for server paths only. The seed BaseAddress stays as a fallback, never as the
/// routing decision.
/// </summary>
public class DynamicBaseAddressHandler : DelegatingHandler
{
    private readonly IConnectionManager? _connectionManager;

    public DynamicBaseAddressHandler(IConnectionManager? connectionManager = null)
    {
        _connectionManager = connectionManager;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (TryResolveCurrentBaseAddress(out var baseAddress) && request.RequestUri is not null)
        {
            request.RequestUri = Rewrite(request.RequestUri, baseAddress);
        }

        return base.SendAsync(request, cancellationToken);
    }

    internal bool TryResolveCurrentBaseAddress(out Uri baseAddress) =>
        TryParseBaseAddress(_connectionManager?.CurrentServerAddress, out baseAddress);

    /// <summary>Shared resolver for the handler, health polling and both SignalR hubs (one implementation).</summary>
    internal static Uri ResolveBaseAddress(string? currentAddress, Uri? fallback)
    {
        if (TryParseBaseAddress(currentAddress, out var parsed))
        {
            return parsed;
        }

        return fallback is not null ? EnsureTrailingSlash(fallback) : new Uri("https://localhost:5001/");
    }

    internal static bool TryParseBaseAddress(string? address, out Uri baseAddress)
    {
        baseAddress = new Uri("https://localhost:5001/");
        if (string.IsNullOrWhiteSpace(address)
            || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri)
            || (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        baseAddress = EnsureTrailingSlash(uri);
        return true;
    }

    internal static Uri EnsureTrailingSlash(Uri uri)
    {
        if (uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
        {
            return uri;
        }

        return new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
    }

    internal static bool IsSameAuthority(Uri left, Uri right) =>
        left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase)
        && left.Host.Equals(right.Host, StringComparison.OrdinalIgnoreCase)
        && left.Port == right.Port;

    internal static Uri Rewrite(Uri requestUri, Uri baseAddress)
    {
        if (!requestUri.IsAbsoluteUri)
        {
            return new Uri(baseAddress, requestUri);
        }

        if (IsSameAuthority(requestUri, baseAddress) || !IsServerPath(requestUri))
        {
            return requestUri;
        }

        // Stale frozen BaseAddress absolutized the request before this handler ran:
        // keep path+query, swap the authority for the current server.
        return new UriBuilder(baseAddress)
        {
            Path = requestUri.AbsolutePath,
            Query = requestUri.Query.TrimStart('?')
        }.Uri;
    }

    private static bool IsServerPath(Uri uri)
    {
        var path = uri.AbsolutePath;
        return path.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase);
    }
}
