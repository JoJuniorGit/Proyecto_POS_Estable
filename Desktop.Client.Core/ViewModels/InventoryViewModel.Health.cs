using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Desktop.Client.Messages;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class InventoryViewModel
{
    /// <summary>
    /// Paso 15 (S6): acceso al informe ejecutivo. La sesion legacy (null) conserva el acceso de
    /// pruebas; una sesion sin permiso de catalogo no ve costos ni capital inmovilizado.
    /// </summary>
    public bool CanUseInventoryHealth =>
        _inventoryRotationService != null &&
        (UserSession == null || UserSession.CanMutateCatalog);

    // Subseccion embebida: el estado vive en el ViewModel del catalogo para no tocar la navegacion
    // de MainWindow. El informe se crea una sola vez y conserva sus datos entre activaciones.
    [ObservableProperty]
    private bool _isHealthSectionActive;

    public bool IsCatalogSectionActive => !IsHealthSectionActive;

    [ObservableProperty]
    private InventoryHealthViewModel? _inventoryHealth;

    partial void OnIsHealthSectionActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCatalogSectionActive));
    }

    [RelayCommand(CanExecute = nameof(CanUseInventoryHealth))]
    private async Task OpenInventoryHealth()
    {
        if (_dialogService == null || _inventoryRotationService == null)
        {
            return;
        }

        if (UserSession != null && !UserSession.CanMutateCatalog)
        {
            return;
        }

        IsHealthSectionActive = true;

        if (InventoryHealth == null)
        {
            InventoryHealth = new InventoryHealthViewModel(
                _inventoryRotationService,
                _productService,
                _categoryService,
                _dialogService,
                _settingsService,
                UserSession,
                _dispatcherInvoker);
            InventoryHealth.RequestClose = () => IsHealthSectionActive = false;
        }

        // EnsureLoadedAsync es idempotente: la primera activacion carga y las posteriores muestran
        // lo cacheado; el refresco explicito queda en el comando Actualizar del informe.
        await InventoryHealth.EnsureLoadedAsync();
    }

    [RelayCommand]
    private async Task ShowCatalog()
    {
        IsHealthSectionActive = false;

        if (InventoryHealth?.ConsumeAppliedPriceChanges() != true)
        {
            return;
        }

        // Mismo cierre que el modal anterior: la promocion aplicada invalida el catalogo visible.
        ResetSelection();
        await LoadDataAsync(false, targetPage: CurrentPage > 0 ? CurrentPage : 1);
        WeakReferenceMessenger.Default.Send(new CatalogUpdatedMessage());
    }
}
