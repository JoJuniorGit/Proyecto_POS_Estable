namespace Core.Common;

// 8.150 (T2, design D2): contrato de la maquina de estados de autorizaciones remotas.
// Los mensajes exactos viven aqui para que hub, REST y auditoria compartan la misma fuente.
public static class AuthorizationMessages
{
    public const string ElevationNotRequired = "Los usuarios con rol de Administrador o Supervisor no requieren autorización.";
    public const string RequestExpired = "La solicitud expiró; debe generarse una nueva.";
    public const string InvalidCredentials = "Credenciales inválidas o sin privilegios para autorizar.";
    public const string DriverBlocked = "El rol de Conductor no tiene acceso a ventas ni a solicitudes de autorización.";
    public const string SaleAccessDenied = "Acceso denegado: no tiene permisos para operar sobre esta venta.";
    public const string UnknownAction = "La acción de autorización no está registrada.";
    public const string ContextTooLarge = "El contexto de la operación excede el límite de 4 KB.";
    public const string RequestNotFound = "La solicitud de autorización no existe.";

    // 8.151 (W1, design D4): la cancelacion es un privilegio exclusivo del solicitante.
    public const string CancelRequesterOnly = "Solo el solicitante puede cancelar la solicitud.";

    public static string AlreadyResolvedBy(string resolverName) =>
        $"Esta solicitud ya fue resuelta por {resolverName}.";
}
