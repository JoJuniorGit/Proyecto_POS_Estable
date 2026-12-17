using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.Tools;
using FlaUI.UIA3;

namespace PilotUiAutomation;

public static class Uia
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr hwnd);

    public static void EnableDpiAwareness()
    {
        try { SetProcessDPIAware(); } catch { }
    }

    public static void Sleep(int ms) => Thread.Sleep(ms);

    public static T? RetryUia<T>(Func<T?> operation, int attempts = 4, int backoffMs = 350)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return operation(); }
            catch (COMException) when (attempt < attempts) { Thread.Sleep(backoffMs); }
            catch (FlaUI.Core.Exceptions.ElementNotAvailableException) when (attempt < attempts) { Thread.Sleep(backoffMs); }
            catch (InvalidOperationException) when (attempt < attempts) { Thread.Sleep(backoffMs); }
        }
    }

    public static T? WaitFor<T>(Func<T?> probe, int timeoutMs = 12000, int intervalMs = 200) where T : class
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var value = RetryUia(probe, attempts: 1);
                if (value != null) return value;
            }
            catch (COMException) { }
            catch (FlaUI.Core.Exceptions.ElementNotAvailableException) { }
            catch (InvalidOperationException) { }
            Thread.Sleep(intervalMs);
        }
        return null;
    }

    public static bool WaitUntil(Func<bool> probe, int timeoutMs = 12000, int intervalMs = 200)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            try { if (probe()) return true; } catch { /* retry */ }
            Thread.Sleep(intervalMs);
        }
        return false;
    }

    public static AutomationElement? ById(AutomationElement root, string id)
        => RetryUia(() => root.FindFirstDescendant(cf => cf.ByAutomationId(id)));

    public static AutomationElement? WaitById(AutomationElement root, string id, int timeoutMs = 12000)
        => WaitFor(() => ById(root, id), timeoutMs);

    public static AutomationElement? ByName(AutomationElement root, string name)
        => RetryUia(() => root.FindFirstDescendant(cf => cf.ByName(name)));

    public static AutomationElement? ByTextContaining(AutomationElement root, string fragment)
        => RetryUia(() => root.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).FirstOrDefault(e => (e.Name ?? string.Empty).Contains(fragment, StringComparison.OrdinalIgnoreCase)));

    public static AutomationElement? ByNameContaining(AutomationElement root, ControlType? type, string fragment)
        => RetryUia(() => root.FindAllDescendants(cf => type.HasValue ? cf.ByControlType(type.Value) : cf.ByControlType(ControlType.Custom))
            .FirstOrDefault(e => (e.Name ?? string.Empty).Contains(fragment, StringComparison.OrdinalIgnoreCase)));

    public static AutomationElement? FindButtonByText(AutomationElement root, string fragment, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var found = RetryUia(() => root.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .FirstOrDefault(b => (b.Name ?? string.Empty).Contains(fragment, StringComparison.OrdinalIgnoreCase)
                                     || (b.Properties.HelpText.ValueOrDefault ?? string.Empty).Contains(fragment, StringComparison.OrdinalIgnoreCase)));
            if (found != null) return found;
            Thread.Sleep(200);
        }
        return null;
    }

    public static bool Invoke(AutomationElement element)
    {
        try
        {
            if (element.Patterns.Invoke.IsSupported)
            {
                element.Patterns.Invoke.Pattern.Invoke();
                return true;
            }
        }
        catch (FlaUI.Core.Exceptions.ElementNotEnabledException) { return false; }
        catch (COMException) { }

        try
        {
            element.Focus();
            element.Click();
            return true;
        }
        catch
        {
            try
            {
                var rect = element.BoundingRectangle;
                if (!rect.IsEmpty)
                {
                    Mouse.Click(new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    public static bool ClickCenter(AutomationElement element)
    {
        try
        {
            element.Focus();
            var rect = element.BoundingRectangle;
            if (rect.IsEmpty) return false;
            Mouse.Click(new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
            return true;
        }
        catch { return false; }
    }

    public static bool DoubleClickCell(AutomationElement element)
    {
        try
        {
            var rect = element.BoundingRectangle;
            if (rect.IsEmpty) return false;
            var point = new Point(rect.Left + Math.Max(8, rect.Width / 2), rect.Top + rect.Height / 2);
            Mouse.MoveTo(point);
            Mouse.DoubleClick(point);
            return true;
        }
        catch { return false; }
    }

    public static void SetText(TextBox textBox, string text)
    {
        try { textBox.Focus(); } catch { }
        textBox.Text = text;
    }

    public static string ReadAllText(AutomationElement root)
    {
        try
        {
            var texts = root.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Select(e => e.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n));
            return string.Join(" | ", texts);
        }
        catch { return string.Empty; }
    }

    public static AutomationElement? SelectComboByText(ComboBox combo, string text)
    {
        try
        {
            var item = combo.Select(text);
            if (item != null) return item;
        }
        catch { }

        try
        {
            combo.Expand();
            Thread.Sleep(200);
            var items = combo.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
            var match = items.FirstOrDefault(i => (i.Name ?? string.Empty).Contains(text, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                try { match.Patterns.SelectionItem.Pattern.Select(); } catch { }
                try { combo.Collapse(); } catch { }
                return match;
            }
            try { combo.Collapse(); } catch { }
        }
        catch { }
        return null;
    }

    public static string SelectedComboText(ComboBox combo)
    {
        try { return combo.SelectedItem?.Name ?? string.Empty; }
        catch { return string.Empty; }
    }

    public static string Screenshot(Window window, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var rect = window.BoundingRectangle;
            var screenW = GetSystemMetrics(0);
            var screenH = GetSystemMetrics(1);
            var capture = new Rectangle(0, 0, screenW, screenH);
            using var bmp = new Bitmap(capture.Width, capture.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(capture.Left, capture.Top, 0, 0, capture.Size);
            }
            bmp.Save(path, ImageFormat.Png);
            return path;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [WARN] screenshot failed: {ex.Message}");
            return path;
        }
    }

    public static void DismissAllModals(Window mainWindow, UIA3Automation automation, int processId)
    {
        for (int i = 0; i < 4; i++)
        {
            bool acted = false;
            try
            {
                var cancel = ById(mainWindow, "CashTransaction_CancelButton") ?? FindButtonByText(mainWindow, "Cancelar", 300);
                if (cancel != null && !cancel.Properties.IsOffscreen.ValueOrDefault) { Invoke(cancel); acted = true; Thread.Sleep(300); }
            }
            catch { }
            try
            {
                var topLevels = automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(processId));
                foreach (var top in topLevels)
                {
                    var dialogId = top.Properties.AutomationId.ValueOrDefault ?? string.Empty;
                    if (dialogId.StartsWith("CustomDialogWindow_", StringComparison.Ordinal))
                    {
                        var btn = ById(top, "CustomDialog_ConfirmButton") ?? FindButtonByText(top, "Aceptar", 300) ?? FindButtonByText(top, "Entendido", 300);
                        if (btn != null) { Invoke(btn); acted = true; Thread.Sleep(200); }
                    }
                }
            }
            catch { }
            if (!acted) break;
        }
    }
}
