using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Owns one STA dispatcher and a neutral keeper window for the lifetime of a UI test class.
/// WPF windows are thread-affine, and <see cref="Application.MainWindow"/> must point to a
/// window created on the same thread as the dialog. Running every test body on this dispatcher
/// lets VariantSelectionDialog use the keeper as Owner without self-owning or crossing threads.
/// </summary>
public sealed class WpfUiThreadFixture : IDisposable
{
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private Dispatcher? _dispatcher;
    private Window? _keeper;
    private Exception? _startupFailure;
    private bool _disposed;

    public WpfUiThreadFixture()
    {
        _thread = new Thread(RunDispatcher)
        {
            IsBackground = true,
            Name = "WpfUiThreadFixture",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(15)))
        {
            throw new TimeoutException("El hilo STA compartido de las pruebas WPF no respondió en 15 segundos.");
        }

        if (_startupFailure is not null)
        {
            throw new InvalidOperationException(
                "No se pudo iniciar el contexto STA compartido de las pruebas WPF.",
                _startupFailure);
        }

        _dispatcher = Dispatcher.FromThread(_thread)
            ?? throw new InvalidOperationException("El hilo STA compartido no expuso un Dispatcher.");
    }

    /// <summary>Marshals a test body onto the shared STA thread and rethrows its failure.</summary>
    public void Run(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var dispatcher = _dispatcher
            ?? throw new InvalidOperationException("El Dispatcher compartido no está disponible.");

        Exception? failure = null;
        dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private void RunDispatcher()
    {
        try
        {
            var application = Application.Current;
            if (application is null)
            {
                var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                application = app;
            }

            // Closing the keeper at Dispose must never shut down the process-wide Application.
            // A pre-existing App from another UI class is already test-configured; touching its
            // properties off-thread would violate WPF thread affinity.
            if (application.Dispatcher.CheckAccess())
            {
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            }

            // Owner requires a window that was already shown, and Application.MainWindow is
            // implicitly assigned to the first window created on the thread. A 1x1 off-screen
            // keeper satisfies both without activating or appearing in the taskbar.
            var keeper = new Window
            {
                Title = "WPF UI test host",
                Width = 1,
                Height = 1,
                Left = -10_000,
                Top = -10_000,
                Opacity = 0,
                ShowActivated = false,
                ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.Manual,
                WindowStyle = WindowStyle.ToolWindow,
            };
            keeper.Show();
            _keeper = keeper;

            if (!ReferenceEquals(application.MainWindow, keeper))
            {
                application.MainWindow = keeper;
            }

            _dispatcher = Dispatcher.CurrentDispatcher;
        }
        catch (Exception ex)
        {
            _startupFailure = ex;
            _ready.Set();
            return;
        }

        _ready.Set();
        Dispatcher.Run();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _dispatcher?.Invoke(() =>
            {
                try
                {
                    var application = Application.Current;
                    if (application is not null && ReferenceEquals(application.MainWindow, _keeper))
                    {
                        application.MainWindow = null!;
                    }
                }
                catch
                {
                    // The Application may belong to another thread if it predated this fixture.
                }

                _keeper?.Close();
                _keeper = null;
            });
        }
        catch
        {
            // Best-effort cleanup: another UI class may have already altered the app dispatcher.
        }
        finally
        {
            _ready.Dispose();
        }
    }
}
