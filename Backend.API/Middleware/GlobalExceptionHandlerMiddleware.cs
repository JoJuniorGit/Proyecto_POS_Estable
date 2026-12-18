using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Core.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.API.Middleware;

public class GlobalExceptionHandlerMiddleware
{
    private readonly RequestDelegate _next;

    public GlobalExceptionHandlerMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex);

            // SRE-12: un único evento estructurado clave-valor por excepción, con el status
            // final que resolvió el handler. Los 5xx van al log crítico.
            int statusCode = context.Response.StatusCode;
            AppLogger.LogStructured(
                statusCode >= StatusCodes.Status500InternalServerError ? AppLogger.CrashLogPath : AppLogger.WarnLogPath,
                statusCode >= StatusCodes.Status500InternalServerError ? "ERROR" : "WARN",
                "Unhandled request exception",
                new
                {
                    StatusCode = statusCode,
                    Method = context.Request.Method,
                    Path = context.Request.Path.Value,
                    ExceptionType = ex.GetType().Name,
                    ExceptionMessage = ex.Message
                });
        }
    }

    private static async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var requestPath = $"{context.Request.Method} {context.Request.Path}";

        // 1. PostgreSQL specific exceptions (H-API-6 / H-API-20)
        var postgresEx = FindException<PostgresException>(exception);
        if (postgresEx != null)
        {
            AppLogger.LogDbError(exception, $"Request: {requestPath}");
            var sqlState = postgresEx.SqlState;

            if (sqlState == "23505") // unique_violation
            {
                string friendlyMessage = postgresEx.ConstraintName switch
                {
                    "IX_PaymentMethods_Name_Unique_NotDeleted" => "Ya existe un método de pago activo con el mismo nombre.",
                    "IX_Users_Username" => "Ya existe un usuario registrado con ese nombre de usuario.",
                    "IX_Users_Cedula" => "Ya existe un usuario registrado con esa cédula.",
                    "IX_Products_Barcode" => "El código de barras ya está asignado a otro producto registrado.",
                    "IX_Products_SKU" => "El código SKU ya está registrado en el inventario.",
                    "IX_Customers_CedulaOrRif" => "Ya existe un cliente registrado con esta cédula o RIF.",
                    "IX_Suppliers_NormalizedRifOrNit" => "Ya existe un proveedor registrado con ese RIF o NIT.",
                    "IX_SupplierColumnMappings_SupplierId" => "El proveedor ya posee una plantilla de mapeo de columnas registrada.",
                    "IX_SupplierProductCodes_Supplier_Code" => "El código de proveedor ya está asociado a un producto para este proveedor.",
                    "IX_SupplierProductFactors_Supplier_Product" => "El factor de conversión ya está registrado para este proveedor y producto.",
                    _ => "El registro ya existe o infringe una restricción de unicidad en el sistema."
                };

                await WriteProblemDetailsAsync(
                    context,
                    StatusCodes.Status409Conflict,
                    "Conflicto de Unicidad",
                    "https://tools.ietf.org/html/rfc7231#section-6.5.8",
                    "UniqueConstraintViolation",
                    friendlyMessage,
                    friendlyMessage,
                    requestPath,
                    sqlState);
                return;
            }

            if (sqlState == "23502") // not_null_violation
            {
                string columnInfo = string.IsNullOrWhiteSpace(postgresEx.ColumnName)
                    ? "Un campo requerido"
                    : $"El campo '{postgresEx.ColumnName}'";
                string friendlyMessage = $"{columnInfo} es obligatorio y no puede ser nulo.";

                await WriteProblemDetailsAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    "Bad Request",
                    "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                    "NotNullConstraintViolation",
                    friendlyMessage,
                    friendlyMessage,
                    requestPath,
                    sqlState);
                return;
            }

            if (sqlState == "23503") // foreign_key_violation
            {
                string friendlyMessage = "La operación referencia un registro inexistente o infringe una restricción de integridad referencial.";
                await WriteProblemDetailsAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    "Bad Request",
                    "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                    "ForeignKeyViolation",
                    friendlyMessage,
                    friendlyMessage,
                    requestPath,
                    sqlState);
                return;
            }

            if (sqlState == "22003") // numeric_value_out_of_range
            {
                string friendlyMessage = "Uno o más valores numéricos exceden el rango permitido por el sistema.";
                await WriteProblemDetailsAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    "Bad Request",
                    "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                    "NumericValueOutOfRange",
                    friendlyMessage,
                    friendlyMessage,
                    requestPath,
                    sqlState);
                return;
            }

            if (sqlState == "22001" || sqlState == "23514") // string truncation or check violation
            {
                string friendlyMessage = "Los datos proporcionados violan restricciones de formato o longitud en la base de datos.";
                await WriteProblemDetailsAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    "Bad Request",
                    "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                    "InvalidDataConstraintViolation",
                    friendlyMessage,
                    friendlyMessage,
                    requestPath,
                    sqlState);
                return;
            }

            // Connection or Authentication failures
            if (sqlState.StartsWith("08") || sqlState == "28P01")
            {
                string detailMsg = sqlState == "28P01"
                    ? "Fallo de autenticación en PostgreSQL (Usuario/Contraseña incorrectos)."
                    : "Error de conexión con la base de datos PostgreSQL. Verifique que el servicio de base de datos esté activo y que las credenciales de conexión sean correctas.";

                await WriteProblemDetailsAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    "Service Unavailable",
                    "https://tools.ietf.org/html/rfc7231#section-6.6.4",
                    "DatabaseConnectionError",
                    detailMsg,
                    detailMsg,
                    requestPath,
                    sqlState);
                return;
            }
        }

        // 2. Generic NpgsqlException (transport, socket, connection timeout)
        var npgsqlEx = FindException<NpgsqlException>(exception);
        if (npgsqlEx != null)
        {
            AppLogger.LogDbError(exception, $"Request: {requestPath}");
            string message = "Error de conexión con la base de datos PostgreSQL. Verifique que el servicio de base de datos esté activo y que las credenciales de conexión sean correctas.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "https://tools.ietf.org/html/rfc7231#section-6.6.4",
                "DatabaseConnectionError",
                message,
                message,
                requestPath,
                null);
            return;
        }

        // 2b. Lote 21 (S11): any other provider DbException is also a database connectivity fault.
        var dbEx = FindException<System.Data.Common.DbException>(exception);
        if (dbEx != null)
        {
            AppLogger.LogDbError(exception, $"Request: {requestPath}");
            string message = "Error de conexión con la base de datos. Verifique que el servicio de base de datos esté activo e intente nuevamente.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Service Unavailable",
                "https://tools.ietf.org/html/rfc7231#section-6.6.4",
                "DatabaseConnectionError",
                message,
                message,
                requestPath,
                null);
            return;
        }

        // 3. Request cancellation, client aborted: do not alarm
        if (exception is OperationCanceledException)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            }
            return;
        }

        // 3b. Lote 21 (S11): a non-filesystem IOException is a network/transport interruption, not a
        // database fault. It maps to 503 TransportError and logs as a warning; filesystem IO keeps
        // falling through to the generic 500 path.
        var ioEx = FindException<IOException>(exception);
        if (ioEx != null && !IsFileSystemIOException(ioEx))
        {
            AppLogger.LogWarn(
                $"Handled transport IOException (503) in Request: {requestPath} - {ioEx.Message}",
                nameof(GlobalExceptionHandlerMiddleware));
            string message = "Error de comunicación de red durante la operación. Verifique la conectividad del sistema y vuelva a intentar la operación.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                "Error de Transporte",
                "https://tools.ietf.org/html/rfc7231#section-6.6.4",
                "TransportError",
                message,
                message,
                requestPath,
                null);
            return;
        }

        // 3. Known domain & business exceptions (SRE-12: log 4xx as warning, reserve LogCrash for 5xx)
        if (exception is KeyNotFoundException)
        {
            AppLogger.LogWarn($"Handled KeyNotFoundException (404) in Request: {requestPath} - {exception.Message}", nameof(GlobalExceptionHandlerMiddleware));
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status404NotFound,
                "Not Found",
                "https://tools.ietf.org/html/rfc7231#section-6.5.4",
                "NotFound",
                exception.Message,
                exception.Message,
                requestPath,
                null);
            return;
        }

        if (exception is UnauthorizedAccessException)
        {
            AppLogger.LogWarn($"Handled UnauthorizedAccessException (403) in Request: {requestPath} - {exception.Message}", nameof(GlobalExceptionHandlerMiddleware));
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status403Forbidden,
                "Forbidden",
                "https://tools.ietf.org/html/rfc7231#section-6.5.3",
                "Forbidden",
                exception.Message,
                exception.Message,
                requestPath,
                null);
            return;
        }

        if (exception is OverflowException)
        {
            AppLogger.LogWarn($"Handled OverflowException (400) in Request: {requestPath} - {exception.Message}", nameof(GlobalExceptionHandlerMiddleware));
            string msg = "Uno o más valores numéricos exceden el rango permitido por el sistema.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status400BadRequest,
                "Bad Request",
                "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                "NumericValueOutOfRange",
                msg,
                msg,
                requestPath,
                null);
            return;
        }

        if (exception is ArgumentException)
        {
            AppLogger.LogWarn($"Handled ArgumentException (400) in Request: {requestPath} - {exception.Message}", nameof(GlobalExceptionHandlerMiddleware));
            bool isDomain = IsDomainException(exception);
            string msg = isDomain ? exception.Message : "Parámetros de entrada inválidos.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status400BadRequest,
                "Bad Request",
                "https://tools.ietf.org/html/rfc7231#section-6.5.1",
                "BadRequest",
                msg,
                msg,
                requestPath,
                null);
            return;
        }

        if (exception is Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException concurrencyEx)
        {
            var entrySummary = string.Join(", ", concurrencyEx.Entries.Select(e => $"{e.Metadata.ClrType.Name}:{e.State}"));
            AppLogger.LogWarn($"Handled DbUpdateConcurrencyException (409) in Request: {requestPath} - Entries=[{entrySummary}] - {concurrencyEx.Message}", nameof(GlobalExceptionHandlerMiddleware));
            string msg = "El registro fue modificado concurrentemente por otro usuario o proceso. Por favor recargue e intente nuevamente.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status409Conflict,
                "Conflicto de Concurrencia",
                "https://tools.ietf.org/html/rfc7231#section-6.5.8",
                "ConcurrencyConflict",
                msg,
                msg,
                requestPath,
                null);
            return;
        }

        if (exception is Sales.Module.Exceptions.ResourceLockedException lockedEx)
        {
            AppLogger.LogWarn($"Handled ResourceLockedException (409) in Request: {requestPath} - {lockedEx.Message}", nameof(GlobalExceptionHandlerMiddleware));
            if (context.Response.HasStarted)
            {
                return;
            }

            context.Response.ContentType = "application/problem+json";
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            var traceId = System.Diagnostics.Activity.Current?.Id ?? context.TraceIdentifier;
            var payload = new Dictionary<string, object?>
            {
                ["type"] = "https://httpstatuses.com/409",
                ["title"] = "Conflict",
                ["status"] = StatusCodes.Status409Conflict,
                ["error"] = lockedEx.IsLostClaim ? "ClaimLost" : "ResourceLocked",
                ["message"] = lockedEx.Message,
                ["detail"] = lockedEx.Message,
                ["instance"] = requestPath,
                ["traceId"] = traceId,
                ["claimedByUserId"] = lockedEx.ClaimedByUserId,
                ["claimedByUser"] = lockedEx.ClaimedByUser,
                ["claimedByTerminal"] = lockedEx.ClaimedByTerminal,
                ["claimAction"] = lockedEx.ClaimAction,
                ["claimedAt"] = lockedEx.ClaimedAtUtc,
                ["expiresAt"] = lockedEx.ExpiresAtUtc,
                ["isLostClaim"] = lockedEx.IsLostClaim
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
            return;
        }

        if (exception is Sales.Module.Exceptions.ShiftOperationalLockedException shiftLockedEx)
        {
            AppLogger.LogWarn($"Handled ShiftOperationalLockedException (423) in Request: {requestPath} - {shiftLockedEx.Message}", nameof(GlobalExceptionHandlerMiddleware));
            if (context.Response.HasStarted)
            {
                return;
            }

            context.Response.ContentType = "application/problem+json";
            context.Response.StatusCode = 423;
            var traceId = System.Diagnostics.Activity.Current?.Id ?? context.TraceIdentifier;
            var payload = new Dictionary<string, object?>
            {
                ["type"] = "https://httpstatuses.com/423",
                ["title"] = "Locked",
                ["status"] = 423,
                ["error"] = shiftLockedEx.Code,
                ["code"] = shiftLockedEx.Code,
                ["message"] = shiftLockedEx.Message,
                ["detail"] = shiftLockedEx.Message,
                ["instance"] = requestPath,
                ["traceId"] = traceId
            };
            await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
            return;
        }

        if (exception is InvalidOperationException)
        {
            AppLogger.LogWarn($"Handled InvalidOperationException (409) in Request: {requestPath} - {exception.Message}", nameof(GlobalExceptionHandlerMiddleware));
            bool isDomain = IsDomainException(exception);
            string msg = isDomain ? exception.Message : "Operación inválida debido al estado actual del sistema.";
            await WriteProblemDetailsAsync(
                context,
                StatusCodes.Status409Conflict,
                "Conflicto de Operación",
                "https://tools.ietf.org/html/rfc7231#section-6.5.8",
                "InvalidOperation",
                msg,
                msg,
                requestPath,
                null);
            return;
        }

        // 4. Non-database unhandled internal exception
        AppLogger.LogCrash(exception, $"Unhandled Exception in Request: {requestPath}");
        
        var env = context.RequestServices?.GetService(typeof(Microsoft.AspNetCore.Hosting.IWebHostEnvironment)) as Microsoft.AspNetCore.Hosting.IWebHostEnvironment;
        bool isDev = env != null && Microsoft.Extensions.Hosting.HostEnvironmentEnvExtensions.IsDevelopment(env);
        
        string userMessage = "Ocurrió un error interno al procesar la solicitud.";
        string devMessage = isDev ? exception.ToString() : "Ocurrió un error interno no esperado al procesar la solicitud.";

        await WriteProblemDetailsAsync(
            context,
            StatusCodes.Status500InternalServerError,
            "Internal Server Error",
            "https://tools.ietf.org/html/rfc7231#section-6.6.1",
            "InternalServerError",
            userMessage,
            devMessage,
            requestPath,
            null);
    }

    private static async Task WriteProblemDetailsAsync(
        HttpContext context,
        int statusCode,
        string title,
        string type,
        string error,
        string message,
        string detail,
        string requestPath,
        string? sqlState = null)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        // 8B-B2: RFC 7807 — el cuerpo es un problem+json.
        context.Response.ContentType = "application/problem+json";
        context.Response.StatusCode = statusCode;
        var traceId = System.Diagnostics.Activity.Current?.Id ?? context.TraceIdentifier;

        var payload = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["title"] = title,
            ["status"] = statusCode,
            ["error"] = error,
            ["message"] = message,
            ["detail"] = detail,
            ["instance"] = requestPath,
            ["traceId"] = traceId
        };

        if (!string.IsNullOrEmpty(sqlState))
        {
            payload["sqlState"] = sqlState;
        }

        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }

    private static T? FindException<T>(Exception ex) where T : Exception
    {
        var current = ex;
        while (current != null)
        {
            if (current is T match) return match;
            current = current.InnerException!;
        }
        return null;
    }

    private static bool IsFileSystemIOException(IOException ioException)
    {
        return ioException is FileNotFoundException
            or DirectoryNotFoundException
            or PathTooLongException
            or DriveNotFoundException
            or EndOfStreamException;
    }

    private static bool IsDomainException(Exception ex)
    {
        var source = ex.TargetSite?.DeclaringType?.Assembly.GetName().Name ?? "";
        return source.StartsWith("Sales") || source.StartsWith("Inventory") || source.StartsWith("Core") || source.StartsWith("Backend") || source.StartsWith("CommandCenter");
    }
}
