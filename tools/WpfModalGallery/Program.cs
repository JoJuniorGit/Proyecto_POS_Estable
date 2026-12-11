using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;

namespace WpfModalGallery;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var output = args.Length > 0
            ? Path.GetFullPath(args[0])
            : ResolveDefaultOutput();
        var filter = args.Length > 1 ? args[1] : null;
        var maxCaptures = args.Length > 2 && int.TryParse(args[2], out var parsedMax) ? parsedMax : int.MaxValue;
        var viewsOnly = Array.Exists(args, argument => argument.Equals("--views", StringComparison.OrdinalIgnoreCase));
        Directory.CreateDirectory(output);

        Environment.SetEnvironmentVariable("Logging__LogLevel__Default", "Warning");
        Environment.SetEnvironmentVariable("Logging__LogLevel__Microsoft", "Warning");

        // Red de seguridad: si el Generic Host deja un hilo vivo, el proceso no queda colgado.
        var hardStop = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromMinutes(5));
            Process.GetCurrentProcess().Kill();
        })
        {
            IsBackground = true
        };
        hardStop.Start();

        var app = new Desktop.Client.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var host = app.CreateAndStartHost(new[] { "--e2e" });
        var gallery = new Gallery(host.Services, output, filter, maxCaptures, viewsOnly);
        gallery.Run();

        var exitThread = new Thread(() =>
        {
            Thread.Sleep(1500);
            Process.GetCurrentProcess().Kill();
        })
        {
            IsBackground = true
        };
        exitThread.Start();

        Environment.Exit(0);
        return 0;
    }

    private static string ResolveDefaultOutput()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CommandCenter.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? Environment.CurrentDirectory, "artifacts", "wpf-modales");
    }
}
