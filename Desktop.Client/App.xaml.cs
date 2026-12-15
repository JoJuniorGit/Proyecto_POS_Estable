using Core.Diagnostics;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Windows;
using System.Net.Http;
using System;
using System.Threading.Tasks;

namespace Desktop.Client;

public partial class App : Application
{
    /// <summary>
    /// true cuando el cierre de la aplicación ya está en curso (usuario confirmó, apagado del
    /// sistema o error fatal). Suprime la confirmación de cierre en MainWindow.OnClosing.
    /// </summary>
    public static bool IsShutdownRequested { get; set; }

    /// <summary>
    /// Motivo por el que se inició el cierre de la aplicación (para el log en OnExit):
    /// ventana cerrada, apagado del sistema, error fatal o cierre confirmado con diálogo abierto.
    /// </summary>
    public static string ShutdownReason { get; set; } = string.Empty;

    private IHost? _host;
    private bool _isServicesStopped;
    private readonly string _crashPath = GetCrashPath();

    private static string GetCrashPath()
    {
        try
        {
            // 1. En entorno de desarrollo (con start.bat presente), registrar en la raíz del proyecto
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "start.bat")) || File.Exists(Path.Combine(dir.FullName, "Start.bat")) || File.Exists(Path.Combine(dir.FullName, "scripts", "start.bat")))
                {
                    return Path.Combine(dir.FullName, "crash.txt");
                }
                dir = dir.Parent;
            }

            // 2. En producción, registrar en %LOCALAPPDATA% donde usuarios estándar tienen permisos completos de escritura
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string logDir = Path.Combine(localAppData, "CommandCenterPOS", "Logs");
                Directory.CreateDirectory(logDir);
                return Path.Combine(logDir, "crash.txt");
            }
        }
        catch
        {
            // Ignorar y proceder al fallback
        }

        // 3. Fallback de emergencia a %TEMP% con ProcessId para evitar colisiones entre instancias concurrentes
        return Path.Combine(Path.GetTempPath(), $"commandcenter_wpf_crash_{Environment.ProcessId}.txt");
    }

    public App()
    {
        try
        {
            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(System.Windows.Markup.XmlLanguage.GetLanguage(System.Globalization.CultureInfo.CurrentCulture.IetfLanguageTag)));
        }
        catch { }

        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        SessionEnding += (s, e) =>
        {
            IsShutdownRequested = true;
            ShutdownReason = "Apagado del sistema operativo (sesión de Windows finalizando)";
        };
    }

    private static void ConfigureCertificateTrustPrompt()
    {
        CertificatePinning.ConfigureConfirmationPrompt(info =>
        {
            var application = Application.Current;
            var dispatcher = application?.Dispatcher;
            if (application is null || dispatcher is null)
            {
                return false;
            }

            // El callback TLS corre en un hilo de red: el diálogo se muestra en el hilo de UI.
            return dispatcher.Invoke(new Func<bool>(() =>
            {
                var dialog = new Views.CertificateTrustDialog(info);
                var owner = application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
                            ?? application.MainWindow;
                if (owner is not null && owner.IsVisible)
                {
                    dialog.Owner = owner;
                }
                else
                {
                    // 15C: el primer contacto TLS ocurre durante el arranque, cuando todavía no
                    // existe una ventana dueña. El diálogo se crea sin owner, con
                    // ShowInTaskbar=False y CenterOwner sin dueño: MainWindow y el diálogo de
                    // conexión se muestran encima y el prompt queda inalcanzable (modal fantasma).
                    // Centrado en pantalla + Topmost garantizan que el operador pueda resolverlo.
                    dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    dialog.Topmost = true;
                }

                return dialog.ShowDialog() == true;
            }));
        });
    }

    private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        RecordUnhandledException("UI Exception", "WpfDesktop.DispatcherUnhandledException", e.Exception);
        e.Handled = true;
        IsShutdownRequested = true;
        ShutdownReason = "Error fatal (excepción de UI)";
        Shutdown();
    }

    private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            RecordUnhandledException("AppDomain Exception", "WpfDesktop.UnhandledException", ex);
        }
        try { Environment.Exit(1); } catch { }
    }

    private void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        RecordUnhandledException("Task Exception", "WpfDesktop.TaskUnobservedException", e.Exception);
        e.SetObserved();
    }

    private void RecordUnhandledException(string fileCategory, string logContext, Exception ex)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
              .Append(fileCategory).Append(": ").Append(ex.GetType().FullName).Append(": ")
              .Append(ex.Message).Append('\n').Append(ex.StackTrace).Append('\n');

            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
            {
                sb.Append("--- Inner: ").Append(inner.GetType().FullName).Append(": ")
                  .Append(inner.Message).Append('\n').Append(inner.StackTrace).Append('\n');
            }

            File.AppendAllText(_crashPath, sb.ToString() + "\n");
        }
        catch { }
        Core.Logging.AppLogger.LogCrash(ex, logContext);
    }

    public IHost CreateAndStartHost(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        // 8.6-B5: acota el teardown del host (Dispose best-effort de salida) a 3s máx.
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(opts =>
            opts.ShutdownTimeout = TimeSpan.FromSeconds(3));

        // Service Registration
        builder.Services.AddSingleton<IClientStateService, ClientStateService>();
        builder.Services.AddSingleton<IClientSettingsStore, ClientSettingsStore>();
        builder.Services.AddSingleton<ISaleRecoveryStore, SaleRecoveryStore>();
        builder.Services.AddSingleton<ISubnetScannerService, SubnetScannerService>();
        builder.Services.AddSingleton<IConnectionManager, ConnectionManager>();
        builder.Services.AddSingleton<IDialogService, WpfDialogService>();
        builder.Services.AddSingleton<IDispatcherInvoker, WpfDispatcherInvoker>();
        builder.Services.AddSingleton<IFilePickerDialog, WpfFilePickerDialog>();
        builder.Services.AddSingleton<IAppShutdown, WpfAppShutdown>();
        builder.Services.AddSingleton<IJitterProvider, ProductionJitterProvider>();
        builder.Services.AddSingleton<ISecureTokenStorageService, SecureTokenStorageService>();
        builder.Services.AddSingleton<UserSession>();
        builder.Services.AddTransient<UserSessionHeaderHandler>();
        builder.Services.AddTransient<ResilienceHandler>();
        // Wave 3 #9: re-resolves the current server URI on every request (see ConfigureClient).
        builder.Services.AddTransient<DynamicBaseAddressHandler>();

#if DISABLE_E2E_MOCK
        // Wave 3 #10 (production installer build: DISABLE_E2E_MOCK): the mock handler is
        // not compiled in, so --e2e can never activate fake admin/invoice-42 mode here.
        bool isE2E = false;
        if (args != null && Array.Exists(args, a => a.Equals("--e2e", StringComparison.OrdinalIgnoreCase)))
        {
            Core.Logging.AppLogger.LogWarn(
                "[SECURITY] --e2e ignorado: este build de produccion no incluye el mock E2E (DisableE2EMock=true).",
                "App.CreateAndStartHost");
        }
#else
        bool isE2E = args != null && Array.Exists(args, a => a.Equals("--e2e", StringComparison.OrdinalIgnoreCase));
        if (isE2E)
        {
            builder.Services.AddSingleton<E2EMockHttpMessageHandler>();
        }
#endif

        void ConfigureClient(IHttpClientBuilder clientBuilder)
        {
#if !DISABLE_E2E_MOCK
            if (isE2E)
            {
                clientBuilder.ConfigurePrimaryHttpMessageHandler<E2EMockHttpMessageHandler>();
            }
            else
#endif
            {
                // HTTPS end-to-end en la LAN: certificados públicos se validan normalmente;
                // certificados locales/autofirmados se aceptan solo por el pin TOFU del host.
                clientBuilder.ConfigurePrimaryHttpMessageHandler(
                    CertificatePinning.CreateHttpClientHandler);
                // Wave 3 #9: BaseAddress queda solo como semilla de arranque (HttpClient
                // exige URI absoluta o BaseAddress antes del pipeline); este handler
                // re-ancla cada request de servidor a la URI vigente de IConnectionManager,
                // asi un cambio de IP re-targeta los clientes vivos sin reiniciar WPF.
                clientBuilder.AddHttpMessageHandler<DynamicBaseAddressHandler>().AddHttpMessageHandler<UserSessionHeaderHandler>().AddHttpMessageHandler<ResilienceHandler>();
            }
        }

        var settingsStore = new ClientSettingsStore();
        var clientSettings = settingsStore.LoadSettings();
        var baseAddressStr = clientSettings.ServerBaseAddress;
        if (string.IsNullOrWhiteSpace(baseAddressStr) || baseAddressStr == "http://localhost:5000/")
        {
            baseAddressStr = builder.Configuration["BackendSettings:BaseAddress"] ?? "https://localhost:5001/";
        }
        if (!isE2E)
        {
            var secureAddress = ServerPortResolver.NormalizeHttpsAddress(baseAddressStr);
            if (!string.Equals(secureAddress, baseAddressStr, StringComparison.OrdinalIgnoreCase))
            {
                settingsStore.UpdateServerAddress(secureAddress, clientSettings.LastKnownServerMachineName);
            }
            baseAddressStr = secureAddress;
        }
        if (!baseAddressStr.EndsWith("/")) baseAddressStr += "/";
        // Wave 3 #9: baseAddressUri is only the startup SEED. DynamicBaseAddressHandler
        // (and, for health/hubs, per-use resolution against IConnectionManager) follows
        // runtime server-address switches instead of this frozen value.
        var baseAddressUri = new Uri(baseAddressStr);

        // 8.9-B6: HealthPollingService SINGLETON. Antes se registraba con AddHttpClient<T,T>
        // (transient): MainViewModel y el job de arranque resolvían instancias distintas y la
        // suscripción a OnHealthRecovered podía perderse. Ahora hay un único HealthPollingService
        // con su propio HttpClient dedicado (sin ResilienceHandler). El timeout del cliente se
        // fija en StartPolling via CancellationToken linkeado (8.9-M12).
        var healthClient = builder.Services.AddHttpClient("HealthPolling", client =>
        {
            client.BaseAddress = baseAddressUri;
        });
#if !DISABLE_E2E_MOCK
        if (isE2E)
        {
            healthClient.ConfigurePrimaryHttpMessageHandler<E2EMockHttpMessageHandler>();
        }
        else
#endif
        {
            healthClient.ConfigurePrimaryHttpMessageHandler(CertificatePinning.CreateHttpClientHandler);
            healthClient.AddHttpMessageHandler<DynamicBaseAddressHandler>();
        }

        builder.Services.AddSingleton<IHealthPollingService>(sp =>
            new HealthPollingService(
                sp.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient("HealthPolling"),
                sp.GetService<IClientStateService>(),
                sp.GetService<IConnectionManager>()));

        ConfigureClient(builder.Services.AddHttpClient<IProductService, ProductService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // 8.179-T2 (S3): cliente tipado del árbol de categorías (filtro de inventario y diálogos) +
        // cliente nombrado que WpfDialogService usa para adjuntarlo al diálogo de producto.
        ConfigureClient(builder.Services.AddHttpClient<ICategoryService, CategoryService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // Paso 15: reporte de rotacion/stock muerto y puente de IDs al dialogo del Paso 9.
        ConfigureClient(builder.Services.AddHttpClient<IInventoryRotationService, InventoryRotationService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient("Categories", client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // 8.177-T3 (S2/S3): cliente del Centro de Auditoría de Kardex (mismo pipeline HTTP).
        ConfigureClient(builder.Services.AddHttpClient<IStockKardexClientService, StockKardexClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // Conteo físico ciego (8.180): misma base HTTP y pipeline de sesión/seguridad.
        ConfigureClient(builder.Services.AddHttpClient<IStockCountClientService, StockCountClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient("SalesApi", client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        builder.Services.AddSingleton<ISalesService>(sp => 
        {
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("SalesApi");
            return new SalesService(httpClient);
        });

        ConfigureClient(builder.Services.AddHttpClient<IPaymentService, PaymentService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient("ExchangeRateApi", client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        builder.Services.AddSingleton<IExchangeRateService>(sp => 
        {
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("ExchangeRateApi");
            // 8.143-fix: en E2E no se abre el hub SignalR real; la tasa proviene del mock HTTP.
            return new ExchangeRateService(httpClient, sp.GetRequiredService<IDispatcherInvoker>(), sp.GetRequiredService<UserSession>(), enableRealtime: !isE2E, connectionManager: sp.GetService<IConnectionManager>());
        });

        // 8.150 (T10, design D7): hub de autorizaciones + cola de notificaciones admin. En E2E no
        // se abre el SignalR real (misma politica de ExchangeRateService); el par REST sigue vivo.
        ConfigureClient(builder.Services.AddHttpClient("AuthorizationApi", client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        builder.Services.AddSingleton<IAuthorizationHubService>(sp =>
        {
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("AuthorizationApi");
            return new AuthorizationHubService(httpClient, sp.GetRequiredService<UserSession>(), enableRealtime: !isE2E, connectionManager: sp.GetService<IConnectionManager>());
        });

        builder.Services.AddSingleton<AuthorizationNotificationViewModel>();

        ConfigureClient(builder.Services.AddHttpClient<IUserService, UserService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // 8.9-L13: los VMs retenidos de por vida por MainViewModel son de-facto singletons;
        // se registran Singleton para que el contenedor refleje su ciclo de vida real.
        builder.Services.AddSingleton<LoginViewModel>();
        builder.Services.AddTransient<PairingQrViewModel>();
        builder.Services.AddTransient<ServerConnectionViewModel>();
        builder.Services.AddTransient<CustomerManagementViewModel>();
        builder.Services.AddSingleton<UsersManagementViewModel>();


        builder.Services.AddSingleton<CartViewModel>();
        builder.Services.AddSingleton<MainViewModel>();
        builder.Services.AddSingleton<PosViewModel>();
        builder.Services.AddSingleton<InventoryViewModel>();
        builder.Services.AddSingleton<StockKardexViewModel>();
        builder.Services.AddSingleton<StockCountViewModel>();
        builder.Services.AddSingleton<SalesHistoryViewModel>();
        builder.Services.AddSingleton<PendingOrdersViewModel>(sp => new Desktop.Client.ViewModels.PendingOrdersViewModel(
            sp.GetRequiredService<Desktop.Client.Services.ISalesService>(),
            sp.GetRequiredService<Desktop.Client.Services.IExchangeRateService>(),
            sp.GetRequiredService<Desktop.Client.Services.IPaymentService>(),
            sp.GetRequiredService<Desktop.Client.Services.IDialogService>(),
            sp.GetRequiredService<Desktop.Client.Services.UserSession>(),
            sp.GetRequiredService<Desktop.Client.Services.ICustomerCreditClientService>()));


        builder.Services.AddSingleton<PendingPickupsViewModel>();

        // T4 (F3): cartera CxC, abonos y estado de cuenta (Admin/Manager/Cashier).
        builder.Services.AddSingleton<CreditReceivablesViewModel>();

        // Fase 1 (Anticipos y Saldo a Favor): billeteras multimonedas, comprobantes y retiro Admin.
        ConfigureClient(builder.Services.AddHttpClient<ICustomerCreditClientService, CustomerCreditClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // Fase 2 (Devoluciones, Cambios por Mercancía y Notas de Crédito): servicio REST unificado.
        ConfigureClient(builder.Services.AddHttpClient<ISalesReturnClientService, SalesReturnClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<ExchangeRateViewModel>();

        // Register new Cash Drawer Service
        ConfigureClient(builder.Services.AddHttpClient<ICashDrawerService, CashDrawerService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient<IBackupClientService, BackupClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient<ISettingsService, SettingsService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // F4-WU1 (Paso 14): Estado de Resultados y reglas de comisión (mismo pipeline de sesión).
        ConfigureClient(builder.Services.AddHttpClient<IProfitabilityClientService, ProfitabilityClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        // 8.211-T4c1 (S9): perfil monetario read-only para la presentación WPF. Comparte el
        // pipeline HTTP configurado (base address, pinning, sesión y resiliencia).
        ConfigureClient(builder.Services.AddHttpClient<IClientMonetaryProfileService, ClientMonetaryProfileService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient<IDailyClosureClientService, DailyClosureClientService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        var versionClient = builder.Services.AddHttpClient<IVersionCheckService, VersionCheckService>(client =>
        {
            client.BaseAddress = baseAddressUri;
            // 8.9-M12: el version-check de arranque nunca debe colgar la UI; timeout duro de 5s.
            client.Timeout = TimeSpan.FromSeconds(5);
        });
        ConfigureClient(versionClient);

        ConfigureClient(builder.Services.AddHttpClient<IProductImportService, ProductImportService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        ConfigureClient(builder.Services.AddHttpClient<ISupplierInvoiceService, SupplierInvoiceService>(client =>
        {
            client.BaseAddress = baseAddressUri;
        }));

        builder.Services.AddSingleton<DailyClosureViewModel>();
        builder.Services.AddSingleton<CashDrawerViewModel>();
        builder.Services.AddSingleton<ImportProductsViewModel>();
        builder.Services.AddSingleton<SupplierInvoiceViewModel>();
        builder.Services.AddSingleton<ProfitabilityViewModel>();

        // Main Window Registration
        builder.Services.AddSingleton<MainWindow>();

        return builder.Build();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            Core.Logging.AppLogger.LogStart("WPF Desktop Client initializing...");
            StartupTimeline.Mark("Wpf.OnStartup.Start");

            // 15C/S8: sin este callback la primera conexión TLS a un servidor de LAN se rechaza
            // (headless/tests); con él, el operador debe aprobar la huella explícitamente.
            ConfigureCertificateTrustPrompt();

            _host = CreateAndStartHost(e.Args);
            await _host.StartAsync();
            StartupTimeline.Mark("Wpf.Host.Started");

            var versionService = _host.Services.GetRequiredService<IVersionCheckService>();
            // 8.9-M12: timeout de 5s en el arranque — si el servidor no responde, se continúa
            // con la versión actual (el servicio degrada a IsCompatible=true y no bloquea).
            using var versionCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var versionCheckTask = versionService.CheckVersionAsync(versionCts.Token);

            // Restaurar sesión previa resguardada en DPAPI (H-DCC-11 / R7) y validar en paralelo con version-check.
            UserSession? restoredSession = null;
            Task<bool>? sessionCheckTask = null;
            try
            {
                var userSession = _host.Services.GetRequiredService<UserSession>();
                if (userSession.TryRestoreTokenFromStorage())
                {
                    restoredSession = userSession;
                    Core.Logging.AppLogger.LogStart($"Sesión previa restaurada exitosamente para '{userSession.UserName}' ({userSession.CurrentUser?.Role}). Validando con el backend...");
                    var userService = _host.Services.GetRequiredService<IUserService>();
                    // Model A (S3): pasar la sesión restaura en ella los flags de cierre por
                    // usuario del perfil /me (el JWT restaurado no los transporta).
                    sessionCheckTask = userService.CheckSessionStatusAsync(userSession);
                }
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.OnStartup.RestoreToken");
            }

            var checkResult = await versionCheckTask;

            if (!checkResult.IsCompatible)
            {
                var currentVersion = Core.Common.AppVersionHelper.CurrentVersion;
                var lockoutVm = new ViewModels.VersionLockoutViewModel(
                    currentVersion,
                    checkResult.MinimumClientVersion,
                    checkResult.UpdateServerUrl,
                    _host.Services.GetRequiredService<IAppShutdown>());
                Core.Logging.AppLogger.LogStart($"Client version obsolete. Installed: {currentVersion}, Required: {lockoutVm.MinimumClientVersion}. Displaying lockout modal.");
                var lockoutDialog = new Views.VersionLockoutDialog(lockoutVm);
                lockoutDialog.ShowDialog();
                ShutdownReason = "Versión del cliente no compatible";
                Shutdown();
                return;
            }

            StartupTimeline.Mark("Wpf.VersionCheck.Done");
            Core.Logging.AppLogger.LogStart("WPF Desktop Client version check passed. Displaying MainWindow.");

            if (restoredSession != null && sessionCheckTask != null)
            {
                try
                {
                    bool isValid = await sessionCheckTask;
                    if (!isValid)
                    {
                        restoredSession.Logout();
                        Core.Logging.AppLogger.LogStart("El token restaurado fue rechazado por el servidor (401). Sesión local purgada.");
                    }
                    else
                    {
                        Core.Logging.AppLogger.LogStart("Token restaurado es válido en el servidor.");
                    }
                }
                catch (Exception ex)
                {
                    Core.Logging.AppLogger.LogCrash(ex, "App.OnStartup.RestoreToken");
                }
            }

            StartupTimeline.Mark("Wpf.SessionReady");

            // 8.211-T6-U12b: install the profile-change listener before applying the profile so
            // every later profile refresh re-evaluates amount bindings in open windows.
            CurrencyBindingRefresher.Install();

            // El primer paint no espera lecturas de presentacion. El formato y el perfil se
            // aplican despues de mostrar Login/Shell y refrescan los bindings con los mensajes
            // existentes; si el backend no responde, quedan los defaults Dual USD/VES.
            var settingsService = _host.Services.GetRequiredService<ISettingsService>();
            var monetaryProfileService = _host.Services.GetRequiredService<IClientMonetaryProfileService>();
            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            mainWindow.Show();
            StartupTimeline.Mark("Wpf.MainWindow.Shown");

            _ = LoadDisplaySettingsAfterShowAsync(settingsService, monetaryProfileService);
        }
        catch (Exception fatalEx)
        {
            Core.Logging.AppLogger.LogFatalCrash("WpfDesktop.OnStartupFatal", fatalEx);
            throw;
        }
    }

    private static async Task LoadDisplaySettingsAfterShowAsync(
        ISettingsService settingsService,
        IClientMonetaryProfileService monetaryProfileService)
    {
        var currencyTask = LoadCurrencyFormatAsync(settingsService);
        var profileTask = LoadMonetaryProfileAsync(monetaryProfileService);
        await Task.WhenAll(currencyTask, profileTask);
        StartupTimeline.Mark("Wpf.DisplaySettings.Loaded");
    }

    private static async Task LoadCurrencyFormatAsync(ISettingsService settingsService)
    {
        try
        {
            CurrencyDisplay.SetFromSetting(
                await settingsService.GetCurrencyFormatAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        }
        catch (TimeoutException)
        {
            CurrencyDisplay.SetFromSetting(null);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogCrash(ex, "App.OnStartup.LoadCurrencyFormat");
            CurrencyDisplay.SetFromSetting(null);
        }
    }

    private static async Task LoadMonetaryProfileAsync(IClientMonetaryProfileService monetaryProfileService)
    {
        try
        {
            using var monetaryProfileCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
            var monetaryProfile = await monetaryProfileService.GetAsync(monetaryProfileCts.Token);
            if (monetaryProfile is null)
            {
                Core.Logging.AppLogger.LogWarn(
                    "No se pudo cargar el perfil monetario; se usan los defaults Dual USD/VES.",
                    "App.OnStartup.LoadMonetaryProfile");
            }

            CurrencyDisplay.SetMonetaryProfile(monetaryProfile);
        }
        catch (Exception ex)
        {
            Core.Logging.AppLogger.LogCrash(ex, "App.OnStartup.LoadMonetaryProfile");
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    /// <summary>
    /// Detiene y dispone de manera asíncrona y no bloqueante los servicios en segundo plano y el Generic Host.
    /// </summary>
    public async Task StopServicesAsync()
    {
        if (_isServicesStopped) return;
        _isServicesStopped = true;

        if (_host != null)
        {
            try
            {
                _host.Services.GetService<ISaleRecoveryStore>()?.Clear();
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.StopServicesAsync.ClearRecovery");
            }

            try
            {
                Core.Logging.AppLogger.LogStart("Deteniendo servicio de sondeo de salud...");
                var healthService = _host.Services.GetService<IHealthPollingService>();
                if (healthService != null)
                {
                    healthService.StopPolling();
                    Core.Logging.AppLogger.LogStart("Servicio de sondeo de salud detenido con éxito.");
                }
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.StopServicesAsync.StopHealthPolling");
            }

            try
            {
                Core.Logging.AppLogger.LogStart("Disponiendo servicio de tasa de cambio y cerrando SignalR...");
                var exchangeRateService = _host.Services.GetService<IExchangeRateService>();
                if (exchangeRateService is IAsyncDisposable asyncExchange)
                {
                    // 8.6-B5: se espera el teardown asíncrono (no Dispose().Wait) desde hilo no-UI.
                    await asyncExchange.DisposeAsync();
                    Core.Logging.AppLogger.LogStart("Servicio de tasa de cambio dispuesto con éxito.");
                }
                else if (exchangeRateService is IDisposable disposableExchange)
                {
                    disposableExchange.Dispose();
                    Core.Logging.AppLogger.LogStart("Servicio de tasa de cambio dispuesto con éxito.");
                }
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.StopServicesAsync.DisposeExchangeRate");
            }

            try
            {
                Core.Logging.AppLogger.LogStart("Disponiendo servicio de hub de autorizaciones y cerrando SignalR...");
                var authorizationHubService = _host.Services.GetService<IAuthorizationHubService>();
                if (authorizationHubService is IAsyncDisposable asyncAuthHub)
                {
                    await asyncAuthHub.DisposeAsync();
                    Core.Logging.AppLogger.LogStart("Servicio de hub de autorizaciones dispuesto con éxito.");
                }
                else if (authorizationHubService is IDisposable disposableAuthHub)
                {
                    disposableAuthHub.Dispose();
                    Core.Logging.AppLogger.LogStart("Servicio de hub de autorizaciones dispuesto con éxito.");
                }
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.StopServicesAsync.DisposeAuthorizationHub");
            }

            try
            {
                Core.Logging.AppLogger.LogStart("Deteniendo Generic Host asíncronamente...");
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _host.StopAsync(cts.Token);
                Core.Logging.AppLogger.LogStart("Generic Host detenido con éxito.");
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.StopServicesAsync.StopHost");
            }

            try
            {
                _host.Dispose();
                _host = null;
                Core.Logging.AppLogger.LogStart("Generic Host dispuesto con éxito.");
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.StopServicesAsync.DisposeHost");
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsShutdownRequested = true;
        if (string.IsNullOrEmpty(ShutdownReason)) ShutdownReason = "Cierre de la ventana principal";
        Core.Logging.AppLogger.LogStart($"WPF Desktop Client shutting down. Motivo: {ShutdownReason}");

        if (!_isServicesStopped && _host != null)
        {
            try
            {
                // 8.6-B5: el apagado canónico es ASÍNCRONO en MainWindow.OnClosing (await StopServicesAsync)
                // y ya está completo antes de OnExit. Esta rama es un respaldo best-effort para rutas
                // alternativas: NO se bloquea la UI con Wait/GetResult; se delega al pool y el proceso
                // sigue su salida (el Host limita su propio shutdown vía HostOptions.ShutdownTimeout).
                Core.Logging.AppLogger.LogStart("OnExit: el apagado asíncrono no se completó (ruta alternativa); disponiendo host best-effort.");
                _ = Task.Run(() => _host.Dispose());
            }
            catch (Exception ex)
            {
                Core.Logging.AppLogger.LogCrash(ex, "App.OnExit.StopServices");
            }
        }

        try
        {
            Program.ReleaseSingleInstanceMutex();
        }
        catch { }

        base.OnExit(e);
    }
}

