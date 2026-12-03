using System;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Fase 2 (Devoluciones): plazo máximo configurable en días (0 = sin límite de días).
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    private int _returnWindowDays;

    [ObservableProperty]
    private string _returnWindowDaysText = "0";

    [ObservableProperty]
    private string _returnWindowStatus = "Sin límite de días (0 = siempre elegible)";

    private async Task LoadReturnWindowDaysAsync()
    {
        int days = await _settingsService.GetReturnWindowDaysAsync();
        ApplyReturnWindowState(days);
    }

    private void ApplyReturnWindowState(int days)
    {
        int clamped = Math.Clamp(days, 0, 3650);
        ReturnWindowDays = clamped;
        ReturnWindowDaysText = clamped.ToString(CultureInfo.InvariantCulture);
        ReturnWindowStatus = clamped == 0
            ? "Sin límite de días (0 = siempre elegible)"
            : $"Permitido dentro de {clamped} día(s) calendario desde la emisión";
    }

    [RelayCommand]
    private async Task SaveReturnWindowDaysAsync()
    {
        if (!int.TryParse(
                ReturnWindowDaysText?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int days)
            || days < 0
            || days > 3650)
        {
            _dialogService?.ShowWarning(
                "Plazo de Devoluciones",
                "Ingrese un número entero de días entre 0 y 3650 (0 = sin límite).");
            ApplyReturnWindowState(ReturnWindowDays);
            return;
        }

        try
        {
            int saved = await _settingsService.SetReturnWindowDaysAsync(days);
            ApplyReturnWindowState(saved);
            _dialogService?.ShowInfo(
                "Plazo Guardado",
                saved == 0
                    ? "Las devoluciones no tendrán restricción de plazo por días."
                    : $"Las devoluciones quedarán habilitadas durante {saved} día(s) desde la emisión de cada factura.");
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al guardar plazo de devolución: {ex.Message}", nameof(SettingsViewModel));
            _dialogService?.ShowError("Plazo de Devoluciones", $"No se pudo guardar la configuración: {ex.Message}");
            await LoadReturnWindowDaysAsync();
        }
    }
}
