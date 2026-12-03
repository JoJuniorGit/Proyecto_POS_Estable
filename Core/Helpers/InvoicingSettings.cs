using System.Threading.Tasks;
using Core.Constants;
using Core.Interfaces;

namespace Core.Helpers;

/// <summary>
/// Lectura única del switch de facturación. Default seguro: apagado cuando la clave falta o es
/// ilegible, incluso si el servicio de settings no está disponible (composiciones de prueba).
/// </summary>
public static class InvoicingSettings
{
    public static async Task<bool> IsEnabledAsync(ISystemSettingsService? settingsService)
    {
        if (settingsService is null)
        {
            return false;
        }

        var value = await settingsService.GetSettingAsync(SettingKeys.Invoicing.Enabled);
        return bool.TryParse(value, out var enabled) && enabled;
    }
}
