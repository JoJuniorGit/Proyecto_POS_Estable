using System.Globalization;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PilotUiAutomation;

public static class PosActions
{
    public static decimal ParseUiNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0m;
        var match = Regex.Match(text, @"-?\d[\d.,]*");
        if (!match.Success) return 0m;
        var digits = match.Value;
        int lastComma = digits.LastIndexOf(',');
        int lastDot = digits.LastIndexOf('.');
        if (lastComma >= 0 && lastDot >= 0)
        {
            digits = lastComma > lastDot
                ? digits.Replace(".", string.Empty).Replace(',', '.')
                : digits.Replace(",", string.Empty);
        }
        else if (lastComma >= 0)
        {
            if (digits.Length - lastComma - 1 == 3 && Regex.IsMatch(digits, @"^\d{1,3}(,\d{3})+$"))
                digits = digits.Replace(",", string.Empty);
            else
                digits = digits.Replace(',', '.');
        }
        else if (lastDot >= 0)
        {
            if (digits.Length - lastDot - 1 == 3 && Regex.IsMatch(digits, @"^\d{1,3}(\.\d{3})+$"))
                digits = digits.Replace(".", string.Empty);
        }
        return decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    public static void SetSearch(WpfSession session, string text)
    {
        var window = session.MainWindow!;
        var search = Uia.ById(window, "Pos_SearchInput")?.AsTextBox()
            ?? throw new InvalidOperationException("Pos_SearchInput not found");
        try { window.SetForeground(); } catch { }
        try { search.Focus(); } catch { }
        search.Text = string.Empty;
        search.Text = text;
    }

    public static AutomationElement? FindSuggestionPopup(WpfSession session)
    {
        var window = session.MainWindow!;
        var direct = Uia.RetryUia(() => window.FindFirstDescendant(cf => cf.ByAutomationId("Pos_SuggestionsList")));
        if (direct != null) return direct;
        try
        {
            foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
            {
                var list = Uia.RetryUia(() => top.FindFirstDescendant(cf => cf.ByAutomationId("Pos_SuggestionsList")));
                if (list != null) return list;
            }
        }
        catch { }
        return null;
    }

    public static bool CartHasProduct(WpfSession session, string productName)
    {
        var window = session.MainWindow!;
        return Uia.RetryUia(() =>
        {
            var grid = window.FindFirstDescendant(cf => cf.ByAutomationId("Pos_CartGrid"));
            if (grid == null) return false;
            return grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Any(t => (t.Name ?? string.Empty).Contains(productName, StringComparison.OrdinalIgnoreCase));
        });
    }

