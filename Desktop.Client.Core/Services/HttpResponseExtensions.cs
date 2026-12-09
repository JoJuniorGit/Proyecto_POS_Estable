using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

/// <summary>
/// Centralizes HTTP error reading and ProblemDetails parsing via <see cref="ApiErrorParser"/>
/// for WPF client services that surface server errors as <see cref="Exception"/>.
/// </summary>
public static class HttpResponseExtensions
{
    public static Task EnsureSuccessWithApiErrorAsync(
        this HttpResponseMessage response,
        CancellationToken cancellationToken = default)
        => EnsureSuccessWithApiErrorAsync(response, fallback: null, cancellationToken);

    public static async Task EnsureSuccessWithApiErrorAsync(
        this HttpResponseMessage response,
        string? fallback,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = response.Content is null
            ? string.Empty
            : await response.Content.ReadAsStringAsync(cancellationToken);
        var resolvedFallback = string.IsNullOrWhiteSpace(fallback)
            ? $"Error HTTP {(int)response.StatusCode}"
            : fallback;
        throw new Exception(ApiErrorParser.FromBody(body, resolvedFallback));
    }
}
