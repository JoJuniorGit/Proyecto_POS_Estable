using System;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Fase 1 (Anticipos y Saldo a Favor): vigencia configurable de anticipos (días; 0 = no vencen).
/// </summary>
public partial class SettingsViewModel
{
    [ObservableProperty]
    private int _advanceExpirationDays;

    [ObservableProperty]
    private string _advanceExpirationDaysText = "0";

    [ObservableProperty]
    private string _advanceExpirationStatus = "Sin vencimiento (0 días)";

    private async Task LoadAdvanceExpirationDaysAsync()
    {
        int days = await _settingsService.GetAdvanceExpirationDaysAsync();
        ApplyAdvanceExpirationState(days);
    }

    private void ApplyAdvanceExpirationState(int days)
    {
        int clamped = Math.Clamp(days, 0, 3650);
        AdvanceExpirationDays = clamped;
        AdvanceExpirationDaysText = clamped.ToString(CultureInfo.InvariantCulture);
        AdvanceExpirationStatus = clamped == 0
            ? "Sin vencimiento (0 días)"
            : $"Vence a los {clamped} día(s)";
    }

    [RelayCommand]
    private async Task SaveAdvanceExpirationDaysAsync()
    {
        if (!int.TryParse(
                AdvanceExpirationDaysText?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int days)
            || days < 0
            || days > 3650)
        {
            _dialogService?.ShowWarning(
                "Vigencia de Anticipos",
                "Ingrese un número entero de días entre 0 y 3650 (0 = sin vencimiento).");
            ApplyAdvanceExpirationState(AdvanceExpirationDays);
            return;
        }

        try
        {
            int saved = await _settingsService.SetAdvanceExpirationDaysAsync(days);
            ApplyAdvanceExpirationState(saved);
            _dialogService?.ShowInfo(
                "Vigencia Guardada",
                saved == 0
                    ? "Los nuevos anticipos no tendrán fecha de vencimiento. Los lotes previos conservan su fecha original."
                    : $"Los nuevos anticipos vencerán tras {saved} día(s). Los lotes previos conservan su fecha original.");
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error al guardar vigencia de anticipos: {ex.Message}", nameof(SettingsViewModel));
            _dialogService?.ShowError("Vigencia de Anticipos", $"No se pudo guardar la configuración: {ex.Message}");
            await LoadAdvanceExpirationDaysAsync();
        }
    }
}
