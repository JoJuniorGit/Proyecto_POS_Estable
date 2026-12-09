using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace CommandCenter.Tests.Fixtures;

internal static class WpfStaHelper
{
    /// <summary>
    /// Shuts down an ephemeral STA thread's Dispatcher unless it owns Application.Current,
    /// avoiding leaking Dispatcher frames while keeping the process-wide WPF Application intact.
    /// </summary>
    public static void ShutdownDetachedDispatcher()
    {
        var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        if (dispatcher is not null
            && !ReferenceEquals(dispatcher, Application.Current?.Dispatcher)
            && !dispatcher.HasShutdownStarted)
        {
            dispatcher.InvokeShutdown();
        }
    }
}
