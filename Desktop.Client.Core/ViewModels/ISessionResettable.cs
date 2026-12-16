namespace Desktop.Client.ViewModels;

/// <summary>
/// Contrato de sesión para los ViewModels singleton del shell: limpian el estado cacheado de la
/// pantalla al cerrar sesión/revocar y re-evalúan sus propiedades derivadas del rol al iniciar
/// sesión, para que un usuario distinto nunca vea la UI del usuario anterior.
/// </summary>
public interface ISessionResettable
{
    void ResetForLogout();

    void RefreshSessionPermissions();
}
