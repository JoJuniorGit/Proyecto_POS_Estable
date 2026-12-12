using System;
using System.IO;
using Core.Logging;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests;

[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class WpfDialogServiceTests
{
    // Helper: creates WpfDialogService with a null ISalesService stub (safe for UI-suppressed tests)
    private static WpfDialogService CreateService(ClientStateService clientState)
        => new WpfDialogService(clientState, null!);

    [Fact]
    public void ShowConfirm_ReturnsFalse_WhenApplicationCurrentIsNull()
    {
        var clientState = new ClientStateService();
        var dialogService = CreateService(clientState);

        bool result = dialogService.ShowConfirm("Cierre de Caja", "¿Desea forzar el cierre de caja?");

        Assert.False(result);
    }

    [Fact]
    public void ShowConfirm_ReturnsFalse_WhenCircuitBreakerIsActive()
    {
        var clientState = new ClientStateService();
        clientState.TryActivateFatalError();
        Assert.True(clientState.IsFatalErrorActive);

        var dialogService = CreateService(clientState);

        bool result = dialogService.ShowConfirm("Eliminar Producto", "¿Desea eliminar este producto?");

        // Must return false strictly
        Assert.False(result);
    }

    [Fact]
    public void ShowNotifications_SuppressedWithoutException_WhenApplicationCurrentIsNull()
    {
        var clientState = new ClientStateService();
        var dialogService = CreateService(clientState);

        // 8.9-L1: assert real — ninguna de las notificaciones debe lanzar excepciones
        // (NRE o excepciones WPF) al ejecutar en modo suprimido sin Application.Current.
        var exception = Record.Exception(() =>
        {
            dialogService.ShowError("Error Grave", "Fallo de conexión");
            dialogService.ShowWarning("Advertencia", "Tasa de cambio no configurada");
            dialogService.ShowInfo("Información", "Operación completada");
        });

        Assert.Null(exception);
    }

    [Fact]
    public void ShowNotifications_SuppressedWithoutException_WhenCircuitBreakerIsActive()
    {
        var clientState = new ClientStateService();
        clientState.TryActivateFatalError();
        Assert.True(clientState.IsFatalErrorActive);
        var dialogService = CreateService(clientState);

        // 8.9-L1: assert real — en modo circuito roto las notificaciones se suprimen sin lanzar.
        var exception = Record.Exception(() =>
        {
            dialogService.ShowError("Error Fatal", "Servidor no responde");
            dialogService.ShowWarning("Advertencia", "Almacén offline");
            dialogService.ShowInfo("Información", "Modo degradado");
        });

        Assert.Null(exception);
        Assert.True(clientState.IsFatalErrorActive);
    }

    [Fact]
    public void WpfDialogService_WithActiveCircuitBreaker_SuppressesErrorNotifications()
    {
        var clientState = new ClientStateService();
        clientState.TryActivateFatalError();
        Assert.True(clientState.IsFatalErrorActive);

        var dialogService = CreateService(clientState);

        // Verify that executing ShowError, ShowWarning, and ShowInfo under fatal circuit breaker does not throw or crash
        var exception = Record.Exception(() =>
        {
            dialogService.ShowError("Error de Red", "Fallo de conexión en modo degradado");
            dialogService.ShowWarning("Advertencia", "Notificación suprimida");
            dialogService.ShowInfo("Info", "Operación no prestada");
        });

        Assert.Null(exception);
    }

    [Fact]
    public void CloseCurrentModal_WithoutApplication_IsANoOp()
    {
        var dialogService = CreateService(new ClientStateService());

        var exception = Record.Exception(() => dialogService.CloseCurrentModal("result"));

        Assert.Null(exception);
    }

    [Fact]
    public void CloseCurrentModal_ClosesByIdentifierInsteadOfDependingOnFocus()
    {
        var source = File.ReadAllText(ResolveServiceFile());

        // El comando enrutado con target nulo resuelve desde Keyboard.FocusedElement; al cerrar
        // la ventana de confirmación el foco puede quedar fuera del DialogHost y el cobro no cierra.
        Assert.Contains("DialogHost.Close(RootDialogIdentifier, result)", source, StringComparison.Ordinal);
        Assert.Contains("private const string RootDialogIdentifier = \"RootDialog\";", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CloseDialogCommand.Execute(result, null)", source, StringComparison.Ordinal);
    }

    private static string ResolveServiceFile()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Services", "WpfDialogService.cs");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Services/WpfDialogService.cs.");
    }
}
