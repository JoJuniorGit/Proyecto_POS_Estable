using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

public sealed class AuditNavigationTests
{
    [Fact]
    public void MainWindow_ShowsAuditInsteadOfKardex()
    {
        var root = ResolveRepositoryRoot();
        var mainWindow = File.ReadAllText(Path.Combine(root, "Desktop.Client", "MainWindow.xaml"));
        var mainWindowCode = File.ReadAllText(Path.Combine(root, "Desktop.Client", "MainWindow.xaml.cs"));
        var app = File.ReadAllText(Path.Combine(root, "Desktop.Client", "App.xaml.cs"));

        Assert.Contains("Nav_BtnAudit", mainWindow, StringComparison.Ordinal);
        Assert.Contains("Text=\"Auditoría\"", mainWindow, StringComparison.Ordinal);
        Assert.Contains("NavigateToAuditCommand", mainWindow, StringComparison.Ordinal);
        Assert.Contains("ConverterParameter=audit", mainWindow, StringComparison.Ordinal);
        Assert.Contains("SalesAuditViewModel", mainWindow, StringComparison.Ordinal);
        Assert.Contains("AuditView", mainWindowCode, StringComparison.Ordinal);
        Assert.Contains("IAuditClientService", app, StringComparison.Ordinal);

        Assert.DoesNotContain("Nav_BtnStockKardex", mainWindow, StringComparison.Ordinal);
        Assert.DoesNotContain("Kardex", mainWindow, StringComparison.Ordinal);
        Assert.DoesNotContain("StockKardexViewModel", mainWindowCode, StringComparison.Ordinal);
        Assert.DoesNotContain("StockKardex", app, StringComparison.Ordinal);
    }

    private static string ResolveRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "CommandCenter.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException("No se encontró la raíz del repositorio.");
    }
}
