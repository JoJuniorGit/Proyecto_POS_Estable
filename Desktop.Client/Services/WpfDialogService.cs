using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Core.Common;
using Core.DTOs;
using Core.Logging;
using Desktop.Client.Views;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.Logging;

namespace Desktop.Client.Services;

public partial class WpfDialogService : IDialogService
{
    private readonly IClientStateService _clientState;
    private readonly ISalesService _salesService;
    private readonly IProductService? _productService;
    private readonly ILogger<WpfDialogService>? _logger;

    // Contador de diálogos modales abiertos (ventanas ShowDialog y DialogHost). Todos los
    // diálogos se abren desde esta clase, así que este contador cubre la app completa.
    private int _openModalCount;

    /// <summary>true si hay un diálogo modal abierto (ventana ShowDialog o DialogHost).</summary>
    public bool HasOpenModalDialog => _openModalCount > 0;

    private IDisposable TrackModal()
    {
        _openModalCount++;
        return new ModalScope(this);
    }

    private sealed class ModalScope : IDisposable
    {
        private readonly WpfDialogService _owner;
        public ModalScope(WpfDialogService owner) => _owner = owner;
        public void Dispose() => _owner._openModalCount--;
    }

    private readonly IConnectionManager? _connectionManager;
    private readonly ISubnetScannerService? _scannerService;
    private readonly System.Net.Http.IHttpClientFactory? _httpClientFactory;
    private readonly IExchangeRateService? _exchangeRateService;
    private readonly ICashDrawerService? _cashDrawerService;
    private readonly IAuthorizationHubService? _authorizationHubService;
    private readonly IDispatcherInvoker? _dispatcherInvoker;

    public WpfDialogService(
        IClientStateService clientState, 
        ISalesService? salesService = null, 
        IProductService? productService = null, 
        ILogger<WpfDialogService>? logger = null,
        IConnectionManager? connectionManager = null,
        ISubnetScannerService? scannerService = null,
        System.Net.Http.IHttpClientFactory? httpClientFactory = null,
        IExchangeRateService? exchangeRateService = null,
        ICashDrawerService? cashDrawerService = null,
        IAuthorizationHubService? authorizationHubService = null,
        IDispatcherInvoker? dispatcherInvoker = null)
    {
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _salesService = salesService!;
        _productService = productService;
        _logger = logger;
        _connectionManager = connectionManager;
        _scannerService = scannerService;
        _httpClientFactory = httpClientFactory;
        _exchangeRateService = exchangeRateService;
        _cashDrawerService = cashDrawerService;
        _authorizationHubService = authorizationHubService;
        _dispatcherInvoker = dispatcherInvoker;
    }

    private static bool HasActiveUiDispatcher()
    {
        var dispatcher = Application.Current?.Dispatcher;
        return dispatcher != null
            && !dispatcher.HasShutdownStarted
            && !dispatcher.HasShutdownFinished
            && dispatcher.Thread.IsAlive;
    }

    // Test seam: WPF UI tests can supply an active dispatcher without creating a process-wide Application.
    protected virtual Dispatcher? ResolveUiDispatcher()
        => HasActiveUiDispatcher() ? Application.Current!.Dispatcher : null;

    public async Task<object?> ShowModalAsync(object content, string? dialogIdentifier = null)
    {
        if (!HasActiveUiDispatcher())
        {
            _logger?.LogWarning("[NO-OP DIALOG SUPPRESSED] Sin Dispatcher UI activo en ShowModalAsync.");
            return null;
        }

        using var scope = TrackModal();
        return await DialogHost.Show(content, dialogIdentifier ?? RootDialogIdentifier);
    }

    public void CloseCurrentModal(object? result = null)
    {
        if (!HasActiveUiDispatcher())
        {
            _logger?.LogWarning("[NO-OP DIALOG SUPPRESSED] Sin Dispatcher UI activo en CloseCurrentModal.");
            return;
        }

        try
        {
            // Cierre determinista por identificador: el comando enrutado depende del foco y,
            // al cerrar una ventana de confirmación, el foco puede quedar fuera del DialogHost.
            DialogHost.Close(RootDialogIdentifier, result);
        }
        catch (InvalidOperationException ex)
        {
            // Ningún modal abierto (o host todavía no cargado): no hay nada que cerrar.
            _logger?.LogDebug(ex, "CloseCurrentModal sin DialogHost abierto.");
        }
    }

