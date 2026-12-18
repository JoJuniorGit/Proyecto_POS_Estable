using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Desktop.Client.Services;

public static class ApiErrorParser
{
    /// <summary>
    /// S5 (#9): lanzador HTTP único junto a <see cref="FromBody"/>. Lee el cuerpo, extrae el mensaje
    /// con el contrato ProblemDetails y mapea el status a la excepción visible para los ViewModels:
    /// 400 → <see cref="ArgumentException"/>, 404 → <see cref="KeyNotFoundException"/>, resto →
    /// <see cref="InvalidOperationException"/>. Cuando el contrato histórico de un servicio difiere,
    /// pasa <paramref name="exceptionFactory"/> (reemplaza el mapeo por defecto) y conserva sus tipos
    /// exactos. Los pre-chequeos que necesitan el cuerpo (autorización tipada, reclamos) van en
    /// <paramref name="bodyExceptionFactory"/>: recibe (respuesta, cuerpo, mensaje) y devuelve la
    /// excepción a lanzar o null para seguir con el mapeo por defecto.
    /// </summary>
    public static async Task ThrowMappedAsync(
        HttpResponseMessage response,
        string fallback,
        CancellationToken cancellationToken = default,
        Func<HttpStatusCode, string, Exception>? exceptionFactory = null,
        Func<HttpResponseMessage, string, string, Exception?>? bodyExceptionFactory = null)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string message = FromBody(body, fallback);
        if (bodyExceptionFactory?.Invoke(response, body, message) is { } mapped)
        {
            throw mapped;
        }
        Exception exception = exceptionFactory?.Invoke(response.StatusCode, message)
            ?? response.StatusCode switch
            {
                HttpStatusCode.BadRequest => new ArgumentException(message),
                HttpStatusCode.NotFound => new KeyNotFoundException(message),
                _ => new InvalidOperationException(message)
            };
        throw exception;
    }

    /// <summary>
    /// #9 follow-up: handler 409 compartido para <see cref="ThrowMappedAsync"/> (usable como
    /// bodyExceptionFactory). Devuelve el <see cref="ClaimConflictException"/> tipado solo ante
    /// un 409 con cuerpo parseable; en cualquier otro caso null (sigue el mapeo por defecto/factory).
    /// Una sola lectura del cuerpo: el llamador ya no pre-lee HttpContent ni duplica el chequeo.
    /// </summary>
    public static Exception? TryMapClaimConflict(HttpResponseMessage response, string body, string message)
    {
        if (response.StatusCode == HttpStatusCode.Conflict
            && ClaimConflictException.TryParseFromBody(body, out var claimConflict)
            && claimConflict != null)
        {
            return claimConflict;
        }

        return null;
    }

    /// <summary>
    /// 8.150 (T10, design D5): detecta el contrato de accion protegida en un ProblemDetails
    /// (extensiones <c>authorizationRequired</c>/<c>authorizationAction</c>). Es aditivo y seguro
    /// ante bodies no JSON: nunca lanza, devuelve false y deja la accion en null.
    /// </summary>
    public static bool TryGetAuthorizationRequirement(string? body, out string? authorizationAction)
    {
        authorizationAction = null;
        if (string.IsNullOrWhiteSpace(body)) return false;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return false;
            }

            if (!TryGetProperty(doc.RootElement, "authorizationRequired", out var required))
            {
                return false;
            }

            var isRequired = required.ValueKind == System.Text.Json.JsonValueKind.True
                || (required.ValueKind == System.Text.Json.JsonValueKind.String
                    && bool.TryParse(required.GetString(), out var parsed)
                    && parsed);
            if (!isRequired)
            {
                return false;
            }

            if (TryGetProperty(doc.RootElement, "authorizationAction", out var action)
                && action.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                authorizationAction = action.GetString();
            }

            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool TryGetProperty(System.Text.Json.JsonElement element, string name, out System.Text.Json.JsonElement value)
    {
        // Las extensiones ProblemDetails se emiten tal cual se registran (camelCase); se acepta
        // tambien PascalCase por robustez ante configuraciones de serializacion distintas.
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, System.StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    public static string FromBody(string? body, string fallback)
    {
        if (string.IsNullOrWhiteSpace(body)) return fallback;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return body;
            }

            // ValidationProblemDetails: los errores por campo son la causa real; el title genérico
            // ("One or more validation errors occurred.") o un message de resumen nunca los tapan.
            if (TryGetProperty(doc.RootElement, "errors", out var errorsElement))
            {
                var fieldErrors = ExtractErrorMessages(errorsElement);
                if (fieldErrors.Count > 0)
                {
                    return string.Join("; ", fieldErrors);
                }
            }

            foreach (var property in new[] { "message", "detail", "title" })
            {
                if (TryGetProperty(doc.RootElement, property, out var element) &&
                    element.ValueKind == System.Text.Json.JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(element.GetString()))
                {
                    return element.GetString()!;
                }
            }

            return body;
        }
        catch (System.Text.Json.JsonException)
        {
            return body;
        }
    }

    private static System.Collections.Generic.List<string> ExtractErrorMessages(System.Text.Json.JsonElement errorsElement)
    {
        var messages = new System.Collections.Generic.List<string>();

        void AddValue(System.Text.Json.JsonElement value)
        {
            if (value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    messages.Add(text.Trim());
                }
                return;
            }

            if (value.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    AddValue(item);
                }
            }
        }

        if (errorsElement.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var property in errorsElement.EnumerateObject())
            {
                AddValue(property.Value);
            }
        }
        else
        {
            AddValue(errorsElement);
        }

        return messages;
    }
}