    private static void DumpDiagnostics(WpfSession session, string label)
    {
        try
        {
            var window = session.MainWindow!;
            var grid = Uia.ById(window, "Pos_CartGrid");
            var total = Uia.ById(window, "Pos_TotalAmountText")?.Name;
            var gridSummary = "(grid null)";
            if (grid != null)
            {
                var kids = grid.FindAllDescendants()
                    .Where(e => !string.IsNullOrWhiteSpace(e.Name) || !string.IsNullOrWhiteSpace(e.Properties.AutomationId.ValueOrDefault))
                    .Take(40)
                    .Select(e => $"{e.ControlType}/{e.Properties.AutomationId.ValueOrDefault}/{e.Name}");
                gridSummary = string.Join(" ; ", kids);
            }
            var tops = session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId))
                .Select(t => $"{t.Properties.AutomationId.ValueOrDefault}/{t.Name}").ToArray();
            Console.WriteLine($"  [debug] {label}: total='{total}' grid={gridSummary}; tops={string.Join(",", tops)}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [debug] {label}: dump failed {ex.Message}");
        }
    }

    public static bool AddProductToCart(WpfSession session, string sku, string productName, int timeoutMs = 20000)
    {
        var window = session.MainWindow!;
        if (CartHasProduct(session, productName)) return true;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        int attempts = 0;
        bool dispatched = false;
        while (DateTime.UtcNow < deadline)
        {
            attempts++;
            try
            {
                if (!dispatched)
                {
                    SetSearch(session, sku);
                }
                Thread.Sleep(dispatched ? 300 : 700);
                if (CartHasProduct(session, productName))
                {
                    Thread.Sleep(300);
                    return true;
                }
                if (dispatched) continue;

                var list = Uia.WaitFor(() => FindSuggestionPopup(session), 1800, 150);
                if (list == null) { Console.WriteLine("  [debug] suggestion popup not found"); continue; }
                var items = Uia.RetryUia(() => list.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem))) ?? Array.Empty<AutomationElement>();
                Console.WriteLine($"  [debug] suggestion list found, items={items.Length}");
                if (items.Length == 0) continue;
                AutomationElement? match = null;
                foreach (var item in items)
                {
                    var names = new List<string> { item.Name ?? string.Empty };
                    try
                    {
                        names.AddRange(item.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(t => t.Name ?? string.Empty));
                    }
                    catch { }
                    var blob = string.Join(" ", names);
                    if (blob.Contains(productName, StringComparison.OrdinalIgnoreCase)
                        || blob.Contains(sku, StringComparison.OrdinalIgnoreCase))
                    {
                        match = item;
                        break;
                    }
                }
                match ??= items.Length == 1 ? items[0] : null;
                Console.WriteLine($"  [debug] list items names: {string.Join(" || ", items.Select(i => $"{i.Name}[{string.Join(',', i.BoundingRectangle)}]"))}; match={(match == null ? "null" : match.Name + "[" + match.BoundingRectangle + "]")}");
                if (match == null) continue;

                try { window.SetForeground(); } catch { }
                try { match.AsListBoxItem().Select(); } catch { }
                try
                {
                    match.Click();
                }
                catch
                {
                    var rect = match.BoundingRectangle;
                    if (!rect.IsEmpty)
                    {
                        FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
                    }
                }
                dispatched = true;
                if (Uia.WaitUntil(() => CartHasProduct(session, productName), 3000))
                {
                    Thread.Sleep(300);
                    return true;
                }
                // Keyboard fallback: re-focus the search box and commit with Enter.
                try { window.SetForeground(); } catch { }
                SetSearch(session, sku);
                Thread.Sleep(400);
                try { Uia.ById(window, "Pos_SearchInput")?.Focus(); } catch { }
                Keyboard.Press(VirtualKeyShort.RETURN);
                if (Uia.WaitUntil(() => CartHasProduct(session, productName), 3000))
                {
                    Thread.Sleep(300);
                    return true;
                }
                // Reset dispatch so a stale search can retry once.
                dispatched = false;
                SetSearch(session, sku);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [debug] AddProduct attempt {attempts} error: {ex.Message}");
            }
            Thread.Sleep(300);
        }
        return CartHasProduct(session, productName);
    }

    public static decimal ReadTotal(WpfSession session)
    {
        var name = Uia.ById(session.MainWindow!, "Pos_TotalAmountText")?.Name ?? string.Empty;
        return ParseUiNumber(name);
    }

    public static string ReadCartQuantityText(WpfSession session, string productName)
    {
        var window = session.MainWindow!;
        return Uia.RetryUia(() =>
        {
            var grid = window.FindFirstDescendant(cf => cf.ByAutomationId("Pos_CartGrid"));
            if (grid == null) return string.Empty;
            var texts = grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Select(t => t.Name ?? string.Empty)
                .Where(n => n.StartsWith("Cantidad ", StringComparison.OrdinalIgnoreCase));
            return string.Join(" | ", texts);
        }) ?? string.Empty;
    }

    public static bool OpenCheckout(WpfSession session, int timeoutMs = 12000)
    {
        var window = session.MainWindow!;
        var btn = Uia.WaitFor(() =>
        {
            var b = Uia.ById(window, "Pos_CheckoutButton")?.AsButton();
            return b is { IsEnabled: true } ? b : null;
        }, timeoutMs);
        if (btn == null) return false;
        Uia.Invoke(btn);
        var title = Uia.WaitById(window, "Checkout_Title", timeoutMs);
        Thread.Sleep(500);
        return title != null;
    }

    public static bool AddPayment(WpfSession session, string methodName, string amountText, string? reference = null, int timeoutMs = 12000)
    {
        var window = session.MainWindow!;
        var combo = Uia.WaitFor(() => Uia.ById(window, "Checkout_PaymentMethodCombo")?.AsComboBox(), timeoutMs);
        if (combo == null) throw new InvalidOperationException("Checkout payment method combo missing");
        if (!Uia.SelectedComboText(combo).Contains(methodName, StringComparison.OrdinalIgnoreCase))
        {
            var item = Uia.SelectComboByText(combo, methodName);
            if (item == null)
            {
                try { combo.Focus(); Keyboard.Press(VirtualKeyShort.DOWN); } catch { }
            }
        }
        Thread.Sleep(300);
        var amount = Uia.WaitById(window, "Checkout_AmountInput", timeoutMs)?.AsTextBox()
            ?? throw new InvalidOperationException("Checkout amount input missing");
        Uia.SetText(amount, amountText);
        Thread.Sleep(250);
        if (reference != null)
        {
            var refInput = Uia.ById(window, "Checkout_ReferenceInput")?.AsTextBox();
            if (refInput == null) throw new InvalidOperationException("Checkout reference input missing");
            Uia.SetText(refInput, reference);
            Thread.Sleep(200);
        }
        var addButton = Uia.WaitFor(() =>
        {
            var b = Uia.ById(window, "Checkout_AddPaymentButton")?.AsButton();
            return b is { IsEnabled: true } ? b : null;
        }, 5000);
        if (addButton == null) return false;
        Uia.Invoke(addButton);
        Thread.Sleep(600);
        return true;
    }

    public static string? ReadFocusedOrAnyError(WpfSession session)
    {
        var window = session.MainWindow!;
        var texts = Uia.RetryUia(() => window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Select(t => t.Name ?? string.Empty)
            .Where(n => n.Contains("insuficiente", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("referencia", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("redondeo", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("error", StringComparison.OrdinalIgnoreCase)
                        || n.Contains("no se pudo", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .ToArray()) ?? Array.Empty<string>();
        return texts.Length == 0 ? null : string.Join(" | ", texts);
    }

    public static Window? WaitForTopWindowByTitleOrId(WpfSession session, string idOrTitleFragment, int timeoutMs = 10000)
    {
        return Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            var top = session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId));
            return top.Select(t => t.AsWindow()).FirstOrDefault(w =>
                (w.Properties.AutomationId.ValueOrDefault ?? string.Empty).Contains(idOrTitleFragment, StringComparison.OrdinalIgnoreCase)
                || (w.Name ?? string.Empty).Contains(idOrTitleFragment, StringComparison.OrdinalIgnoreCase));
        }), timeoutMs);
    }

    public static string? ReadDialogTexts(WpfSession session, string automationIdOrTitleFragment)
    {
        var win = WaitForTopWindowByTitleOrId(session, automationIdOrTitleFragment, 800);
        if (win != null) return Uia.ReadAllText(win);
        var inMain = Uia.ById(session.MainWindow!, automationIdOrTitleFragment);
        return inMain != null ? Uia.ReadAllText(inMain) : null;
    }
}