    private const string RootDialogIdentifier = "RootDialog";

    public bool ShowConfirm(string title, string message)
    {
        if (!HasActiveUiDispatcher())
        {
            // Seguridad Extrema / Denegación por Defecto:
            // Sin contexto UI activo no es posible obtener confirmación humana del cajero.
            string logMessage = $"[NO-OP DIALOG SUPPRESSED - ACTION DENIED] Sin Dispatcher UI activo en ShowConfirm. Operación denegada automáticamente: {title} - {message}";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return false;
        }

        if (_clientState.IsFatalErrorActive)
        {
            // Política de Denegación Estricta sin Excepciones / Defensa en Profundidad:
            // Blinda el sistema frente a operaciones destructivas que no dependen de HTTP.
            // En estado degradado se bloquea EN RAÍZ cualquier acción que pida confirmación humana
            // para evitar malinterpretaciones del cajero; el diálogo no se renderiza y retorna false.
            string logMessage = $"[CIRCUIT BREAKER - ACTION DENIED] Cortacircuitos activo en ShowConfirm. Operación denegada de raíz: {title} - {message}";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return false;
        }

        using var _ = TrackModal();
        bool? dialogResult = false;
        if (Application.Current.Dispatcher.CheckAccess())
        {
            var dialog = new CustomDialogWindow(title, message, CustomDialogType.Confirm);
            dialogResult = dialog.ShowDialog();
        }
        else
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                var dialog = new CustomDialogWindow(title, message, CustomDialogType.Confirm);
                dialogResult = dialog.ShowDialog();
            });
        }

        return dialogResult == true;
    }

    public void ShowError(string title, string message)
    {
        ShowNotificationDialog(title, message, CustomDialogType.Error, "ShowError");
    }

    public void ShowWarning(string title, string message)
    {
        ShowNotificationDialog(title, message, CustomDialogType.Warning, "ShowWarning");
    }

    public void ShowInfo(string title, string message)
    {
        ShowNotificationDialog(title, message, CustomDialogType.Info, "ShowInfo");
    }

    public void ShowMessage(string title, string message)
    {
        ShowWarning(title, message);
    }

    private void ShowNotificationDialog(string title, string message, CustomDialogType type, string methodName)
    {
        var dispatcher = ResolveUiDispatcher();
        if (dispatcher is null)
        {
            string logMessage = $"[NO-OP DIALOG SUPPRESSED] Sin Dispatcher UI activo en {methodName}. Diálogo suprimido: {title} - {message}";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return;
        }

        if (_clientState.IsFatalErrorActive)
        {
            string logMessage = $"[CIRCUIT BREAKER - DIALOG SUPPRESSED] Cortacircuitos activo en {methodName}. Diálogo suprimido: {title} - {message}";
            _logger?.LogWarning(logMessage);
            ClientStateLogger.LogWarning(logMessage);
            return;
        }

        if (dispatcher.CheckAccess())
        {
            using var _ = TrackModal();
            PresentNotificationDialog(title, message, type);
        }
        else
        {
            // 8.9-B7: los diálogos informativos no bloquean el hilo de llamada (servicio/polling);
            // se envían al hilo UI en async y se reportan fallos vía SafeFireAndForget.
            dispatcher.InvokeAsync(() =>
            {
                using var _ = TrackModal();
                PresentNotificationDialog(title, message, type);
            }).Task.SafeFireAndForget($"WpfDialogService.{methodName}");
        }
    }

    // Test seam: lets UI tests observe modal tracking across ShowDialog without opening a real window.
    protected virtual void PresentNotificationDialog(string title, string message, CustomDialogType type)
    {
        var dialog = new CustomDialogWindow(title, message, type);
        dialog.ShowDialog();
    }
}
