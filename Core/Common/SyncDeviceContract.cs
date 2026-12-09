namespace Core.Common;

/// <summary>
/// Contrato de mensajes del ciclo de vida de SyncDevice compartido por hub y clientes.
/// El Desktop usa <see cref="Revoked"/> para desvincularse en el siguiente contacto; cambiar
/// el texto aquí mantiene ambos lados alineados.
/// </summary>
public static class SyncDeviceMessages
{
    public const string Revoked = "El dispositivo fue revocado.";
}
