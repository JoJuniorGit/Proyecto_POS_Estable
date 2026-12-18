using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PilotUiAutomation;

public sealed partial class PilotScenarios
{
    private readonly PilotContext _ctx;
    private readonly string _only;

    public PilotScenarios(PilotContext ctx, string only)
    {
        _ctx = ctx;
        _only = only;
    }

    public string NameFor(string id) => id switch
    {
        "1.1" => "WPF decimal quantity sale 1,5 kg in Efectivo Bs.S",
        "1.2" => "WPF custody sale + custody return restores stock and Kardex +2",
        "1.3" => "WPF cash advance with Pago Movil reference and physical Efectivo Bs.S payout",
        "1.4" => "WPF return with Pago Movil reference and open-debt cash refund guard",
        "1.5" => "WPF manual expense from zero-balance method Caja 2 is rejected",
        "1.6" => "WPF Admin -> Cajero session change clears cart and admin actions",
        "1.7" => "WPF checkout credit customer change and USD change history labels",
        "3.1" => "WPF 10s network cut recovery modal, hotkeys blocked, auto reconnect",
        "3.2" => "WPF Daily Closure (Report Z) totals and new session zero counters",
        _ => "Unknown scenario " + id,
    };

    public void Run(string id, WpfSession session, ScenarioReport report)
    {
        switch (id)
        {
            case "1.1": Scenario11_DecimalSale(session, report); break;
            case "1.2": Scenario12_CustodySaleAndReturn(session, report); break;
            case "1.3": Scenario13_CashAdvance(session, report); break;
            case "1.4": Scenario14_ReturnsAndDebtGuard(session, report); break;
            case "1.5": Scenario15_ManualExpenseZeroMethod(session, report); break;
            case "1.6": Scenario16_SessionChangeAdminToCashier(session, report); break;
            case "1.7": Scenario17_CreditCustomerChangeAndUsdChange(session, report); break;
            case "3.1": Scenario31_NetworkCutRecovery(session, report); break;
            case "3.2": Scenario32_DailyClosure(session, report); break;
            default: throw new NotSupportedException("Scenario not implemented: " + id);
        }
    }

    private Window? OpenReturnDialogForInvoice(WpfSession session, int invoice, CheckScope check, ScenarioReport report, string label)
    {
        CloseExtraTopWindows(session);
        DismissSimpleDialogs(session, "Aceptar");
        Thread.Sleep(300);
        session.NavigateTo("Nav_BtnSalesHistory");
        var historySearch = Uia.WaitById(session.MainWindow!, "SalesHistory_SearchInput", 8000)?.AsTextBox()
            ?? throw new InvalidOperationException("SalesHistory search input missing");
        var paddedInvoice = invoice.ToString("D6", CultureInfo.InvariantCulture);
        Uia.SetText(historySearch, paddedInvoice);
        Thread.Sleep(1200);
        Uia.WaitUntil(() =>
        {
            var summary = Uia.ById(session.MainWindow!, "SalesHistory_PageSummary")?.Name ?? string.Empty;
            return summary.Contains("ventas", StringComparison.OrdinalIgnoreCase) && !summary.Contains("0 ventas", StringComparison.OrdinalIgnoreCase);
        }, 4000);
        Shot(_ctx, session, report, $"{label}-history");

        // Ask the real API with the same search term to know the exact row index in the UI grid.
        int targetIndex = -1;
        using (var api = new HttpApi(_ctx.ApiBase))
        {
            api.Login("admin", _ctx.AdminPassword);
            var historyResp = api.GetJson($"/api/sales/history?page=1&pageSize=25&search={paddedInvoice}");
            var idx = 0;
            if (historyResp.Data.ValueKind == JsonValueKind.Object && historyResp.Data.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in itemsEl.EnumerateArray())
                {
                    if (item.GetInt("invoiceNumber") == invoice) { targetIndex = idx; break; }
                    idx++;
                }
            }
        }
        report.Data[$"{label}HistoryTargetIndex"] = targetIndex;
        var historyGrid = Uia.WaitById(session.MainWindow!, "SalesHistory_DataGrid", 6000);
        if (historyGrid == null)
        {
            check.Check(false, $"history grid present for invoice {invoice}");
            return null;
        }
        var gridRect = historyGrid.BoundingRectangle;
        var windowHandle = session.MainWindow!.Properties.NativeWindowHandle.ValueOrDefault;
        double scale = 1.0;
        try { var dpi = Uia.GetDpiForWindow(windowHandle); if (dpi > 0) scale = dpi / 96.0; } catch { }
        var firstRowY = gridRect.Top + (int)((44 + 28) * scale);
        var clickX = gridRect.Left + (int)(200 * scale);
        FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(clickX, firstRowY));
        Thread.Sleep(900);
        var steps = Math.Max(0, targetIndex);
        for (int i = 0; i < steps; i++)
        {
            FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.DOWN);
            Thread.Sleep(350);
        }
        Thread.Sleep(700);
        var returnButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "SalesHistory_ReturnButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 3500);
        if (returnButton == null)
        {
            var grid = Uia.ById(session.MainWindow!, "SalesHistory_DataGrid");
            if (grid != null)
            {
                var rect = grid.BoundingRectangle;
                if (!rect.IsEmpty)
                {
                    FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Right - 45, rect.Top + 60));
                    Thread.Sleep(1000);
                }
            }
            returnButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "SalesHistory_ReturnButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 4000);
        }
        if (returnButton == null)
        {
            Shot(_ctx, session, report, $"{label}-no-return-button");
            check.Check(false, $"return button enabled for invoice {invoice}", Uia.ReadAllText(session.MainWindow!)[..Math.Min(400, Uia.ReadAllText(session.MainWindow!).Length)]);
            return null;
        }
        Uia.Invoke(returnButton);
        var returnWindow = FindTopWindowWith(session, "RegisterReturn_FillAllMaxButton", 10000);
        if (returnWindow == null)
        {
            check.Check(false, $"return dialog opened for invoice {invoice}");
            return null;
        }
        Thread.Sleep(1100);
        return returnWindow;
    }

    private static List<string> GetComboItemNames(ComboBox combo)
    {
        var names = new List<string>();
        try
        {
            combo.Expand();
            Thread.Sleep(350);
            foreach (var item in combo.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)))
            {
                var blob = item.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(blob))
                {
                    try { blob = string.Join(" ", item.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(t => t.Name ?? string.Empty)); } catch { }
                }
                names.Add(blob.Trim());
            }
            try { combo.Collapse(); } catch { }
        }
        catch { }
        return names;
    }

    private static List<Window> GetAllProcessWindows(WpfSession session)
    {
        var list = new List<Window>();
        var seen = new HashSet<IntPtr>();
        void Add(Window w)
        {
            try
            {
                var h = w.Properties.NativeWindowHandle.ValueOrDefault;
                if (h != IntPtr.Zero) { if (seen.Add(h)) list.Add(w); }
                else list.Add(w);
            }
            catch { }
        }
        try
        {
            if (session.App != null)
            {
                foreach (var w in session.App.GetAllTopLevelWindows(session.Automation)) Add(w);
            }
        }
        catch { }
        try
        {
            foreach (var el in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
            {
                try { Add(el.AsWindow()); } catch { }
            }
        }
        catch { }
        return list;
    }

    private static void CloseExtraTopWindows(WpfSession session)
    {
        for (int round = 0; round < 4; round++)
        {
            bool foundAny = false;
            try
            {
                var mainHandle = session.MainWindow?.Properties.NativeWindowHandle.ValueOrDefault ?? IntPtr.Zero;
                foreach (var win in GetAllProcessWindows(session))
                {
                    IntPtr handle = IntPtr.Zero;
                    try { handle = win.Properties.NativeWindowHandle.ValueOrDefault; } catch { }
                    if (handle == mainHandle && mainHandle != IntPtr.Zero) continue;
                    foundAny = true;
                    Console.WriteLine($"  [debug] closing extra window '{win.Name}' id='{win.Properties.AutomationId.ValueOrDefault}'");
                    var btn = Uia.FindButtonByText(win, "Cerrar", 250)
                              ?? Uia.FindButtonByText(win, "Continuar", 200)
                              ?? Uia.FindButtonByText(win, "Aceptar", 200)
                              ?? Uia.FindButtonByText(win, "Entendido", 200)
                              ?? Uia.FindButtonByText(win, "Cancelar", 200);
                    if (btn != null)
                    {
                        Console.WriteLine($"  [debug] clicking button '{btn.Name}'");
                        Uia.Invoke(btn);
                        Thread.Sleep(450);
                    }
                    else
                    {
                        try { win.Close(); Thread.Sleep(300); } catch { }
                    }
                }
            }
            catch { }

            // Owned WPF dialogs (e.g. ReturnReceiptDialog) can surface inside the main window's UIA subtree.
            try
            {
                var mainText = Uia.ReadAllText(session.MainWindow!);
                if (mainText.Contains("Comprobante de devolución", StringComparison.OrdinalIgnoreCase) || mainText.Contains("Nota de crédito / respaldo de devolución", StringComparison.OrdinalIgnoreCase))
                {
                    var closeBtn = Uia.WaitFor(() => Uia.RetryUia(() => session.MainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                        .Select(b => b.AsButton())
                        .FirstOrDefault(b => b.IsEnabled && string.Equals((b.Name ?? string.Empty).Trim(), "Cerrar", StringComparison.OrdinalIgnoreCase))), 1000, 150);
                    if (closeBtn != null)
                    {
                        Console.WriteLine("  [debug] closing return receipt via main-window UIA subtree");
                        Uia.Invoke(closeBtn);
                        foundAny = true;
                        Thread.Sleep(500);
                    }
                }
            }
            catch { }
            if (!foundAny) break;
            Thread.Sleep(350);
        }
    }

    private int CreateCashSaleViaUi(WpfSession session, CheckScope check, ScenarioReport report, string sku, string productName, string bsName, string label)
    {
        session.NavigateTo("Nav_BtnPos");
        var added = PosActions.AddProductToCart(session, sku, productName, 20000);
        check.Require(added, $"{label}: product added to cart");
        check.Require(PosActions.OpenCheckout(session), $"{label}: checkout opened");
        var combo = Uia.WaitFor(() => Uia.ById(session.MainWindow!, "Checkout_PaymentMethodCombo")?.AsComboBox(), 8000);
        check.Require(combo != null, $"{label}: payment method combo visible");
        Uia.SelectComboByText(combo!, bsName);
        Thread.Sleep(400);
        var addPayment = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_AddPaymentButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(addPayment != null, $"{label}: add payment enabled");
        Uia.Invoke(addPayment!);
        Thread.Sleep(700);
        var finalize = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_FinalizeSaleButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 8000);
        check.Require(finalize != null, $"{label}: finalize enabled");
        Uia.Invoke(finalize!);
        var (invoice, _) = WaitForSuccessInvoice(session, 18000);
        Shot(_ctx, session, report, $"{label}-success");
        check.Require(invoice > 0, $"{label}: sale completed with invoice", invoice.ToString(CultureInfo.InvariantCulture));
        DismissSimpleDialogs(session, "Continuar");
        CloseExtraTopWindows(session);
        Thread.Sleep(600);
        return invoice;
    }

    private static ComboBox? FindCombo(WpfSession session, AutomationElement root, int index, string? itemContains = null)
    {
        var combos = Uia.RetryUia(() => root.FindAllDescendants(cf => cf.ByControlType(ControlType.ComboBox))) ?? Array.Empty<AutomationElement>();
        if (itemContains != null)
        {
            foreach (var c in combos)
            {
                var combo = c.AsComboBox();
                try
                {
                    var items = combo.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
                    if (items.Any(i => (i.Name ?? string.Empty).Contains(itemContains, StringComparison.OrdinalIgnoreCase))) return combo;
                }
                catch { }
            }
        }
        return index < combos.Length ? combos[index].AsComboBox() : null;
    }

    private static bool SelectComboItemMatching(WpfSession session, ComboBox combo, Func<string, bool> predicate, out string selectedName)
    {
        selectedName = string.Empty;
        try
        {
            try { combo.Focus(); } catch { }
            combo.Expand();
            Thread.Sleep(350);
            var items = combo.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
            AutomationElement? match = null;
            string matchName = string.Empty;
            foreach (var item in items)
            {
                var blob = item.Name ?? string.Empty;
                if (predicate(blob)) { match = item; matchName = blob; break; }
                try
                {
                    var childText = string.Join(" ", item.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(t => t.Name ?? string.Empty));
                    if (predicate(childText)) { match = item; matchName = childText; break; }
                }
                catch { }
            }
            if (match != null)
            {
                try { match.Patterns.SelectionItem.Pattern.Select(); } catch { try { match.Click(); } catch { } }
                Thread.Sleep(300);
                try { combo.Collapse(); } catch { }
                selectedName = matchName;
                return true;
            }
            try { combo.Collapse(); } catch { }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [debug] combo select error: {ex.Message}");
        }
        return false;
    }

    private static string Shot(PilotContext ctx, WpfSession session, ScenarioReport report, string name)
    {
        var path = Path.Combine(ctx.WpfArtifactsDir, name + ".png");
        Uia.Screenshot(session.MainWindow!, path);
        report.Evidence.Add(path);
        return path;
    }

    private static void DismissSuccessIfPresent(WpfSession session)
    {
        var window = session.MainWindow!;
        for (int i = 0; i < 2; i++)
        {
            var continuar = Uia.FindButtonByText(window, "Continuar", 600);
            if (continuar == null)
            {
                foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
                {
                    continuar = Uia.FindButtonByText(top, "Continuar", 200);
                    if (continuar != null) break;
                }
            }
            if (continuar != null)
            {
                Uia.Invoke(continuar);
                Thread.Sleep(500);
            }
            else
            {
                break;
            }
        }
    }

    private static (int Invoice, string RawText) WaitForSuccessInvoice(WpfSession session, int timeoutMs = 15000)
    {
        string? raw = null;
        int invoice = 0;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline && invoice == 0)
        {
            var sources = new List<AutomationElement> { session.MainWindow! };
            try
            {
                sources.AddRange(session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)));
            }
            catch { }
            foreach (var source in sources)
            {
                var text = Uia.ReadAllText(source);
                var m = Regex.Match(text, @"Factura\s*N[^\d]{0,3}\s*(\d+)", RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    invoice = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    raw = text;
                    break;
                }
            }
            if (invoice == 0)
            {
                // Error dialogs may appear instead of the success view.
                var error = PosActions.ReadFocusedOrAnyError(session);
                if (error != null && Uia.ById(session.MainWindow!, "Checkout_Title") != null)
                {
                    // Keep waiting briefly; checkout modal messages are also caught by caller.
                }
                Thread.Sleep(250);
            }
        }
        return (invoice, raw ?? string.Empty);
    }

    private void AssertNoErrorDialogs(WpfSession session, CheckScope check, string context)
    {
        var errors = new List<string>();
        try
        {
            foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
            {
                var id = top.Properties.AutomationId.ValueOrDefault ?? string.Empty;
                if (id.Contains("CustomDialogWindow_Error", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{top.Name}: {Uia.ReadAllText(top)}");
                }
            }
        }
        catch { }
        check.Check(errors.Count == 0, $"no error dialogs ({context})", string.Join(" || ", errors));
    }

    private bool TrySetCartQuantityByEditing(WpfSession session, string productName, string quantityText, out string debug)
    {
        var window = session.MainWindow!;
        debug = string.Empty;
        var notes = new List<string>();
        try
        {
            var grid = Uia.ById(window, "Pos_CartGrid");
            if (grid == null) { debug = "cart grid missing"; return false; }
            try { window.SetForeground(); } catch { }
            Thread.Sleep(300);

            AutomationElement? WaitEdit() => Uia.WaitFor(() => Uia.RetryUia(() =>
            {
                var edits = grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit));
                return edits.FirstOrDefault();
            }), 1600, 150);

            AutomationElement? edit = null;

            // Attempt 1: single click to focus the row, then double-click the quantity label.
            var qtyLabel = Uia.RetryUia(() => grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .FirstOrDefault(t => (t.Name ?? string.Empty).StartsWith("Cantidad ", StringComparison.OrdinalIgnoreCase)));
            if (qtyLabel != null)
            {
                var rect = qtyLabel.BoundingRectangle;
                notes.Add($"label bounds={rect}");
                if (!rect.IsEmpty)
                {
                    var point = new System.Drawing.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                    Mouse.Click(point);
                    Thread.Sleep(250);
                    Mouse.MoveTo(point);
                    Mouse.DoubleClick(point);
                    edit = WaitEdit();
                    notes.Add($"attempt1 edit={(edit != null)}");
                }
            }

            // Attempt 2: double-click the quantity cell (column 1) itself.
            if (edit == null)
            {
                var cell = Uia.RetryUia(() => grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Custom))
                    .FirstOrDefault(c => (c.Name ?? string.Empty).Contains("columna: 1", StringComparison.OrdinalIgnoreCase)));
                if (cell != null)
                {
                    var rect = cell.BoundingRectangle;
                    notes.Add($"cell1 bounds={rect}");
                    if (!rect.IsEmpty)
                    {
                        var point = new System.Drawing.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
                        Mouse.Click(point);
                        Thread.Sleep(200);
                        Mouse.DoubleClick(point);
                        edit = WaitEdit();
                        notes.Add($"attempt2 edit={(edit != null)}");
                    }
                }
            }

            // Attempt 3: select row via product cell then keyboard Right + F2.
            if (edit == null)
            {
                var productText = Uia.RetryUia(() => grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                    .FirstOrDefault(t => (t.Name ?? string.Empty).Contains(productName, StringComparison.OrdinalIgnoreCase)));
                if (productText != null)
                {
                    var rect = productText.BoundingRectangle;
                    if (!rect.IsEmpty)
                    {
                        Mouse.Click(new System.Drawing.Point(rect.Left + Math.Min(30, rect.Width / 2), rect.Top + rect.Height / 2));
                        Thread.Sleep(300);
                        Keyboard.Press(VirtualKeyShort.RIGHT);
                        Thread.Sleep(200);
                        Keyboard.Press(VirtualKeyShort.F2);
                        Thread.Sleep(300);
                        edit = WaitEdit();
                        notes.Add($"attempt3 edit={(edit != null)}");
                    }
                }
            }

            if (edit == null)
            {
                var names = grid.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit)).Select(e => $"{e.Name}={e.AsTextBox().Text}");
                debug = $"no edit box after attempts ({string.Join("; ", notes)}); edits={string.Join(",", names)}";
                return false;
            }

            try { edit.Focus(); } catch { }
            var tb = edit.AsTextBox();
            tb.Text = quantityText;
            Thread.Sleep(250);
            Keyboard.Press(VirtualKeyShort.RETURN);
            Thread.Sleep(600);
            try { Keyboard.Press(VirtualKeyShort.TAB); } catch { }
            Thread.Sleep(500);
            debug = $"edit text set ({string.Join("; ", notes)})";
            return true;
        }
        catch (Exception ex)
        {
            debug = ex.Message + " :: " + string.Join("; ", notes);
            return false;
        }
    }

    private AutomationElement? FindTopElement(WpfSession session, string automationId, int timeoutMs = 8000)
    {
        return Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
            {
                if (string.Equals(top.Properties.AutomationId.ValueOrDefault, automationId, StringComparison.Ordinal)) return top;
                var el = top.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
                if (el != null) return el;
            }
            return null;
        }), timeoutMs);
    }

    private Window? FindTopWindowWith(WpfSession session, string automationId, int timeoutMs = 8000)
    {
        return Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
            {
                var found = top.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
                if (found != null) return top.AsWindow();
            }
            return null;
        }), timeoutMs);
    }

    private void SelectCustomerInPicker(WpfSession session, string searchText, string displayName, CheckScope check)
    {
        var picker = FindTopWindowWith(session, "CustomerPicker_SearchBox", 8000);
        check.Require(picker != null, "customer picker window opened");
        var search = Uia.ById(picker!, "CustomerPicker_SearchBox")?.AsTextBox()
            ?? throw new InvalidOperationException("CustomerPicker search box missing");
        Uia.SetText(search, searchText);
        Thread.Sleep(1200);
        var pickerTexts = Uia.ReadAllText(picker!);
        var target = Uia.WaitFor(() => Uia.RetryUia(() => picker!.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .FirstOrDefault(t => (t.Name ?? string.Empty).Contains(displayName, StringComparison.OrdinalIgnoreCase))), 6000);
        if (target == null)
        {
            throw new InvalidOperationException($"Customer '{displayName}' not found in picker. Texts: {pickerTexts}");
        }
        var rect = target.BoundingRectangle;
        if (!rect.IsEmpty)
        {
            var pt = new System.Drawing.Point(rect.Left + Math.Min(80, rect.Width / 2), rect.Top + rect.Height / 2);
            FlaUI.Core.Input.Mouse.Click(pt);
            Thread.Sleep(400);
        }
        var primary = Uia.WaitFor(() =>
        {
            var b = Uia.ById(picker!, "CustomerPicker_PrimaryButton")?.AsButton();
            return b is { IsEnabled: true } ? b : null;
        }, 4000);
        if (primary != null)
        {
            Uia.Invoke(primary);
            Thread.Sleep(700);
        }
        if (FindTopWindowWith(session, "CustomerPicker_SearchBox", 1000) != null)
        {
            try { Uia.DoubleClickCell(target); } catch { }
            Thread.Sleep(700);
        }
        var closed = FindTopWindowWith(session, "CustomerPicker_SearchBox", 3000) == null;
        check.Check(closed, "customer picker closed after selecting customer", closed ? null : Uia.ReadAllText(picker!));
    }

    private static void DismissSimpleDialogs(WpfSession session, string preferredButton = "Aceptar")
    {
        for (int i = 0; i < 4; i++)
        {
            bool acted = false;
            var roots = new List<AutomationElement>();
            try { roots.Add(session.MainWindow!); } catch { }
            try { roots.AddRange(GetAllProcessWindows(session)); } catch { }
            try { roots.AddRange(session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId))); } catch { }
            foreach (var root in roots)
            {
                foreach (var label in new[] { preferredButton, "Continuar", "Aceptar", "Entendido" })
                {
                    Button? btn = null;
                    try
                    {
                        btn = root.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                            .Select(b => b.AsButton())
                            .FirstOrDefault(b => b.IsEnabled
                                                 && !b.Properties.IsOffscreen.ValueOrDefault
                                                 && string.Equals((b.Name ?? string.Empty).Trim(), label, StringComparison.OrdinalIgnoreCase));
                    }
                    catch { }
                    if (btn != null)
                    {
                        Uia.Invoke(btn);
                        acted = true;
                        Thread.Sleep(500);
                        break;
                    }
                }
                if (acted) break;
            }
            if (!acted) break;
        }
    }

    private void Scenario11_DecimalSale(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var weighted = new
        {
            Id = _ctx.State.Int("products", "weighted", "id"),
            Name = _ctx.State.Str("products", "weighted", "name"),
            Sku = _ctx.State.Str("products", "weighted", "sku"),
            PriceUsd = _ctx.State.Dec("products", "weighted", "priceUsd"),
            InitialStock = _ctx.State.Dec("products", "weighted", "initialStock"),
        };
        var stockBefore = _ctx.Db.Decimal("SELECT \"StockQuantity\" FROM \"Products\" WHERE \"Id\" = @id", ("@id", weighted.Id));
        var bsId = _ctx.State.Int("paymentMethods", "bsId");
        var bsName = _ctx.State.Str("paymentMethods", "bsName");

        session.NavigateTo("Nav_BtnPos");
        var added = PosActions.AddProductToCart(session, weighted.Sku, weighted.Name, 20000);
        check.Require(added, "weighted product added to cart");
        check.Check(Uia.ReadAllText(session.MainWindow!).Contains(weighted.Name, StringComparison.OrdinalIgnoreCase), "cart shows weighted product");
        Shot(_ctx, session, report, "1-1-cart-initial");

        var edited = TrySetCartQuantityByEditing(session, weighted.Name, "1,5", out var debug);
        check.Check(edited, "quantity edited to 1,5 in DataGrid", debug);
        Thread.Sleep(1000);
        var qtyText = PosActions.ReadCartQuantityText(session, weighted.Name);
        var qtyMatch = Regex.Match(qtyText, @"Cantidad\s+([\d.,]+)");
        var qtyParsed = 0m;
        if (qtyMatch.Success)
        {
            // WPF quantity display uses es-VE culture: comma is the decimal separator and dots group thousands.
            var normalized = qtyMatch.Groups[1].Value.Replace(".", string.Empty).Replace(',', '.');
            decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out qtyParsed);
        }
        check.Check(Math.Abs(qtyParsed - 1.5m) < 0.0001m, "cart quantity displays 1,5 (not 15)", $"raw='{qtyText}' parsed={qtyParsed}");
        check.Check(!qtyText.Contains("Cantidad 15", StringComparison.Ordinal), "cart quantity did not become 15", qtyText);
        Shot(_ctx, session, report, "1-1-cart-1-5");

        var total = PosActions.ReadTotal(session);
        check.Check(total > 0, "cart total updated after decimal quantity", total.ToString(CultureInfo.InvariantCulture));

        var opened = PosActions.OpenCheckout(session);
        check.Require(opened, "checkout modal opened");
        check.Check(Uia.ById(session.MainWindow!, "Checkout_Title") != null, "checkout title visible");

        // Choose Efectivo Bs.S and add a payment covering the total.
        var combo = Uia.WaitFor(() => Uia.ById(session.MainWindow!, "Checkout_PaymentMethodCombo")?.AsComboBox(), 8000);
        check.Check(combo != null, "checkout payment method combo found");
        if (combo != null)
        {
            Uia.SelectComboByText(combo, bsName);
            Thread.Sleep(400);
        }
        var amountBox = Uia.ById(session.MainWindow!, "Checkout_AmountInput")?.AsTextBox();
        var amountText = amountBox?.Text ?? string.Empty;
        var amountValue = PosActions.ParseUiNumber(amountText);
        if (amountValue <= 0 && amountBox != null)
        {
            amountBox.Text = total.ToString("0.##", CultureInfo.InvariantCulture);
            Thread.Sleep(250);
        }
        Shot(_ctx, session, report, "1-1-checkout");
        var addPayment = Uia.WaitFor(() =>
        {
            var b = Uia.ById(session.MainWindow!, "Checkout_AddPaymentButton")?.AsButton();
            return b is { IsEnabled: true } ? b : null;
        }, 6000);
        check.Check(addPayment != null, "checkout add payment enabled");
        if (addPayment != null)
        {
            Uia.Invoke(addPayment);
            Thread.Sleep(700);
        }
        var finalize = Uia.WaitFor(() =>
        {
            var b = Uia.ById(session.MainWindow!, "Checkout_FinalizeSaleButton")?.AsButton();
            return b is { IsEnabled: true } ? b : null;
        }, 8000);
        check.Require(finalize != null, "checkout finalize button enabled");
        Uia.Invoke(finalize!);

        // Might require change distribution or show success directly.
        Thread.Sleep(1500);
        var (invoice, successRaw) = WaitForSuccessInvoice(session, 15000);
        Shot(_ctx, session, report, "1-1-after-finalize");

        if (invoice == 0)
        {
            var err = PosActions.ReadFocusedOrAnyError(session);
            check.Check(false, "sale completed and showed invoice", $"no invoice found; error='{err}'");
            return;
        }
        check.Check(invoice > 0, "success dialog shows invoice number", invoice.ToString(CultureInfo.InvariantCulture));
        DismissSuccessIfPresent(session);
        Thread.Sleep(600);

        var searchText = Uia.ById(session.MainWindow!, "Pos_SearchInput")?.AsTextBox()?.Text ?? "(missing)";
        check.Check(string.IsNullOrEmpty(searchText), "POS search field empty after confirming sale", searchText);
        Shot(_ctx, session, report, "1-1-pos-after-sale");

        // Database assertions.
        var saleRow = _ctx.Db.Scalar(
            "SELECT \"Id\" || '|' || \"TotalUSD\" || '|' || \"TotalBsS\" || '|' || COALESCE(\"AppliedRate\",0) FROM \"Sales\" WHERE \"InvoiceNumber\" = @inv",
            ("@inv", invoice))?.ToString();
        check.Check(!string.IsNullOrWhiteSpace(saleRow), "sale persisted with invoice", saleRow ?? "(null)");
        if (!string.IsNullOrWhiteSpace(saleRow))
        {
            var parts = saleRow!.Split('|');
            var saleId = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var totalUsd = decimal.Parse(parts[1], CultureInfo.InvariantCulture);
            var totalBsS = decimal.Parse(parts[2], CultureInfo.InvariantCulture);
            var expectedUsd = 1.5m * weighted.PriceUsd;
            check.Check(Math.Abs(totalUsd - expectedUsd) < 0.01m, "persisted sale TotalUSD reflects 1.5 units", $"{totalUsd} vs {expectedUsd}");
            check.Check(totalBsS > 0, "persisted sale TotalBsS > 0", totalBsS.ToString(CultureInfo.InvariantCulture));

            var itemQty = _ctx.Db.Decimal(
                "SELECT \"Quantity\" FROM \"SaleItems\" WHERE \"SaleId\" = @sale AND \"ProductId\" = @prod LIMIT 1",
                ("@sale", saleId), ("@prod", weighted.Id));
            check.Check(Math.Abs(itemQty - 1.5m) < 0.0001m, "SaleItems.Quantity persisted exactly 1.5", itemQty.ToString(CultureInfo.InvariantCulture));

            var stock = _ctx.Db.Decimal("SELECT \"StockQuantity\" FROM \"Products\" WHERE \"Id\" = @id", ("@id", weighted.Id));
            var expectedStock = stockBefore - 1.5m;
            check.Check(Math.Abs(stock - expectedStock) < 0.0001m, "product stock decremented by exactly 1.5", $"{stock} expected {expectedStock} (before {stockBefore}, seed initial {weighted.InitialStock})");

            var movement = _ctx.Db.Decimal(
                "SELECT COALESCE(SUM(\"QuantityChange\"),0) FROM \"StockMovements\" WHERE \"SaleId\" = @sale AND \"ProductId\" = @prod",
                ("@sale", saleId), ("@prod", weighted.Id));
            check.Check(Math.Abs(movement - (-1.5m)) < 0.0001m, "Kardex movement reflects -1.5", movement.ToString(CultureInfo.InvariantCulture));

            var cash = _ctx.Db.Decimal(
                "SELECT COALESCE(SUM(\"AmountLocal\"),0) FROM \"CashTransactions\" WHERE \"SaleId\" = @sale AND \"Type\" = 0 AND \"PaymentMethodId\" = @pm",
                ("@sale", saleId), ("@pm", bsId));
            check.Check(cash > 0, "cash drawer income recorded for Efectivo Bs.S", cash.ToString(CultureInfo.InvariantCulture));
            report.Data["saleId"] = saleId;
            report.Data["invoice"] = invoice;
            report.Data["totalBsS"] = totalBsS;
            report.Data["cashIncome"] = cash;
        }

        report.Data["cartQuantityRaw"] = qtyText;
        report.Data["quantityEditDebug"] = debug;
        AssertNoErrorDialogs(session, check, "after decimal sale");
    }

    private void Scenario12_CustodySaleAndReturn(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var custody = new
        {
            Id = _ctx.State.Int("products", "custody", "id"),
            Name = _ctx.State.Str("products", "custody", "name"),
            Sku = _ctx.State.Str("products", "custody", "sku"),
        };
        var customerName = _ctx.State.Str("customer", "name");
        var customerCedula = _ctx.State.Str("customer", "cedula");
        var bsName = _ctx.State.Str("paymentMethods", "bsName");
        var stockBefore = _ctx.Db.Decimal("SELECT \"StockQuantity\" FROM \"Products\" WHERE \"Id\" = @id", ("@id", custody.Id));

        session.NavigateTo("Nav_BtnPos");
        var added = PosActions.AddProductToCart(session, custody.Sku, custody.Name, 20000);
        check.Require(added, "custody product added to cart");

        // Set quantity to 2 units using the cart stepper.
        var increase = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Pos_IncreaseCartItemQuantityButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(increase != null, "cart increase quantity button enabled");
        Uia.Invoke(increase!);
        Thread.Sleep(800);

        check.Require(PosActions.OpenCheckout(session), "checkout modal opened for custody sale");

        // Registered customer is required for custody.
        var changeCustomer = Uia.WaitFor(() => Uia.ById(session.MainWindow!, "Checkout_SelectCreditCustomerButton")?.AsButton(), 5000);
        check.Require(changeCustomer != null, "checkout 'Cambiar cliente' button available");
        Uia.Invoke(changeCustomer!);
        SelectCustomerInPicker(session, customerCedula, customerName, check);
        Thread.Sleep(800);
        var checkoutText = Uia.ReadAllText(session.MainWindow!);
        check.Check(checkoutText.Contains(customerName, StringComparison.OrdinalIgnoreCase), "checkout header shows registered customer", checkoutText.Length > 400 ? checkoutText[..400] : checkoutText);

        // Pay full amount in Efectivo Bs.S first: custody becomes available only when fully paid.
        var combo = Uia.WaitFor(() => Uia.ById(session.MainWindow!, "Checkout_PaymentMethodCombo")?.AsComboBox(), 8000);
        check.Require(combo != null, "payment method combo visible");
        Uia.SelectComboByText(combo!, bsName);
        Thread.Sleep(400);
        var amountBox = Uia.ById(session.MainWindow!, "Checkout_AmountInput")?.AsTextBox();
        if (amountBox != null && PosActions.ParseUiNumber(amountBox.Text) <= 0)
        {
            var totalText = Uia.ById(session.MainWindow!, "Checkout_TotalLocal")?.Name ?? "0";
            amountBox.Text = PosActions.ParseUiNumber(totalText).ToString("0.##", CultureInfo.InvariantCulture);
            Thread.Sleep(300);
        }
        var addPayment = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_AddPaymentButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(addPayment != null, "add payment enabled for custody sale");
        Uia.Invoke(addPayment!);
        Thread.Sleep(1200);

        // Now the custody checkbox is enabled (fully paid + registered customer).
        AutomationElement? custodyCheckBox = null;
        foreach (var cb in Uia.RetryUia(() => session.MainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.CheckBox))) ?? Array.Empty<AutomationElement>())
        {
            var blob = (cb.Name ?? string.Empty) + " " + Uia.ReadAllText(cb);
            if (blob.Contains("Custodia", StringComparison.OrdinalIgnoreCase)) { custodyCheckBox = cb; break; }
        }
        if (custodyCheckBox == null)
        {
            var checkBoxes = Uia.RetryUia(() => session.MainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.CheckBox))) ?? Array.Empty<AutomationElement>();
            custodyCheckBox = checkBoxes.FirstOrDefault(cb => cb.IsEnabled);
        }
        check.Require(custodyCheckBox != null, "custody checkbox found in checkout");
        check.Check(custodyCheckBox!.IsEnabled, "custody checkbox enabled after full payment and registered customer");
        try
        {
            if (custodyCheckBox.Patterns.Toggle.IsSupported)
            {
                var state = custodyCheckBox.Patterns.Toggle.Pattern.ToggleState.ValueOrDefault;
                if (state != FlaUI.Core.Definitions.ToggleState.On) custodyCheckBox.Patterns.Toggle.Pattern.Toggle();
            }
            else
            {
                Uia.ClickCenter(custodyCheckBox);
            }
        }
        catch { Uia.ClickCenter(custodyCheckBox); }
        Thread.Sleep(900);
        var checkedState = false;
        try { checkedState = custodyCheckBox.Patterns.Toggle.Pattern.ToggleState.ValueOrDefault == FlaUI.Core.Definitions.ToggleState.On; } catch { checkedState = true; }
        check.Check(checkedState, "custody checkbox marked pending pickup");
        Shot(_ctx, session, report, "1-2-checkout-custody");

        var finalize = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_FinalizeSaleButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 8000);
        if (finalize == null)
        {
            var footer = Uia.ReadAllText(session.MainWindow!);
            check.Require(false, "finalize enabled for custody sale", footer.Length > 500 ? footer[^500..] : footer);
        }
        Uia.Invoke(finalize!);
        var (invoice, _) = WaitForSuccessInvoice(session, 18000);
        Shot(_ctx, session, report, "1-2-custody-sale-success");
        if (invoice == 0)
        {
            var err = PosActions.ReadFocusedOrAnyError(session);
            check.Check(false, "custody sale completed", $"no invoice; error={err}; texts={Uia.ReadAllText(session.MainWindow!)}");
            return;
        }
        check.Check(invoice > 0, "custody sale completed with invoice", invoice.ToString(CultureInfo.InvariantCulture));
        DismissSimpleDialogs(session, "Continuar");
        Thread.Sleep(700);

        var saleId = _ctx.Db.Int("SELECT \"Id\" FROM \"Sales\" WHERE \"InvoiceNumber\" = @inv", ("@inv", invoice));
        var stockAfterSale = _ctx.Db.Decimal("SELECT \"StockQuantity\" FROM \"Products\" WHERE \"Id\" = @id", ("@id", custody.Id));
        check.Check(Math.Abs((stockBefore - stockAfterSale) - 2m) < 0.0001m, "custody sale deducts stock by 2 units", $"before={stockBefore} after={stockAfterSale}");
        var deliveryStatus = _ctx.Db.Int("SELECT \"DeliveryStatus\" FROM \"Sales\" WHERE \"Id\" = @id", ("@id", saleId));
        report.Data["custodySaleId"] = saleId;
        report.Data["invoice"] = invoice;
        report.Data["deliveryStatusAfterSale"] = deliveryStatus;
        report.Data["stockBefore"] = stockBefore;
        report.Data["stockAfterSale"] = stockAfterSale;

        // Open return flow from Sales History for this invoice.
        session.NavigateTo("Nav_BtnSalesHistory");
        var historySearch = Uia.WaitById(session.MainWindow!, "SalesHistory_SearchInput", 8000)?.AsTextBox()
            ?? throw new InvalidOperationException("SalesHistory search input missing");
        var paddedInvoice = invoice.ToString("D6", CultureInfo.InvariantCulture);
        Uia.SetText(historySearch, paddedInvoice);
        Uia.WaitUntil(() =>
        {
            var summary = Uia.ById(session.MainWindow!, "SalesHistory_PageSummary")?.Name ?? string.Empty;
            return summary.Contains("1 ventas", StringComparison.OrdinalIgnoreCase) || summary.Contains("1 venta", StringComparison.OrdinalIgnoreCase);
        }, 6000);
        Thread.Sleep(600);
        Shot(_ctx, session, report, "1-2-history-search");

        // Select the row: click its invoice text (or first row inside the grid).
        var invoiceText = Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            var grid = Uia.ById(session.MainWindow!, "SalesHistory_DataGrid");
            return grid?.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .FirstOrDefault(t => (t.Name ?? string.Empty).Contains(paddedInvoice, StringComparison.OrdinalIgnoreCase));
        }), 3000);
        var selected = false;
        if (invoiceText != null)
        {
            var rect = invoiceText.BoundingRectangle;
            if (!rect.IsEmpty)
            {
                FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
                selected = true;
            }
        }
        if (!selected)
        {
            var grid = Uia.ById(session.MainWindow!, "SalesHistory_DataGrid");
            if (grid != null)
            {
                var rect = grid.BoundingRectangle;
                if (!rect.IsEmpty)
                {
                    FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Left + 120, rect.Top + 60));
                    selected = true;
                }
            }
        }
        check.Check(selected, "history row selected for return");
        Thread.Sleep(900);
        var returnButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "SalesHistory_ReturnButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 4000);
        if (returnButton == null)
        {
            // Click the row's "Ver" action column (right edge of the single filtered row).
            var grid = Uia.ById(session.MainWindow!, "SalesHistory_DataGrid");
            if (grid != null)
            {
                var rect = grid.BoundingRectangle;
                if (!rect.IsEmpty)
                {
                    FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Right - 45, rect.Top + 60));
                    Thread.Sleep(1000);
                }
            }
            var windowRect = session.MainWindow!.BoundingRectangle;
            report.Data["historyGridRect"] = grid?.BoundingRectangle.ToString();
            report.Data["windowRect"] = windowRect.ToString();
            Shot(_ctx, session, report, "1-2-history-detail-attempt");
            returnButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "SalesHistory_ReturnButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 4000);
        }
        if (returnButton == null)
        {
            check.Check(false, "SalesHistory return button enabled for selected custody sale", Uia.ReadAllText(session.MainWindow!)[..Math.Min(300, Uia.ReadAllText(session.MainWindow!).Length)]);
            return;
        }
        Uia.Invoke(returnButton);

        var returnWindow = FindTopWindowWith(session, "RegisterReturn_FillAllMaxButton", 10000);
        check.Require(returnWindow != null, "return dialog opened from Sales History");
        Thread.Sleep(1100);
        Shot(_ctx, session, report, "1-2-return-dialog-initial");
        var returnInitialText = Uia.ReadAllText(returnWindow!);
        report.Data["returnDialogInitialText"] = returnInitialText;
        check.Check(returnInitialText.Contains(custody.Name, StringComparison.OrdinalIgnoreCase), "return dialog lists custody product");
        check.Check(returnInitialText.Contains("Custodia", StringComparison.OrdinalIgnoreCase), "return dialog shows custody row/origin");

        var fillMax = Uia.WaitFor(() => { var b = Uia.ById(returnWindow!, "RegisterReturn_FillAllMaxButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(fillMax != null, "return dialog FillAllMax button enabled");
        Uia.Invoke(fillMax!);
        Thread.Sleep(900);
        var totalReturned = Uia.ById(returnWindow!, "RegisterReturn_TotalReturned")?.Name ?? string.Empty;
        report.Data["returnTotalReturned"] = totalReturned;
        check.Check(PosActions.ParseUiNumber(totalReturned) > 0, "return dialog total returned populated after FillAllMax", totalReturned);
        Shot(_ctx, session, report, "1-2-return-dialog-filled");

        var confirmReturn = Uia.WaitFor(() => { var b = Uia.ById(returnWindow!, "RegisterReturn_ConfirmButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        if (confirmReturn == null)
        {
            var text = Uia.ReadAllText(returnWindow!);
            report.Data["returnDialogBlockedText"] = text;
            check.Check(false, "return confirm button enabled", text.Length > 500 ? text[^500..] : text);
            return;
        }
        Uia.Invoke(confirmReturn);
        Thread.Sleep(1500);
        var closed = Uia.WaitUntil(() => FindTopWindowWith(session, "RegisterReturn_FillAllMaxButton", 200) == null, 12000);
        if (!closed)
        {
            var text = Uia.ReadAllText(returnWindow!);
            report.Data["returnDialogAfterConfirm"] = text;
            Shot(_ctx, session, report, "1-2-return-dialog-after-confirm");
            check.Check(false, "return dialog closed after confirm", text.Length > 500 ? text[^500..] : text);
            return;
        }
        check.Check(true, "return dialog closed after confirm");
        DismissSimpleDialogs(session, "Aceptar");
        Thread.Sleep(900);

        var returnRow = _ctx.Db.Scalar(
            "SELECT \"Id\" || '|' || COALESCE(\"ReturnNumber\",'') || '|' || \"TotalReturnedBsS\" FROM \"SalesReturns\" WHERE \"OriginalOrderId\" = @sale ORDER BY \"Id\" DESC LIMIT 1",
            ("@sale", saleId))?.ToString();
        check.Check(!string.IsNullOrWhiteSpace(returnRow), "SalesReturns row persisted", returnRow ?? "(null)");
        if (!string.IsNullOrWhiteSpace(returnRow))
        {
            var parts = returnRow!.Split('|');
            var returnId = int.Parse(parts[0], CultureInfo.InvariantCulture);
            report.Data["returnId"] = returnId;
            report.Data["returnNumber"] = parts[1];
            var custodyQty = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"CustodyReleasedQty\"),0) FROM \"SalesReturnItems\" WHERE \"SalesReturnId\" = @rid", ("@rid", returnId));
            check.Check(Math.Abs(custodyQty - 2m) < 0.0001m, "SalesReturnItems.CustodyReleasedQty = 2", custodyQty.ToString(CultureInfo.InvariantCulture));
        }

        var stockAfterReturn = _ctx.Db.Decimal("SELECT \"StockQuantity\" FROM \"Products\" WHERE \"Id\" = @id", ("@id", custody.Id));
        check.Check(Math.Abs((stockAfterReturn - stockAfterSale) - 2m) < 0.0001m, "custody return restores sellable stock by +2", $"before={stockAfterSale} after={stockAfterReturn}");
        var movementObj = _ctx.Db.Scalar(
            "SELECT \"QuantityChange\" FROM \"StockMovements\" WHERE \"ProductId\" = @prod AND \"SalesReturnId\" IS NOT NULL ORDER BY \"Id\" DESC LIMIT 1",
            ("@prod", custody.Id));
        decimal? movement = movementObj == null ? null : Convert.ToDecimal(movementObj, CultureInfo.InvariantCulture);
        report.Data["stockAfterReturn"] = stockAfterReturn;
        report.Data["returnStockMovement"] = movement;
        check.Check(movement.HasValue && Math.Abs(movement.Value - 2m) < 0.0001m, "Kardex return movement is exactly +2 (not 0)", movement?.ToString(CultureInfo.InvariantCulture) ?? "(none)");
        AssertNoErrorDialogs(session, check, "custody return");
    }

    private void Scenario13_CashAdvance(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var bsId = _ctx.State.Int("paymentMethods", "bsId");
        var bsName = _ctx.State.Str("paymentMethods", "bsName");
        var pagoId = _ctx.State.Int("paymentMethods", "pagoMovilId");
        var pagoName = _ctx.State.Str("paymentMethods", "pagoMovilName");
        const decimal advanceAmount = 50m;
        const string reference = "12345678";

        session.NavigateTo("Nav_BtnCashDrawer");
        Thread.Sleep(1200);
        Shot(_ctx, session, report, "1-3-cashdrawer-before-advance");

        // Locate the ADELANTO EFECTIVO button by its visible text.
        Button? advanceButton = null;
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && advanceButton == null)
        {
            advanceButton = Uia.RetryUia(() => session.MainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .Select(b => b.AsButton())
                .FirstOrDefault(b => b.IsEnabled && !b.Properties.IsOffscreen.ValueOrDefault
                    && ((b.Name ?? string.Empty).Contains("ADELANTO EFECTIVO", StringComparison.OrdinalIgnoreCase)
                        || Uia.ReadAllText(b).Contains("ADELANTO EFECTIVO", StringComparison.OrdinalIgnoreCase))));
            if (advanceButton == null) Thread.Sleep(300);
        }
        check.Require(advanceButton != null, "ADELANTO EFECTIVO button available in Cash Drawer");
        Uia.Invoke(advanceButton!);

        var dialog = FindTopWindowWith(session, "CashAdvance_ReferenceInput", 10000)
            ?? Uia.WaitFor(() => Uia.RetryUia(() =>
            {
                foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
                {
                    if ((top.Name ?? string.Empty).Contains("Adelanto", StringComparison.OrdinalIgnoreCase)) return top.AsWindow();
                }
                return null;
            }), 4000);
        check.Require(dialog != null, "cash advance dialog opened");
        Thread.Sleep(900);
        Shot(_ctx, session, report, "1-3-advance-dialog-initial");

        // 1) Physical method that dispenses cash: Efectivo Bs.S (not Caja 2).
        var physicalCombo = FindCombo(session, dialog!, 0);
        check.Require(physicalCombo != null, "physical cash method combo found");
        var physicalSelected = SelectComboItemMatching(session, physicalCombo!, n => n.Contains("Efectivo Bs.S", StringComparison.OrdinalIgnoreCase) && !n.Contains("Caja 2", StringComparison.OrdinalIgnoreCase), out var physicalItemText);
        check.Check(physicalSelected, "selected physical method Efectivo Bs.S", physicalItemText);

        // 2) Amount input (first Edit not being the reference box).
        dialog = FindTopWindowWith(session, "CashAdvance_ReferenceInput", 5000) ?? dialog!;
        var amountEdit = Uia.WaitFor(() =>
        {
            var found = Uia.RetryUia(() => dialog!.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit))) ?? Array.Empty<AutomationElement>();
            var candidate = found.Select(e => e.AsTextBox()).FirstOrDefault(t => (t.Properties.AutomationId.ValueOrDefault ?? string.Empty) != "CashAdvance_ReferenceInput");
            return candidate;
        }, 4000, 200);
        if (amountEdit == null)
        {
            var all = Uia.RetryUia(() => dialog!.FindAllDescendants()
                .Where(e => !string.IsNullOrWhiteSpace(e.Properties.AutomationId.ValueOrDefault) || e.ControlType == ControlType.Edit)
                .Select(e => $"{e.ControlType}/{e.Properties.AutomationId.ValueOrDefault}/{e.Name}")
                .Take(40)) ?? Array.Empty<string>();
            check.Require(false, "cash advance amount input found", string.Join(" ; ", all));
        }
        Uia.SetText(amountEdit!, advanceAmount.ToString("0.##", CultureInfo.InvariantCulture));
        Thread.Sleep(300);

        // 3) Electronic receiving method: Pago Movil.
        dialog = FindTopWindowWith(session, "CashAdvance_ReferenceInput", 3000) ?? dialog!;
        var electronicCombo = FindCombo(session, dialog!, 1, "Pago Móvil") ?? FindCombo(session, dialog!, 1);
        check.Require(electronicCombo != null, "electronic payment method combo found");
        var electronicSelected = SelectComboItemMatching(session, electronicCombo!, n => n.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase), out var electronicItemText);
        check.Check(electronicSelected, "selected electronic method Pago Móvil", string.IsNullOrEmpty(electronicItemText) ? Uia.SelectedComboText(electronicCombo!) : electronicItemText);
        Thread.Sleep(500);

        var referenceBox = Uia.ById(dialog!, "CashAdvance_ReferenceInput")?.AsTextBox();
        check.Require(referenceBox != null, "cash advance reference input found");
        Uia.SetText(referenceBox!, reference);
        Thread.Sleep(600);
        Shot(_ctx, session, report, "1-3-advance-dialog-filled");

        var confirm = Uia.WaitFor(() => { var b = Uia.FindButtonByText(dialog!, "Confirmar adelanto", 1000)?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        if (confirm == null)
        {
            var text = Uia.ReadAllText(dialog!);
            report.Data["advanceDialogBlocked"] = text;
            check.Check(false, "Confirmar adelanto enabled", text.Length > 400 ? text[^400..] : text);
            return;
        }
        Uia.Invoke(confirm);

        var closed = Uia.WaitUntil(() => FindTopWindowWith(session, "CashAdvance_ReferenceInput", 200) == null, 12000);
        check.Check(closed, "cash advance dialog closed without blocking 400/409");
        Thread.Sleep(1200);
        var successTexts = string.Join(" | ", session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId))
            .Select(t => Uia.ReadAllText(t)).Where(t => !string.IsNullOrWhiteSpace(t)));
        Shot(_ctx, session, report, "1-3-advance-after-confirm");
        report.Data["afterAdvanceTextSample"] = successTexts.Length > 600 ? successTexts[..600] : successTexts;
        DismissSimpleDialogs(session, "Aceptar");
        Thread.Sleep(700);

        // DB verification: expense transaction attributed to physical Efectivo Bs.S, never Pago Movil.
        var txRow = _ctx.Db.Scalar(
            "SELECT \"Id\" || '|' || \"PaymentMethodId\" || '|' || \"AmountLocal\" || '|' || COALESCE(\"ReferenceNumber\",'') || '|' || \"Source\" || '|' || \"Type\" " +
            "FROM \"CashTransactions\" WHERE \"Source\" = 2 AND \"Type\" = 1 ORDER BY \"Id\" DESC LIMIT 1")?.ToString();
        check.Check(!string.IsNullOrWhiteSpace(txRow), "cash advance CashTransaction persisted", txRow ?? "(null)");
        if (!string.IsNullOrWhiteSpace(txRow))
        {
            var parts = txRow!.Split('|');
            var txId = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var pmId = int.Parse(parts[1], CultureInfo.InvariantCulture);
            var amount = decimal.Parse(parts[2], CultureInfo.InvariantCulture);
            var refNo = parts[3];
            var source = int.Parse(parts[4], CultureInfo.InvariantCulture);
            var type = int.Parse(parts[5], CultureInfo.InvariantCulture);
            check.Check(pmId == bsId, "cash advance expense imputed to physical Efectivo Bs.S", $"paymentMethodId={pmId} expected={bsId} pagoMovilId={pagoId}");
            check.Check(pmId != pagoId, "cash advance expense NOT imputed to Pago Móvil", $"paymentMethodId={pmId}");
            check.Check(Math.Abs(amount - advanceAmount) < 0.01m, "cash advance expense amount is 50 Bs.S", amount.ToString(CultureInfo.InvariantCulture));
            check.Check(type == 1, "cash advance recorded as Expense", $"type={type}");
            check.Check(source == 2, "cash advance source is CashAdvance", $"source={source}");
            report.Data["cashAdvanceTransactionId"] = txId;
            report.Data["cashAdvanceReference"] = refNo;
        }

        var idemRow = _ctx.Db.Scalar(
            "SELECT \"Key\" || '|' || \"RequestPath\" || '|' || \"StatusCode\" FROM \"IdempotentRequests\" WHERE \"RequestPath\" LIKE '%cash-advance%' ORDER BY \"Id\" DESC LIMIT 1")?.ToString();
        report.Data["idempotencyRow"] = idemRow;
        check.Check(!string.IsNullOrWhiteSpace(idemRow) && idemRow!.Split('|')[0].Length >= 8, "cash advance request sent and persisted Idempotency-Key", idemRow ?? "(no idempotency row)");
        AssertNoErrorDialogs(session, check, "cash advance");
    }

    private void Scenario14_ReturnsAndDebtGuard(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var one = new
        {
            Id = _ctx.State.Int("products", "one", "id"),
            Name = _ctx.State.Str("products", "one", "name"),
            Sku = _ctx.State.Str("products", "one", "sku"),
        };
        var bsName = _ctx.State.Str("paymentMethods", "bsName");
        var pagoId = _ctx.State.Int("paymentMethods", "pagoMovilId");
        var pagoName = _ctx.State.Str("paymentMethods", "pagoMovilName");

        // 1) Create a fully paid sale via the real WPF cashier UI.
        var invoice = CreateCashSaleViaUi(session, check, report, one.Sku, one.Name, bsName, "1-4-paid-sale");
        var saleId = _ctx.Db.Int("SELECT \"Id\" FROM \"Sales\" WHERE \"InvoiceNumber\" = @inv", ("@inv", invoice));
        report.Data["paidSaleId"] = saleId;
        report.Data["paidSaleInvoice"] = invoice;

        // 2) Return via Pago Movil: reference is required; with reference it completes.
        var returnWindow = OpenReturnDialogForInvoice(session, invoice, check, report, "1-4-refund");
        if (returnWindow == null) return;
        Shot(_ctx, session, report, "1-4-return-dialog-initial");
        var fillMax = Uia.WaitFor(() => { var b = Uia.ById(returnWindow, "RegisterReturn_FillAllMaxButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(fillMax != null, "return FillAllMax enabled for paid sale");
        Uia.Invoke(fillMax!);
        Thread.Sleep(700);

        var resolutionCombo = Uia.WaitFor(() => Uia.ById(returnWindow, "RegisterReturn_ResolutionCombo")?.AsComboBox(), 5000);
        check.Require(resolutionCombo != null, "return resolution combo found");
        var resolutionSelected = SelectComboItemMatching(session, resolutionCombo!, n => n.Contains("dinero", StringComparison.OrdinalIgnoreCase), out var resolutionItem);
        check.Check(resolutionSelected, "selected 'Devolución de dinero' resolution", resolutionItem);
        Thread.Sleep(900);

        var payoutCombo = Uia.WaitFor(() => Uia.ById(returnWindow, "RefundPayoutMethodCombo")?.AsComboBox(), 5000);
        check.Require(payoutCombo != null, "refund payout method combo found");
        var payoutSelected = SelectComboItemMatching(session, payoutCombo!, n => n.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase), out var payoutItem);
        check.Check(payoutSelected, "selected Pago Móvil as refund payout method", payoutItem);
        Thread.Sleep(700);

        // Leave reference blank: validation must demand a reference and block confirm.
        var refBox = Uia.ById(returnWindow, "RefundReferenceNumberTextBox")?.AsTextBox();
        check.Require(refBox != null, "refund reference input visible for Pago Móvil");
        var dialogTextNoRef = Uia.ReadAllText(returnWindow);
        Shot(_ctx, session, report, "1-4-return-no-reference");
        var confirmNoRef = Uia.ById(returnWindow, "RegisterReturn_ConfirmButton")?.AsButton();
        check.Check(dialogTextNoRef.Contains("referencia", StringComparison.OrdinalIgnoreCase), "Pago Móvil return without reference shows reference requirement", dialogTextNoRef.Length > 500 ? dialogTextNoRef[^500..] : dialogTextNoRef);
        check.Check(dialogTextNoRef.Contains("requiere", StringComparison.OrdinalIgnoreCase), "reference requirement message is explicit", dialogTextNoRef.Length > 500 ? dialogTextNoRef[^500..] : dialogTextNoRef);
        check.Check(confirmNoRef != null && !confirmNoRef.IsEnabled, "confirm disabled while reference missing");
        var returnsBefore = _ctx.Db.Int("SELECT COUNT(*) FROM \"SalesReturns\" WHERE \"OriginalOrderId\" = @s", ("@s", saleId));
        check.Check(returnsBefore == 0, "no return persisted while reference missing", returnsBefore.ToString(CultureInfo.InvariantCulture));

        // Now provide reference and complete.
        Uia.SetText(refBox!, "654321");
        Thread.Sleep(1500);
        var confirmWithRef = Uia.WaitFor(() => { var b = Uia.ById(returnWindow, "RegisterReturn_ConfirmButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 6000);
        if (confirmWithRef == null)
        {
            var t = Uia.ReadAllText(returnWindow);
            report.Data["returnWithRefBlockedText"] = t;
            check.Check(false, "confirm enabled after entering Pago Móvil reference", t.Length > 500 ? t[^500..] : t);
            return;
        }
        Shot(_ctx, session, report, "1-4-return-with-reference");
        Uia.Invoke(confirmWithRef);
        var closed = Uia.WaitUntil(() => FindTopWindowWith(session, "RegisterReturn_FillAllMaxButton", 200) == null, 12000);
        if (!closed)
        {
            var t = Uia.ReadAllText(returnWindow);
            report.Data["returnAfterConfirm"] = t;
            check.Check(false, "Pago Móvil return completed and dialog closed", t.Length > 500 ? t[^500..] : t);
            return;
        }
        check.Check(true, "Pago Móvil return completed with reference");
        Thread.Sleep(900);
        DismissSimpleDialogs(session, "Aceptar");
        CloseExtraTopWindows(session);
        Thread.Sleep(900);
        CloseExtraTopWindows(session);

        var returnRow = _ctx.Db.Scalar(
            "SELECT \"Id\" || '|' || \"ResolutionType\" || '|' || COALESCE(\"RefundPayoutMethodId\",0) || '|' || COALESCE(\"RefundReferenceNumber\",'') || '|' || \"RefundedLocal\" || '|' || \"RefundedUsd\" " +
            "FROM \"SalesReturns\" WHERE \"OriginalOrderId\" = @s ORDER BY \"Id\" DESC LIMIT 1", ("@s", saleId))?.ToString();
        check.Check(!string.IsNullOrWhiteSpace(returnRow), "SalesReturns persisted for Pago Móvil refund", returnRow ?? "(null)");
        if (!string.IsNullOrWhiteSpace(returnRow))
        {
            var p = returnRow!.Split('|');
            var returnId = int.Parse(p[0], CultureInfo.InvariantCulture);
            check.Check(int.Parse(p[1], CultureInfo.InvariantCulture) == 3, "return ResolutionType is CxCDebtReductionWithCashRefund (3)", p[1]);
            check.Check(int.Parse(p[2], CultureInfo.InvariantCulture) == pagoId, "RefundPayoutMethodId is Pago Móvil", p[2]);
            check.Check(p[3] == "654321", "RefundReferenceNumber persisted", p[3]);
            check.Check(decimal.Parse(p[4], CultureInfo.InvariantCulture) > 0, "RefundedLocal > 0", p[4]);
            report.Data["refundReturnId"] = returnId;
            report.Data["refundReturnNumber"] = _ctx.Db.String("SELECT COALESCE(\"ReturnNumber\",'') FROM \"SalesReturns\" WHERE \"Id\" = @id", ("@id", returnId));
        }

        // 3) Credit sale with OpenDebtUsd > 0: cash refund is blocked.
        var creditSaleId = _ctx.State.Int("priorCreditSale", "id");
        var creditInvoice = _ctx.State.Int("priorCreditSale", "invoiceNumber");
        var openDebt = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"BalanceUSD\"),0) FROM \"Receivables\" WHERE \"CustomerId\" = @c AND \"BalanceUSD\" > 0", ("@c", _ctx.State.Int("customer", "id")));
        check.Check(openDebt > 0, "credit sale still has OpenDebtUsd > 0", openDebt.ToString(CultureInfo.InvariantCulture));

        var creditReturnWindow = OpenReturnDialogForInvoice(session, creditInvoice, check, report, "1-4-debt-guard");
        if (creditReturnWindow == null) return;
        Shot(_ctx, session, report, "1-4-debt-return-dialog");
        var creditDialogText = Uia.ReadAllText(creditReturnWindow);
        report.Data["creditReturnDialogText"] = creditDialogText.Length > 1200 ? creditDialogText[..1200] : creditDialogText;
        check.Check(creditDialogText.Contains("deuda pendiente", StringComparison.OrdinalIgnoreCase), "credit sale dialog shows open-debt note", creditDialogText.Length > 500 ? creditDialogText[..500] : creditDialogText);

        var creditResolutionCombo = Uia.WaitFor(() => Uia.ById(creditReturnWindow, "RegisterReturn_ResolutionCombo")?.AsComboBox(), 2500);
        var creditResolutionItems = creditResolutionCombo == null ? new List<string>() : GetComboItemNames(creditResolutionCombo);
        report.Data["creditResolutionOptions"] = creditResolutionItems;
        check.Check(creditResolutionCombo == null || !creditResolutionItems.Any(n => n.Contains("dinero", StringComparison.OrdinalIgnoreCase)), "cash refund resolution is NOT offered while open debt exists", creditResolutionItems.Count == 0 ? "(resolution picker hidden/not offered)" : string.Join(" / ", creditResolutionItems));

        // Server-side attempts: preview reports no cash refund eligibility; executing a cash-refund resolution must be rejected.
        var creditItemId = _ctx.Db.Int("SELECT \"Id\" FROM \"SaleItems\" WHERE \"SaleId\" = @s ORDER BY \"Id\" LIMIT 1", ("@s", creditSaleId));
        using var previewApi = new HttpApi(_ctx.ApiBase);
        previewApi.Login("admin", _ctx.AdminPassword);
        var previewAttempt = previewApi.PostJson(
            $"/api/sales-returns/sales/{creditSaleId}/preview",
            new
            {
                ResolutionType = 3,
                RefundPayoutMethodId = _ctx.State.Int("paymentMethods", "bsId"),
                RefundReferenceNumber = "654321",
                Items = new[] { new { OriginalOrderItemId = creditItemId, GoodConditionQty = 1m, DamagedMermaQty = 0m, CustodyReleasedQty = 0m } },
            },
            allowStatuses: new[] { 200 });
        report.Data["cashRefundPreview"] = previewAttempt.Text.Length > 500 ? previewAttempt.Text[..500] : previewAttempt.Text;
        check.Check(!previewAttempt.Text.Contains("\"canRefundMoney\":true", StringComparison.OrdinalIgnoreCase), "preview reports canRefundMoney=false with open debt", previewAttempt.Text);
        check.Check(previewAttempt.Text.Contains("\"eligibleCashRefundUsd\":0", StringComparison.OrdinalIgnoreCase), "preview reports eligibleCashRefundUsd=0 with open debt", previewAttempt.Text);

        var returnsBeforeDebtAttempt = _ctx.Db.Int("SELECT COUNT(*) FROM \"SalesReturns\" WHERE \"OriginalOrderId\" = @s", ("@s", creditSaleId));
        var executeAttempt = previewApi.PostJson(
            $"/api/sales-returns/sales/{creditSaleId}",
            new
            {
                ResolutionType = 3,
                ReasonCategory = 0,
                Notes = "Pilot E2E open-debt cash refund attempt",
                RefundPayoutMethodId = _ctx.State.Int("paymentMethods", "bsId"),
                RefundReferenceNumber = "654321",
                IdempotencyKey = Guid.NewGuid().ToString("N"),
                Items = new[] { new { OriginalOrderItemId = creditItemId, GoodConditionQty = 1m, DamagedMermaQty = 0m, CustodyReleasedQty = 0m } },
            },
            idempotencyKey: Guid.NewGuid().ToString("N"),
            allowStatuses: new[] { 200, 400, 409, 422 });
        var executeText = executeAttempt.Text ?? string.Empty;
        report.Data["cashRefundAttemptStatus"] = executeAttempt.Status;
        report.Data["cashRefundAttemptBody"] = executeText.Length > 600 ? executeText[..600] : executeText;
        check.Check(executeAttempt.Status >= 400, "server rejects executing cash refund on credit sale with open debt", $"HTTP {executeAttempt.Status}: {executeText}");
        check.Check(executeText.Contains("deuda", StringComparison.OrdinalIgnoreCase) || executeText.Contains("reembolso", StringComparison.OrdinalIgnoreCase), "server rejection explains open-debt cash refund block", executeText);
        var returnsAfterDebtAttempt = _ctx.Db.Int("SELECT COUNT(*) FROM \"SalesReturns\" WHERE \"OriginalOrderId\" = @s", ("@s", creditSaleId));
        check.Check(returnsAfterDebtAttempt == returnsBeforeDebtAttempt, "no cash refund return persisted for open-debt credit sale", $"{returnsBeforeDebtAttempt}->{returnsAfterDebtAttempt}");

        var cancel = Uia.ById(creditReturnWindow, "RegisterReturn_CancelButton")?.AsButton();
        if (cancel != null) Uia.Invoke(cancel);
        Thread.Sleep(600);
        DismissSimpleDialogs(session, "Aceptar");
        AssertNoErrorDialogs(session, check, "returns and debt guard");
    }

    private decimal GetMethodPhysicalBalance(int sessionId, int paymentMethodId)
    {
        var openingObj = _ctx.Db.Scalar(
            "SELECT COALESCE(\"OpeningAmount\",0) FROM \"CashDrawerSessionMethodBalances\" WHERE \"CashDrawerSessionId\" = @s AND \"PaymentMethodId\" = @m",
            ("@s", sessionId), ("@m", paymentMethodId));
        decimal opening = openingObj == null ? 0m : Convert.ToDecimal(openingObj, CultureInfo.InvariantCulture);
        var deltaObj = _ctx.Db.Scalar(
            "SELECT COALESCE(SUM(CASE WHEN \"Type\" = 0 THEN \"AmountLocal\" ELSE -\"AmountLocal\" END),0) FROM \"CashTransactions\" WHERE \"SessionId\" = @s AND \"PaymentMethodId\" = @m AND \"IsPhysicalCash\" = true",
            ("@s", sessionId), ("@m", paymentMethodId));
        decimal delta = deltaObj == null ? 0m : Convert.ToDecimal(deltaObj, CultureInfo.InvariantCulture);
        return opening + delta;
    }

    private void UpdatePaymentMethodOrder(HttpApi api, int methodId, int displayOrder)
    {
        var list = api.GetJson("/api/PaymentMethods").Data;
        JsonElement? target = null;
        foreach (var m in list.EnumerateArray())
        {
            if (m.GetInt("id") == methodId) { target = m; break; }
        }
        if (target == null) throw new InvalidOperationException($"Payment method {methodId} not found via API");
        var t = target.Value;
        var body = new Dictionary<string, object?>
        {
            ["Id"] = methodId,
            ["Name"] = t.GetString("name") ?? string.Empty,
            ["RequiresReference"] = (t.GetString("requiresReference") ?? "false").Equals("true", StringComparison.OrdinalIgnoreCase),
            ["IsCash"] = (t.GetString("isCash") ?? "false").Equals("true", StringComparison.OrdinalIgnoreCase),
            ["AllowsRefundPayout"] = (t.GetString("allowsRefundPayout") ?? "false").Equals("true", StringComparison.OrdinalIgnoreCase),
            ["DisplayOrder"] = displayOrder,
            ["IsActive"] = true,
        };
        api.PutJson($"/api/PaymentMethods/{methodId}", body);
    }

    private void Scenario15_ManualExpenseZeroMethod(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var bsId = _ctx.State.Int("paymentMethods", "bsId");
        var caja2Id = _ctx.State.Int("paymentMethods", "caja2Id");
        var sessionId = _ctx.State.Int("cashSession", "id");
        var originalOrders = new Dictionary<int, int>
        {
            [bsId] = _ctx.Db.Int("SELECT \"DisplayOrder\" FROM \"PaymentMethods\" WHERE \"Id\" = @id", ("@id", bsId)),
            [caja2Id] = _ctx.Db.Int("SELECT \"DisplayOrder\" FROM \"PaymentMethods\" WHERE \"Id\" = @id", ("@id", caja2Id)),
        };
        report.Data["originalDisplayOrders"] = originalOrders;
        using var orderApi = new HttpApi(_ctx.ApiBase);
        orderApi.Login("admin", _ctx.AdminPassword);

        try
        {
            // Target Caja 2 as the default physical method for the manual Cash Out dialog (via official API so caches invalidate).
            UpdatePaymentMethodOrder(orderApi, bsId, 2);
            UpdatePaymentMethodOrder(orderApi, caja2Id, 1);
            session.Relaunch("admin", _ctx.AdminPassword);
            Thread.Sleep(600);

            var bsBalance = GetMethodPhysicalBalance(sessionId, bsId);
            var caja2Balance = GetMethodPhysicalBalance(sessionId, caja2Id);
            report.Data["bsBalanceBefore"] = bsBalance;
            report.Data["caja2BalanceBefore"] = caja2Balance;
            check.Check(bsBalance >= 10m, "Efectivo Bs.S has enough balance (aggregate Bs.S would cover 10)", bsBalance.ToString(CultureInfo.InvariantCulture));
            check.Check(Math.Abs(caja2Balance) < 0.0001m, "Efectivo Bs.S Caja 2 physical balance is 0", caja2Balance.ToString(CultureInfo.InvariantCulture));

            var txCountBefore = _ctx.Db.Int("SELECT COUNT(*) FROM \"CashTransactions\" WHERE \"Type\" = 1 AND \"Source\" = 6");

            session.NavigateTo("Nav_BtnCashDrawer");
            Thread.Sleep(1200);
            var cashOutButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "CashDrawer_CashOutButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 8000);
            check.Require(cashOutButton != null, "Cash Out button enabled for admin in active session");
            Uia.Invoke(cashOutButton!);
            var amountInput = Uia.WaitById(session.MainWindow!, "CashTransaction_AmountInput", 8000)?.AsTextBox();
            check.Require(amountInput != null, "Cash Out transaction dialog appeared");
            var reasonInput = Uia.WaitById(session.MainWindow!, "CashTransaction_ReasonInput", 5000)?.AsTextBox();
            check.Require(reasonInput != null, "Cash Out reason input present");
            Uia.SetText(amountInput!, "10");
            Uia.SetText(reasonInput!, "Pilot egreso Caja 2");
            Thread.Sleep(400);
            Shot(_ctx, session, report, "1-5-cashout-dialog");
            var confirmButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "CashTransaction_ConfirmButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
            check.Require(confirmButton != null, "Cash Out confirm enabled");
            Uia.Invoke(confirmButton!);

            // Wait for the rejection dialog and collect its text.
            var errorWindow = Uia.WaitFor(() => Uia.RetryUia(() =>
            {
                foreach (var top in session.Automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(session.ProcessId)))
                {
                    var id = top.Properties.AutomationId.ValueOrDefault ?? string.Empty;
                    if (id.Contains("CustomDialogWindow_Error", StringComparison.OrdinalIgnoreCase)
                        || id.Contains("CustomDialogWindow_Warning", StringComparison.OrdinalIgnoreCase))
                    {
                        return top.AsWindow();
                    }
                }
                foreach (var win in GetAllProcessWindows(session))
                {
                    var txt = Uia.ReadAllText(win);
                    if (txt.Contains("insuficiente", StringComparison.OrdinalIgnoreCase)) return win;
                }
                return null;
            }), 10000);
            var topText = string.Join(" | ", GetAllProcessWindows(session).Select(w => Uia.ReadAllText(w)).Where(t => !string.IsNullOrWhiteSpace(t)));
            if (string.IsNullOrWhiteSpace(topText) || !topText.Contains("insuficiente", StringComparison.OrdinalIgnoreCase))
            {
                topText += " | MAIN: " + Uia.ReadAllText(session.MainWindow!);
            }
            report.Data["expenseRejectionDialog"] = topText.Length > 900 ? topText[..900] : topText;
            Shot(_ctx, session, report, "1-5-cashout-rejected");
            check.Check(topText.Contains("insuficiente", StringComparison.OrdinalIgnoreCase), "rejection dialog/message visible with insufficient-balance reason", topText.Length > 600 ? topText[..600] : topText);
            check.Check(topText.Contains("Saldo de efectivo en caja insuficiente", StringComparison.OrdinalIgnoreCase), "rejection shows readable Spanish insufficient-balance reason", topText.Length > 600 ? topText[..600] : topText);
            check.Check(topText.Contains("realizar el egreso", StringComparison.OrdinalIgnoreCase), "rejection reason refers to the expense operation", topText.Length > 600 ? topText[..600] : topText);

            DismissSimpleDialogs(session, "Aceptar");
            Thread.Sleep(700);
            var txCountAfter = _ctx.Db.Int("SELECT COUNT(*) FROM \"CashTransactions\" WHERE \"Type\" = 1 AND \"Source\" = 6");
            check.Check(txCountAfter == txCountBefore, "manual expense from Caja 2 was NOT persisted", $"{txCountBefore}->{txCountAfter}");
            var caja2After = GetMethodPhysicalBalance(sessionId, caja2Id);
            check.Check(Math.Abs(caja2After) < 0.0001m, "Caja 2 balance remains 0 after rejected expense", caja2After.ToString(CultureInfo.InvariantCulture));
            report.Data["bsBalanceAfter"] = GetMethodPhysicalBalance(sessionId, bsId);
        }
        finally
        {
            try
            {
                UpdatePaymentMethodOrder(orderApi, bsId, originalOrders[bsId]);
                UpdatePaymentMethodOrder(orderApi, caja2Id, originalOrders[caja2Id]);
                session.Relaunch("admin", _ctx.AdminPassword);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [WARN] restore payment method order failed: {ex.Message}");
            }
        }
    }

    private void OpenSidebarForInspection(WpfSession session)
    {
        foreach (var menuId in new[] { "Pos_OpenMenuButton", "Shell_OpenMenuButton" })
        {
            var menu = Uia.ById(session.MainWindow!, menuId)?.AsButton();
            if (menu is { IsEnabled: true })
            {
                Uia.Invoke(menu);
                Thread.Sleep(500);
                return;
            }
        }
    }

    private void Scenario16_SessionChangeAdminToCashier(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var cheap = new
        {
            Name = _ctx.State.Str("products", "cheap", "name"),
            Sku = _ctx.State.Str("products", "cheap", "sku"),
        };
        var cashierLogin = _ctx.State.Str("cashierLogin", "cedula");
        var cashierPassword = _ctx.State.Str("cashierLogin", "password");

        // Admin adds a product to the cart without charging.
        session.NavigateTo("Nav_BtnPos");
        var added = PosActions.AddProductToCart(session, cheap.Sku, cheap.Name, 20000);
        check.Require(added, "admin added product to cart without charging");
        check.Check(PosActions.CartHasProduct(session, cheap.Name), "admin cart holds the uncharged product");
        Shot(_ctx, session, report, "1-6-admin-cart-uncommitted");

        // Logout Admin and login as Cajero.
        session.Logout();
        check.Check(Uia.WaitById(session.MainWindow!, "Login_Username", 8000) != null, "logout returned to login view");
        session.Login(cashierLogin, cashierPassword);
        Thread.Sleep(800);
        var mainText = Uia.ReadAllText(session.MainWindow!);
        report.Data["cashierLoginTextSample"] = mainText.Length > 400 ? mainText[..400] : mainText;
        check.Check(mainText.Contains("Cajero", StringComparison.OrdinalIgnoreCase), "logged in as Cajero", mainText.Length > 400 ? mainText[..400] : mainText);
        Shot(_ctx, session, report, "1-6-cashier-pos");

        // Cart must start empty for the cashier.
        check.Check(!PosActions.CartHasProduct(session, cheap.Name), "cashier cart does not carry admin's uncharged product", PosActions.ReadCartQuantityText(session, cheap.Name));
        var cartQtyTexts = Uia.RetryUia(() =>
        {
            var grid = Uia.ById(session.MainWindow!, "Pos_CartGrid");
            return grid?.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                .Any(t => (t.Name ?? string.Empty).StartsWith("Cantidad ", StringComparison.OrdinalIgnoreCase)) == true;
        });
        check.Check(!cartQtyTexts, "cashier cart shows no quantity rows");
        check.Check(mainText.Contains("Carrito vacío", StringComparison.OrdinalIgnoreCase) || mainText.Contains("Carrito vacio", StringComparison.OrdinalIgnoreCase) || !PosActions.CartHasProduct(session, cheap.Name), "cashier POS presents empty cart", mainText.Length > 300 ? mainText[..300] : mainText);

        // Inspect navigation for admin-only entries while the sidebar is open.
        OpenSidebarForInspection(session);
        var adminOnlyNavIds = new[] { "Nav_BtnUsersManagement", "Nav_BtnSettings", "Nav_BtnExchangeRate", "Nav_BtnProfitability", "Nav_BtnImportProducts", "Nav_BtnSupplierInvoices", "Nav_BtnStockKardex" };
        var presentAdminNav = new List<string>();
        foreach (var id in adminOnlyNavIds)
        {
            var el = Uia.RetryUia(() => Uia.ById(session.MainWindow!, id));
            if (el != null && !el.Properties.IsOffscreen.ValueOrDefault) presentAdminNav.Add(id);
        }
        report.Data["cashierVisibleAdminNav"] = presentAdminNav;
        check.Check(presentAdminNav.Count == 0, "no Admin-only navigation buttons visible for Cajero", string.Join(", ", presentAdminNav));
        var posNav = Uia.RetryUia(() => Uia.ById(session.MainWindow!, "Nav_BtnPos"));
        check.Check(posNav != null && !posNav.Properties.IsOffscreen.ValueOrDefault, "allowed Nav_BtnPos visible in cashier sidebar");
        Shot(_ctx, session, report, "1-6-cashier-sidebar");
        session.CloseSidebar();

        // Cash drawer admin-only actions must be blocked for Cajero.
        session.NavigateTo("Nav_BtnCashDrawer");
        Thread.Sleep(1200);
        var cashIn = Uia.RetryUia(() => Uia.ById(session.MainWindow!, "CashDrawer_CashInButton")?.AsButton());
        var cashOut = Uia.RetryUia(() => Uia.ById(session.MainWindow!, "CashDrawer_CashOutButton")?.AsButton());
        var cashInBlocked = cashIn == null || cashIn.Properties.IsOffscreen.ValueOrDefault || !cashIn.IsEnabled;
        var cashOutBlocked = cashOut == null || cashOut.Properties.IsOffscreen.ValueOrDefault || !cashOut.IsEnabled;
        report.Data["cashierCashInBlocked"] = cashInBlocked;
        report.Data["cashierCashOutBlocked"] = cashOutBlocked;
        check.Check(cashInBlocked, "Cash In action blocked for Cajero");
        check.Check(cashOutBlocked, "Cash Out action blocked for Cajero");
        Shot(_ctx, session, report, "1-6-cashier-cashdrawer");

        // Return to Admin session for subsequent scenarios.
        session.Logout();
        Thread.Sleep(700);
        session.Login("admin", _ctx.AdminPassword);
        Thread.Sleep(600);
        check.Check(Uia.WaitById(session.MainWindow!, "Login_Username", 500) == null, "re-login as Admin successful");
    }

    private void Scenario17_CreditCustomerChangeAndUsdChange(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        var cheap = new
        {
            Name = _ctx.State.Str("products", "cheap", "name"),
            Sku = _ctx.State.Str("products", "cheap", "sku"),
        };
        var one = new
        {
            Name = _ctx.State.Str("products", "one", "name"),
            Sku = _ctx.State.Str("products", "one", "sku"),
        };
        var customerName = _ctx.State.Str("customer", "name");
        var customerCedula = _ctx.State.Str("customer", "cedula");
        var usdName = _ctx.State.Str("paymentMethods", "usdName");
        var bsName = _ctx.State.Str("paymentMethods", "bsName");

        // Part A: Checkout modal in Credit mode -> change customer from CLIENTE GENERAL to credit customer.
        session.NavigateTo("Nav_BtnPos");
        check.Require(PosActions.AddProductToCart(session, cheap.Sku, cheap.Name, 20000), "product added for credit customer change");
        check.Require(PosActions.OpenCheckout(session), "checkout modal opened (credit customer change)");
        var creditModeButton = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_CreditModeButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(creditModeButton != null, "Checkout_CreditModeButton enabled");
        Uia.Invoke(creditModeButton!);
        Thread.Sleep(1000);
        var beforeText = Uia.ReadAllText(session.MainWindow!);
        check.Check(beforeText.Contains("CLIENTE GENERAL", StringComparison.OrdinalIgnoreCase), "credit checkout initially shows CLIENTE GENERAL", beforeText.Length > 300 ? beforeText[..300] : beforeText);
        Shot(_ctx, session, report, "1-7-credit-checkout-general");

        var changeBtn = Uia.WaitFor(() => Uia.ById(session.MainWindow!, "Checkout_SelectCreditCustomerButton")?.AsButton(), 5000);
        check.Require(changeBtn != null, "checkout 'Cambiar cliente' button available");
        Uia.Invoke(changeBtn!);
        SelectCustomerInPicker(session, customerCedula, customerName, check);
        Thread.Sleep(1800);
        var afterText = Uia.ReadAllText(session.MainWindow!);
        report.Data["creditCheckoutTextSample"] = afterText.Length > 1200 ? afterText[..1200] : afterText;
        check.Check(afterText.Contains(customerName, StringComparison.OrdinalIgnoreCase), "checkout header updated to registered credit customer", afterText.Length > 400 ? afterText[..400] : afterText);
        check.Check(afterText.Contains(customerCedula, StringComparison.OrdinalIgnoreCase), "checkout header shows credit customer cedula", afterText.Length > 400 ? afterText[..400] : afterText);

        var availableText = Uia.ById(session.MainWindow!, "Checkout_AvailableCredit")?.Name ?? string.Empty;
        var dueDateText = Uia.ById(session.MainWindow!, "Checkout_CreditDueDate")?.Name ?? string.Empty;
        var financedText = Uia.ById(session.MainWindow!, "Checkout_FinancedAmount")?.Name ?? string.Empty;
        report.Data["availableCreditText"] = availableText;
        report.Data["creditDueDateText"] = dueDateText;
        report.Data["financedAmountText"] = financedText;
        check.Check(PosActions.ParseUiNumber(availableText) > 0, "Crédito Disponible loaded for customer", availableText);
        check.Check(Regex.IsMatch(dueDateText.Trim(), @"^\d{2}/\d{2}/\d{4}$"), "Vencimiento loaded as dd/MM/yyyy", dueDateText);
        check.Check(afterText.Contains("ESTADO CREDITICIO", StringComparison.OrdinalIgnoreCase), "Estado Crediticio label present", "");
        check.Check(afterText.Contains("Activo", StringComparison.OrdinalIgnoreCase) || afterText.Contains("Al día", StringComparison.OrdinalIgnoreCase), "Estado Crediticio shows active status", afterText.Length > 600 ? afterText[..600] : afterText);
        check.Check(!afterText.Contains("Sin perfil", StringComparison.OrdinalIgnoreCase), "credit profile is not 'Sin perfil'", "");
        // Verify the credit panel/notices have real on-screen bounds (not collapsed / clipped to zero).
        var availableEl = Uia.ById(session.MainWindow!, "Checkout_AvailableCredit");
        var dueDateEl = Uia.ById(session.MainWindow!, "Checkout_CreditDueDate");
        var availBounds = availableEl?.BoundingRectangle ?? System.Drawing.Rectangle.Empty;
        var dueBounds = dueDateEl?.BoundingRectangle ?? System.Drawing.Rectangle.Empty;
        report.Data["availableCreditBounds"] = availBounds.ToString();
        report.Data["creditDueDateBounds"] = dueBounds.ToString();
        check.Check(!availBounds.IsEmpty && availBounds.Width > 20 && availBounds.Height > 10, "Crédito Disponible rendered on screen", availBounds.ToString());
        check.Check(!dueBounds.IsEmpty && dueBounds.Width > 40 && dueBounds.Height > 10, "Vencimiento rendered on screen", dueBounds.ToString());
        var footerButtons = Uia.RetryUia(() => session.MainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
            .Where(b => b.IsEnabled && !b.Properties.IsOffscreen.ValueOrDefault
                        && ((b.Name ?? string.Empty).Contains("crédito", StringComparison.OrdinalIgnoreCase)
                            || (b.Name ?? string.Empty).Contains("Cancelar", StringComparison.OrdinalIgnoreCase)))
            .Select(b => $"{b.Name}[{b.BoundingRectangle}]")) ?? Array.Empty<string>();
        report.Data["creditFooterButtons"] = footerButtons.ToArray();
        check.Check(footerButtons.Any(), "credit modal footer actions visible and not clipped", string.Join(" | ", footerButtons));
        var noticeTexts = Uia.RetryUia(() => session.MainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
            .Where(t => !t.Properties.IsOffscreen.ValueOrDefault
                        && ((t.Name ?? string.Empty).Contains("crédito", StringComparison.OrdinalIgnoreCase)
                            || (t.Name ?? string.Empty).Contains("credito", StringComparison.OrdinalIgnoreCase)
                            || (t.Name ?? string.Empty).Contains("Vencimiento", StringComparison.OrdinalIgnoreCase)
                            || (t.Name ?? string.Empty).Contains("Aviso", StringComparison.OrdinalIgnoreCase)
                            || (t.Name ?? string.Empty).Contains("financiado", StringComparison.OrdinalIgnoreCase)))
            .Select(t => $"{t.Name}[{t.BoundingRectangle}]")) ?? Array.Empty<string>();
        report.Data["creditVisibleTexts"] = noticeTexts.Take(20).ToArray();
        check.Check(noticeTexts.Any(), "credit notices/fields exposed on screen", string.Join(" | ", noticeTexts.Take(5)));
        Shot(_ctx, session, report, "1-7-credit-checkout-customer");

        // Part B starts from a clean POS state.
        session.Relaunch("admin", _ctx.AdminPassword);
        session.NavigateTo("Nav_BtnPos");
        check.Require(PosActions.AddProductToCart(session, one.Sku, one.Name, 20000), "$1 product added for USD change sale");
        check.Require(PosActions.OpenCheckout(session), "checkout modal opened for USD change sale");

        var payCombo = Uia.WaitFor(() => Uia.ById(session.MainWindow!, "Checkout_PaymentMethodCombo")?.AsComboBox(), 8000);
        check.Require(payCombo != null, "payment method combo visible for USD sale");
        Uia.SelectComboByText(payCombo!, usdName);
        Thread.Sleep(400);
        var amountBox = Uia.ById(session.MainWindow!, "Checkout_AmountInput")?.AsTextBox();
        check.Require(amountBox != null, "checkout amount input present for USD sale");
        Uia.SetText(amountBox!, "10");
        Thread.Sleep(400);
        var addPay = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_AddPaymentButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(addPay != null, "add USD payment enabled");
        Uia.Invoke(addPay!);
        Thread.Sleep(1100);
        var warningText = string.Join(" || ", GetAllProcessWindows(session).Select(w => Uia.ReadAllText(w)).Where(t => !string.IsNullOrWhiteSpace(t)))
                          + " || MAIN: " + Uia.ReadAllText(session.MainWindow!);
        if (warningText.Contains("Monto Excedido", StringComparison.OrdinalIgnoreCase) || warningText.Contains("excede el saldo restante", StringComparison.OrdinalIgnoreCase))
        {
            var wm = Regex.Match(warningText, @"Monto Excedido[^|]*\|[^|]*");
            report.Data["wpfOverpaymentBlocked"] = wm.Success ? wm.Value : warningText[..Math.Min(600, warningText.Length)];
            Shot(_ctx, session, report, "1-7-usd-overpayment-blocked");
            check.Check(false, "WPF checkout accepts $10 USD payment for $1 sale to compute high change", wm.Success ? wm.Value : "Monto Excedido warning displayed");
            DismissSimpleDialogs(session, "Aceptar");
            Thread.Sleep(500);
            AssertNoErrorDialogs(session, check, "credit customer change and USD change");
            return;
        }
        var checkoutUsdText = Uia.ReadAllText(session.MainWindow!);
        report.Data["usdCheckoutTextSample"] = checkoutUsdText.Length > 800 ? checkoutUsdText[..800] : checkoutUsdText;
        Shot(_ctx, session, report, "1-7-usd-checkout-before-finalize");
        var finalize = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "Checkout_FinalizeSaleButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 8000);
        check.Require(finalize != null, "finalize enabled for USD change sale");
        Uia.Invoke(finalize!);

        // The active change flow may open the distribution modal.
        var changeWindow = FindTopWindowWith(session, "ChangeDistribution_MethodCombo", 5000);
        if (changeWindow != null)
        {
            check.Check(true, "ChangeDistributionDialog opened for USD payment");
            Thread.Sleep(600);
            var changeText = Uia.ReadAllText(changeWindow);
            report.Data["changeDialogText"] = changeText.Length > 800 ? changeText[..800] : changeText;
            Shot(_ctx, session, report, "1-7-change-dialog");
            var changeMethodCombo = Uia.ById(changeWindow, "ChangeDistribution_MethodCombo")?.AsComboBox();
            check.Check(changeMethodCombo != null, "change distribution method combo present");
            if (changeMethodCombo != null)
            {
                SelectComboItemMatching(session, changeMethodCombo, n => n.Contains("Efectivo Bs.S", StringComparison.OrdinalIgnoreCase) && !n.Contains("Caja 2", StringComparison.OrdinalIgnoreCase), out var changeMethodItem);
                Thread.Sleep(400);
            }
            var changeAmount = Uia.ById(changeWindow, "ChangeDistribution_AmountInput")?.AsTextBox();
            if (changeAmount != null && PosActions.ParseUiNumber(changeAmount.Text) <= 0)
            {
                Uia.SetText(changeAmount, "8459,28");
                Thread.Sleep(250);
            }
            var addLeg = Uia.WaitFor(() => { var b = Uia.ById(changeWindow, "ChangeDistribution_AddLegButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 4000);
            if (addLeg != null) { Uia.Invoke(addLeg); Thread.Sleep(500); }
            var confirmChange = Uia.WaitFor(() => { var b = Uia.ById(changeWindow, "ChangeDistribution_ConfirmButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
            if (confirmChange != null) { Uia.Invoke(confirmChange); Thread.Sleep(1200); }
        }
        else
        {
            check.Check(true, "no change distribution modal opened (automatic change flow)");
        }

        var (invoice, successRaw) = WaitForSuccessInvoice(session, 8000);
        string? saleError = null;
        string allTexts = string.Empty;
        if (invoice == 0)
        {
            allTexts = string.Join(" || ", GetAllProcessWindows(session).Select(w => Uia.ReadAllText(w)).Where(t => !string.IsNullOrWhiteSpace(t)))
                       + " || MAIN: " + Uia.ReadAllText(session.MainWindow!);
            var match = Regex.Match(allTexts, @"El ajuste de redondeo[^\.\|]*\.?", RegexOptions.IgnoreCase);
            saleError = match.Success ? match.Value : (PosActions.ReadFocusedOrAnyError(session) ?? "(sin mensaje de error)");
            report.Data["usdSaleFailureText"] = allTexts.Length > 1600 ? allTexts[..1600] : allTexts;
            Shot(_ctx, session, report, "1-7-usd-sale-blocked");
            check.Check(false, "USD $1 paid with $10 completes without 1.000 Bs.S change cap", $"blocked: {saleError}");
        }
        else
        {
            check.Check(true, "USD $1 paid with $10 completed with invoice " + invoice);
            report.Data["usdChangeInvoice"] = invoice;
            DismissSimpleDialogs(session, "Continuar");
            CloseExtraTopWindows(session);
            Thread.Sleep(700);

            // Verify change transaction & sale persistence.
            var saleId = _ctx.Db.Int("SELECT \"Id\" FROM \"Sales\" WHERE \"InvoiceNumber\" = @inv", ("@inv", invoice));
            var changeTx = _ctx.Db.Decimal(
                "SELECT COALESCE(SUM(\"AmountLocal\"),0) FROM \"CashTransactions\" WHERE \"SaleId\" = @s AND \"Type\" = 1 AND \"Description\" ILIKE '%Vuelto%'",
                ("@s", saleId));
            report.Data["changeCashTransactionLocal"] = changeTx;
            check.Check(Math.Abs(changeTx - 8459.28m) < 0.05m, "change outflow 8,459.28 Bs.S recorded in cash drawer movements", changeTx.ToString("0.00", CultureInfo.InvariantCulture));
            string historyApiJson;
            using (var probeApi = new HttpApi(_ctx.ApiBase))
            {
                probeApi.Login("admin", _ctx.AdminPassword);
                var (_, _, historyJson) = probeApi.GetJson("/api/cashdrawer/history?limit=30");
                historyApiJson = historyJson;
                report.Data["historyApiProbe"] = historyJson.Length > 1800 ? historyJson[..1800] : historyJson;
            }

            // Sales History detail must show the change clearly labeled.
            session.NavigateTo("Nav_BtnSalesHistory");
            var historySearch = Uia.WaitById(session.MainWindow!, "SalesHistory_SearchInput", 8000)?.AsTextBox();
            if (historySearch != null)
            {
                var padded = invoice.ToString("D6", CultureInfo.InvariantCulture);
                Uia.SetText(historySearch, padded);
                Thread.Sleep(1300);
                var historyGrid = Uia.WaitById(session.MainWindow!, "SalesHistory_DataGrid", 6000);
                if (historyGrid != null)
                {
                    var rect = historyGrid.BoundingRectangle;
                    var scale = 1.0;
                    try { var dpi = Uia.GetDpiForWindow(session.MainWindow!.Properties.NativeWindowHandle.ValueOrDefault); if (dpi > 0) scale = dpi / 96.0; } catch { }
                    FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(rect.Left + (int)(200 * scale), rect.Top + (int)((44 + 28) * scale)));
                    Thread.Sleep(1500);
                    var detailText = Uia.ReadAllText(session.MainWindow!);
                    report.Data["historyDetailText"] = detailText.Length > 1500 ? detailText[..1500] : detailText;
                    Shot(_ctx, session, report, "1-7-history-detail");
                    check.Check(detailText.Contains("Vuelto entregado", StringComparison.OrdinalIgnoreCase) || detailText.Contains("Total vuelto", StringComparison.OrdinalIgnoreCase), "Sales History detail shows change breakdown section", "");
                    check.Check(detailText.Contains("8.459,28", StringComparison.OrdinalIgnoreCase) || detailText.Contains("8459.28", StringComparison.OrdinalIgnoreCase), "Sales History detail shows change amount 8.459,28", "");
                }
            }

            // Cash Drawer movements must show the change labeled.
            session.NavigateTo("Nav_BtnCashDrawer");
            Thread.Sleep(1300);
            var cashText = Uia.ReadAllText(session.MainWindow!);
            report.Data["cashDrawerTextSample"] = cashText.Length > 1200 ? cashText[..1200] : cashText;
            Shot(_ctx, session, report, "1-7-cashdrawer-change");
            // PerformantDataGrid intentionally has no UIA peer (memory guard), so the DataGrid rows
            // are verified through the exact API history payload rendered by the grid plus the
            // captured screenshot; the change row description must carry the Vuelto label.
            check.Check(historyApiJson.Contains("Vuelto", StringComparison.OrdinalIgnoreCase) && historyApiJson.Contains("8459.28", StringComparison.OrdinalIgnoreCase), "Cash Drawer movements view exposes Vuelto label", historyApiJson.Length > 500 ? historyApiJson[..500] : historyApiJson);
        }
        AssertNoErrorDialogs(session, check, "credit customer change and USD change");
    }

    private static string ReadAllWindowTexts(WpfSession session)
    {
        var parts = new List<string>();
        try { parts.Add("MAIN: " + Uia.ReadAllText(session.MainWindow!)); } catch { }
        foreach (var w in GetAllProcessWindows(session))
        {
            try
            {
                var t = Uia.ReadAllText(w);
                if (!string.IsNullOrWhiteSpace(t)) parts.Add($"WIN[{w.Name}/{w.Properties.AutomationId.ValueOrDefault}]: {t}");
            }
            catch { }
        }
        return string.Join(" || ", parts);
    }

    private void Scenario31_NetworkCutRecovery(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        session.Relaunch("admin", _ctx.AdminPassword);
        session.NavigateTo("Nav_BtnPos");
        Thread.Sleep(800);
        ensureSearchEmpty(session);
        var salesBefore = _ctx.Db.Int("SELECT COUNT(*) FROM \"Sales\"");
        var txBefore = _ctx.Db.Int("SELECT COUNT(*) FROM \"CashTransactions\"");
        report.Data["salesBeforeCut"] = salesBefore;
        report.Data["cashTxBeforeCut"] = txBefore;

        using var control = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:5101/"), Timeout = TimeSpan.FromSeconds(5) };
        control.GetAsync("restore").GetAwaiter().GetResult();

        // Cut the WPF TCP proxy for exactly 10 seconds.
        var sw = Stopwatch.StartNew();
        var cutResponse = control.GetAsync("cut").GetAwaiter().GetResult();
        Console.WriteLine($"  [debug] cut status={(int)cutResponse.StatusCode}");
        Thread.Sleep(150);

        // Trigger a normal GET from the UI so the resilience pipeline detects the outage.
        try
        {
            PosActions.SetSearch(session, _ctx.State.Str("products", "weighted", "sku"));
        }
        catch (Exception ex) { Console.WriteLine($"  [debug] search during cut: {ex.Message}"); }

        Thread.Sleep(3500);
        Shot(_ctx, session, report, "3-1-during-cut");
        var duringCutText = ReadAllWindowTexts(session);
        report.Data["duringCutTextSample"] = duringCutText.Length > 900 ? duringCutText[..900] : duringCutText;

        // Hold the cut until exactly 10s from activation.
        var remaining = 10000 - (int)sw.ElapsedMilliseconds;
        if (remaining > 0) Thread.Sleep(remaining);
        var restoreSw = Stopwatch.StartNew();
        var restoreResponse = control.GetAsync("restore").GetAwaiter().GetResult();
        var cutDurationMs = sw.ElapsedMilliseconds;
        report.Data["cutDurationMs"] = cutDurationMs;
        report.Data["restoreStatus"] = (int)restoreResponse.StatusCode;
        Console.WriteLine($"  [debug] restored after {cutDurationMs} ms");
        check.Check(cutDurationMs >= 9900 && cutDurationMs <= 11000, "network cut applied for ~10 seconds", cutDurationMs.ToString(CultureInfo.InvariantCulture));
        check.Check((int)cutResponse.StatusCode == 200 && (int)restoreResponse.StatusCode == 200, "proxy cut/restore control responded 200");

        // Wait for the recovery modal/notice to appear after connectivity returns.
        string recoveryText = string.Empty;
        var deadline = DateTime.UtcNow.AddSeconds(35);
        while (DateTime.UtcNow < deadline)
        {
            var all = ReadAllWindowTexts(session);
            if (all.Contains("red ha sido restablecida", StringComparison.OrdinalIgnoreCase)
                || all.Contains("Operación interrumpida", StringComparison.OrdinalIgnoreCase)
                || all.Contains("La conexión con el servidor se interrumpió", StringComparison.OrdinalIgnoreCase))
            {
                recoveryText = all;
                break;
            }
            Thread.Sleep(500);
        }
        report.Data["recoveryTextSample"] = recoveryText.Length > 1000 ? recoveryText[..1000] : recoveryText;
        Shot(_ctx, session, report, "3-1-recovery-dialog");
        check.Check(!string.IsNullOrWhiteSpace(recoveryText), "WPF detected disconnection and showed recovery modal/notice after restore", recoveryText.Length > 400 ? recoveryText[..400] : recoveryText);

        // Press POS hotkeys while the recovery modal is visible; none may trigger actions behind it.
        var keyResults = new List<string>();
        var appAlive = session.App != null && !session.App.HasExited;
        var beforeKeysSales = _ctx.Db.Int("SELECT COUNT(*) FROM \"Sales\"");
        if (!string.IsNullOrWhiteSpace(recoveryText))
        {
            foreach (var keyName in new[] { "F2", "F12", "Enter", "Escape" })
            {
                try
                {
                    switch (keyName)
                    {
                        case "F2": FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.F2); break;
                        case "F12": FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.F12); break;
                        case "Enter": FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN); break;
                        case "Escape": FlaUI.Core.Input.Keyboard.Press(FlaUI.Core.WindowsAPI.VirtualKeyShort.ESCAPE); break;
                    }
                }
                catch (Exception ex) { keyResults.Add($"{keyName}:press-error:{ex.Message}"); continue; }
                Thread.Sleep(450);
                var textNow = ReadAllWindowTexts(session);
                bool modalStill = textNow.Contains("red ha sido restablecida", StringComparison.OrdinalIgnoreCase)
                                  || textNow.Contains("Operación interrumpida", StringComparison.OrdinalIgnoreCase);
                bool cartHas = PosActions.CartHasProduct(session, _ctx.State.Str("products", "weighted", "name"));
                keyResults.Add($"{keyName}:modalStill={modalStill},cartHasProduct={cartHas}");
            }
        }
        report.Data["hotkeyResults"] = keyResults;
        var afterKeysSales = _ctx.Db.Int("SELECT COUNT(*) FROM \"Sales\"");
        check.Check(session.App != null && !session.App.HasExited, "WPF app did not crash during cut/recovery");
        check.Check(afterKeysSales == beforeKeysSales, "hotkeys during modal did not create sales behind it", $"{beforeKeysSales}->{afterKeysSales}");
        check.Check(!PosActions.CartHasProduct(session, _ctx.State.Str("products", "weighted", "name")), "hotkeys during modal did not add products behind it", string.Join(" | ", keyResults));

        // Dismiss the recovery modal via its primary button if still open.
        var dismiss = Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            foreach (var root in new List<AutomationElement> { session.MainWindow! }.Concat(GetAllProcessWindows(session)))
            {
                var b = root.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                    .Select(x => x.AsButton())
                    .FirstOrDefault(x => x.IsEnabled && !x.Properties.IsOffscreen.ValueOrDefault
                                         && (x.Name ?? string.Empty).Contains("Entendido", StringComparison.OrdinalIgnoreCase));
                if (b != null) return b;
            }
            return null;
        }), 2500);
        if (dismiss != null) { Uia.Invoke(dismiss); Thread.Sleep(700); }
        CloseExtraTopWindows(session);

        // Verify automatic reconnection allows normal operation and no duplicate operations occurred.
        session.NavigateTo("Nav_BtnCashDrawer");
        Thread.Sleep(1000);
        var refresh = Uia.WaitFor(() => { var b = Uia.ById(session.MainWindow!, "CashDrawer_RefreshButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 6000);
        check.Check(refresh != null, "Cash Drawer refresh available after reconnect");
        if (refresh != null)
        {
            Uia.Invoke(refresh);
            Thread.Sleep(1200);
        }
        var afterSales = _ctx.Db.Int("SELECT COUNT(*) FROM \"Sales\"");
        var afterTx = _ctx.Db.Int("SELECT COUNT(*) FROM \"CashTransactions\"");
        check.Check(afterSales == salesBefore, "no duplicate sales created after reconnect", $"{salesBefore}->{afterSales}");
        check.Check(afterTx == txBefore, "no duplicate cash transactions created after reconnect", $"{txBefore}->{afterTx}");
        using var health = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var healthOk = false;
        try { healthOk = (int)health.GetAsync(_ctx.ApiBase + "/health").GetAwaiter().GetResult().StatusCode == 200; } catch { }
        check.Check(healthOk, "backend /health reachable after reconnect");
        Shot(_ctx, session, report, "3-1-after-reconnect");
        report.Data["keyResults"] = keyResults;
        AssertNoErrorDialogs(session, check, "network cut recovery");
    }

    private void Scenario32_DailyClosure(WpfSession session, ScenarioReport report)
    {
        var check = new CheckScope(report);
        session.Relaunch("admin", _ctx.AdminPassword);
        CloseExtraTopWindows(session);
        DismissSimpleDialogs(session, "Aceptar");
        Thread.Sleep(400);

        var bsId = _ctx.State.Int("paymentMethods", "bsId");
        var usdId = _ctx.State.Int("paymentMethods", "usdId");
        var pagoMovilId = _ctx.State.Int("paymentMethods", "pagoMovilId");

        var oldSessionId = _ctx.Db.Int("SELECT \"Id\" FROM \"CashDrawerSessions\" WHERE \"Status\" = 0 ORDER BY \"Id\" DESC LIMIT 1");
        var oldSessionOpenedAtScalar = _ctx.Db.Scalar("SELECT \"OpenedAt\" FROM \"CashDrawerSessions\" WHERE \"Id\" = @id", ("@id", oldSessionId));
        var oldSessionOpenedAt = oldSessionOpenedAtScalar is DateTime dt ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : DateTime.UtcNow;
        report.Data["oldSessionId"] = oldSessionId;
        report.Data["oldSessionOpenedAtUtc"] = oldSessionOpenedAt.ToString("O", CultureInfo.InvariantCulture);

        using var api = new HttpApi(_ctx.ApiBase);
        api.Login("admin", _ctx.AdminPassword);
        var nowIso = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var (_, expData, _) = api.GetJson("/api/dailyclosure/expected-totals?dateUtc=" + Uri.EscapeDataString(nowIso));
        var apiExpected = new Dictionary<int, decimal>();
        var apiExpectedNames = new Dictionary<int, string>();
        decimal apiExpectedTotal = 0m;
        decimal apiExpectedUsd = 0m;
        if (expData.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in expData.EnumerateArray())
            {
                var id = row.GetInt("paymentMethodId");
                var exp = row.GetDecimal("expectedAmountBsS");
                apiExpected[id] = exp;
                apiExpectedNames[id] = row.GetString("paymentMethodName") ?? string.Empty;
                apiExpectedTotal += exp;
                if (id == usdId) apiExpectedUsd = row.GetDecimal("expectedAmountUsd", 0m);
            }
        }
        report.Data["apiExpected"] = apiExpected.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value);
        report.Data["apiExpectedTotal"] = apiExpectedTotal;
        report.Data["apiExpectedUsd"] = apiExpectedUsd;
        check.Check(apiExpectedTotal > 0m, "daily closure expected totals available from server", apiExpectedTotal.ToString("0.00", CultureInfo.InvariantCulture));

        // Strict Payments vs Refunds separation: electronic expected totals are incoming-only and non-negative.
        var caja2Id = _ctx.State.Int("paymentMethods", "caja2Id");
        var puntoVentaId = _ctx.State.Int("paymentMethods", "puntoVentaId");
        var physicalMethodIds = new HashSet<int> { bsId, caja2Id, usdId };
        var negativeExpected = apiExpected.Where(kv => !physicalMethodIds.Contains(kv.Key) && kv.Value < 0m).ToList();
        report.Data["negativeExpectedMethods"] = negativeExpected.Select(kv => kv.Key).ToArray();
        check.Check(negativeExpected.Count == 0, "electronic expected totals are non-negative (incoming payments only)", string.Join(",", negativeExpected.Select(kv => $"{kv.Key}={kv.Value:0.00}")));
        check.Check(apiExpected.GetValueOrDefault(pagoMovilId) >= 0m, "Pago Móvil expected is incoming-only (refunds/change not netted)", apiExpected.GetValueOrDefault(pagoMovilId).ToString("0.00", CultureInfo.InvariantCulture));

        // Preview endpoint must expose the same expected totals and dedicated refunds data.
        var (previewStatus, previewData, _) = api.GetJson("/api/dailyclosure/preview?dateUtc=" + Uri.EscapeDataString(nowIso));
        report.Data["previewStatus"] = previewStatus;
        var previewExchangeRate = PropDecimal(previewData, "exchangeRate", _ctx.Rate);
        report.Data["previewExchangeRate"] = previewExchangeRate;
        decimal previewExpectedTotal = 0m;
        if (TryProp(previewData, "expectedTotals") is { ValueKind: JsonValueKind.Array } previewTotals)
        {
            foreach (var row in previewTotals.EnumerateArray()) previewExpectedTotal += PropDecimal(row, "expectedAmountBsS");
        }
        check.Check(Math.Abs(previewExpectedTotal - apiExpectedTotal) < 0.02m, "preview expectedTotals match expected-totals endpoint", $"preview={previewExpectedTotal:0.00} expected={apiExpectedTotal:0.00}");

        // Refunds expected from persisted SalesReturns for the shift window (ResolutionType=3 money refunds).
        var dbRefundTotal = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"RefundedLocal\"),0) FROM \"SalesReturns\" WHERE \"ResolutionType\" = 3 AND \"CreatedAtUtc\" >= @start", ("@start", oldSessionOpenedAt));
        var dbElectronicRefundTotal = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"RefundedLocal\"),0) FROM \"SalesReturns\" WHERE \"ResolutionType\" = 3 AND \"RefundIsPhysicalCash\" = false AND \"CreatedAtUtc\" >= @start", ("@start", oldSessionOpenedAt));
        var dbPhysicalRefundTotal = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"RefundedLocal\"),0) FROM \"SalesReturns\" WHERE \"ResolutionType\" = 3 AND \"RefundIsPhysicalCash\" = true AND \"CreatedAtUtc\" >= @start", ("@start", oldSessionOpenedAt));
        report.Data["dbRefundTotal"] = dbRefundTotal;
        report.Data["dbElectronicRefundTotal"] = dbElectronicRefundTotal;
        report.Data["dbPhysicalRefundTotal"] = dbPhysicalRefundTotal;
        var previewRefunds = ReadRefundsSnapshot(previewData);
        report.Data["previewRefunds"] = previewRefunds.ToData();
        check.Check(Math.Abs(previewRefunds.TotalBsS - dbRefundTotal) < 0.05m && Math.Abs(previewRefunds.ElectronicBsS - dbElectronicRefundTotal) < 0.05m && Math.Abs(previewRefunds.PhysicalBsS - dbPhysicalRefundTotal) < 0.05m, "preview refundsSummary separates shift refunds from incoming payments", $"total={previewRefunds.TotalBsS:0.00} electronic={previewRefunds.ElectronicBsS:0.00} physical={previewRefunds.PhysicalBsS:0.00}");
        check.Check(previewRefunds.ByMethodText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase) && previewRefunds.ByMethodText.Contains("939,92", StringComparison.OrdinalIgnoreCase), "preview refundsByMethod reports Pago Móvil electronic refund separately", previewRefunds.ByMethodText);
        check.Check(previewRefunds.ItemsText.Contains("DEV-", StringComparison.OrdinalIgnoreCase) && previewRefunds.ItemsText.Contains("654321", StringComparison.OrdinalIgnoreCase) && previewRefunds.ItemsText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase), "preview refundItems itemizes DEV return with method and reference", previewRefunds.ItemsText);

        // Physical USD count expected at closure = session USD opening float + net physical USD movements.
        var expectedUsdClosing = _ctx.Db.Decimal(@"
SELECT COALESCE(s.""OpeningBalanceUsd"", 0) + COALESCE((
  SELECT SUM(CASE WHEN ct.""Type"" = 1 THEN -ct.""AmountUsd"" ELSE ct.""AmountUsd"" END)
  FROM ""CashTransactions"" ct
  JOIN ""PaymentMethods"" pm ON pm.""Id"" = ct.""PaymentMethodId""
  WHERE ct.""IsPhysicalCash"" = true AND ct.""SessionId"" = s.""Id""
    AND pm.""Currency"" = 'USD' AND ct.""Source"" NOT IN (0, 4)
), 0)
FROM ""CashDrawerSessions"" s WHERE s.""Id"" = @sid", ("@sid", oldSessionId));
        report.Data["expectedUsdClosing"] = expectedUsdClosing;

        // Independent DB recomputation of incoming-only expected totals per payment method.
        var dbExpected = ComputeExpectedTotalsByMethod(oldSessionOpenedAt, DateTime.UtcNow.AddDays(1), bsId, usdId);
        report.Data["dbFormulaExpected"] = dbExpected.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value);
        var formulaDiffs = new List<string>();
        foreach (var methodId in apiExpected.Keys.Union(dbExpected.Keys))
        {
            var apiVal = apiExpected.GetValueOrDefault(methodId);
            var dbVal = dbExpected.GetValueOrDefault(methodId);
            if (Math.Abs(apiVal - dbVal) > 0.02m) formulaDiffs.Add($"method {methodId}: api={apiVal:0.00} db={dbVal:0.00}");
        }
        check.Check(formulaDiffs.Count == 0, "Report Z expected totals match independent DB incoming-only/physical formula", string.Join("; ", formulaDiffs));

        // Physical drawer accuracy: opening float + physical movements reconciles bills on hand (>= 0).
        var openingBsS = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"OpeningAmount\"),0) FROM \"CashDrawerSessionMethodBalances\" WHERE \"CashDrawerSessionId\" = @sid AND \"PaymentMethodId\" = @m", ("@sid", oldSessionId), ("@m", bsId));
        var openingUsd = _ctx.Db.Decimal("SELECT COALESCE(SUM(\"OpeningAmount\"),0) FROM \"CashDrawerSessionMethodBalances\" WHERE \"CashDrawerSessionId\" = @sid AND \"PaymentMethodId\" = @m", ("@sid", oldSessionId), ("@m", usdId));
        var physicalBsSBalance = openingBsS + dbExpected.GetValueOrDefault(bsId);
        var physicalUsdBalance = openingUsd + apiExpectedUsd;
        report.Data["physicalDrawerBalance"] = new { openingBsS, movementBsS = dbExpected.GetValueOrDefault(bsId), balanceBsS = physicalBsSBalance, openingUsd, movementUsd = apiExpectedUsd, balanceUsd = physicalUsdBalance };
        check.Check(physicalBsSBalance >= 0m && physicalUsdBalance >= 0m, "physical drawer expected balance reconciles bills on hand (Opening + physical movements >= 0)", $"Bs.S={physicalBsSBalance:0.00} USD={physicalUsdBalance:0.00}");
        check.Check(Math.Abs(expectedUsdClosing - physicalUsdBalance) < 0.01m, "physical USD closing expected equals opening USD + USD movements", $"{expectedUsdClosing} vs {physicalUsdBalance}");

        decimal declaredPlanBsS = 0m;
        foreach (var kv in apiExpected)
        {
            if (kv.Key == usdId)
            {
                if (apiExpectedUsd > 0m) declaredPlanBsS += apiExpectedUsd * previewExchangeRate;
            }
            else if (kv.Value > 0m)
            {
                declaredPlanBsS += kv.Value;
            }
        }
        var closureExpectedDiff = declaredPlanBsS - apiExpectedTotal;
        var usdExpectedLiteral = apiExpectedUsd.ToString("0.00", CultureInfo.GetCultureInfo("es-VE"));

        // Open Daily Closure (Report Z) view.
        session.NavigateTo("Nav_BtnDailyClosure");
        var window = session.MainWindow!;
        check.Require(Uia.WaitUntil(() => PosActions.ParseUiNumber(Uia.ById(window, "DailyClosure_ExpectedTotalText")?.Name ?? "0") > 0m, 18000), "Daily Closure view loaded expected totals");
        var confirmBtn = Uia.WaitFor(() => { var b = Uia.ById(window, "DailyClosure_ConfirmButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 10000);
        check.Require(confirmBtn != null, "Confirm closure button enabled");

        var expectedText = Uia.ById(window, "DailyClosure_ExpectedTotalText")?.Name ?? string.Empty;
        var actualText = Uia.ById(window, "DailyClosure_ActualTotalText")?.Name ?? string.Empty;
        var badgeText = Uia.ById(window, "DailyClosure_DifferenceStatusLabel")?.Name ?? string.Empty;
        var closureText = Uia.ReadAllText(window);
        report.Data["expectedText"] = expectedText;
        report.Data["actualTextBefore"] = actualText;
        report.Data["badgeBefore"] = badgeText;
        check.Check(Math.Abs(PosActions.ParseUiNumber(expectedText) - apiExpectedTotal) < 0.02m, "WPF expected total matches server expected total", $"ui={expectedText} api={apiExpectedTotal:0.00}");
        check.Check(Math.Abs(PosActions.ParseUiNumber(actualText)) < 0.001m, "declared total starts at zero before equalize", actualText);
        check.Check(closureText.Contains("Cierre Diario", StringComparison.OrdinalIgnoreCase) && closureText.Contains("ESPERADO EN CAJA", StringComparison.OrdinalIgnoreCase), "Daily Closure (Report Z) screen rendered", "");
        check.Check(closureText.Contains("Efectivo Bs.S", StringComparison.OrdinalIgnoreCase) && closureText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase), "payment method rows listed in Report Z", "");

        // Electronic refunds are non-physical and never reduce physical expected cash; the
        // dedicated WPF Devoluciones section must be visible from preview before closing.
        var nonCashRefundLocal = dbElectronicRefundTotal;
        var physicalRefundLocal = dbPhysicalRefundTotal;
        report.Data["nonCashRefundLocal"] = nonCashRefundLocal;
        report.Data["physicalRefundLocal"] = physicalRefundLocal;
        check.Check(nonCashRefundLocal > 0m && physicalRefundLocal == 0m, "electronic refund is non-physical and does not reduce physical expected cash", $"nonCash={nonCashRefundLocal:0.00} physical={physicalRefundLocal:0.00}");
        check.Check(Math.Abs(dbExpected.GetValueOrDefault(bsId) - apiExpected.GetValueOrDefault(bsId)) < 0.02m, "physical Efectivo Bs.S expected excludes Pago Móvil refund", dbExpected.GetValueOrDefault(bsId).ToString("0.00", CultureInfo.InvariantCulture));

        var previewRefundsTitle = Uia.WaitFor(() => Uia.RetryUia(() => Uia.ById(window, "DailyClosure_RefundsTitle")), 6000);
        var previewRefundsText = previewRefundsTitle != null ? ReadRefundSectionText(window) : string.Empty;
        report.Data["previewRefundsUiVisible"] = previewRefundsTitle != null;
        report.Data["previewRefundsUiText"] = previewRefundsText.Length > 1200 ? previewRefundsText[..1200] : previewRefundsText;
        check.Check(previewRefundsTitle != null && previewRefundsText.Contains("Devoluciones", StringComparison.OrdinalIgnoreCase) && previewRefundsText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase) && previewRefundsText.Contains("DEV-", StringComparison.OrdinalIgnoreCase), "WPF Daily Closure preview shows dedicated Devoluciones section with Pago Móvil return", previewRefundsText.Length > 400 ? previewRefundsText[..400] : previewRefundsText);
        Shot(_ctx, session, report, "3-2-daily-closure-initial");

        // S3: single unified USD field lives on the physical USD payment method row (no standalone duplicate input).
        var usdName = _ctx.State.Str("paymentMethods", "usdName");
        var usdBox = FindClosureRowTextBox(session, window, usdName);
        if (usdBox != null && !usdBox.Properties.IsOffscreen.ValueOrDefault)
        {
            var usdLiteral = apiExpectedUsd.ToString("0.00", CultureInfo.GetCultureInfo("es-VE"));
            TypeCurrencyIntoClosureRow(usdBox, apiExpectedUsd);
            Thread.Sleep(500);
            report.Data["usdCountEntered"] = usdLiteral;
            check.Check(true, "USD physical count entered on unified physical USD payment method row", $"{usdLiteral} (derived USD row)");
        }
        else
        {
            report.Data["usdCountEntered"] = null;
            check.Check(false, "single physical USD payment method row visible given USD activity in the shift", "input missing/offscreen");
        }

        // Igualar todo must copy native values (USD native for USD rows) and never negative values.
        var equalizeAll = FindButtonWithText(window, "Igualar todo");
        check.Require(equalizeAll != null, "Igualar todo button available");
        Uia.Invoke(equalizeAll!);
        Thread.Sleep(1000);
        var expectedAfterEq = Uia.ById(window, "DailyClosure_ExpectedTotalText")?.Name ?? string.Empty;
        var actualAfterEq = Uia.ById(window, "DailyClosure_ActualTotalText")?.Name ?? string.Empty;
        var badgeAfterEq = Uia.ById(window, "DailyClosure_DifferenceStatusLabel")?.Name ?? string.Empty;
        var textAfterEq = Uia.ReadAllText(window);
        report.Data["expectedTextAfterEqualize"] = expectedAfterEq;
        report.Data["actualTextAfterEqualize"] = actualAfterEq;
        report.Data["badgeAfterEqualize"] = badgeAfterEq;
        report.Data["uiDeclaredExpectedBsS"] = PosActions.ParseUiNumber(actualAfterEq);
        report.Data["declaredTotalExpectedServerBsS"] = apiExpectedTotal;
        check.Check(Math.Abs(PosActions.ParseUiNumber(actualAfterEq) - declaredPlanBsS) < 0.05m, "Igualar todo populates declared total from native values and clamps negative physical net to zero", $"ui={actualAfterEq} plan={declaredPlanBsS:0.00}");
        check.Check(Math.Abs(closureExpectedDiff) < 0.05m
                ? badgeAfterEq.Contains("cuadrad", StringComparison.OrdinalIgnoreCase)
                : badgeAfterEq.Contains(closureExpectedDiff > 0 ? "Sobrante" : "Faltante", StringComparison.OrdinalIgnoreCase),
            "difference badge reflects equalized declared vs expected", $"badge={badgeAfterEq} diff={closureExpectedDiff:0.00}");
        check.Check(Regex.IsMatch(textAfterEq, @"\$\s*" + Regex.Escape(usdExpectedLiteral)), $"WPF Efectivo USD row displays native USD expected ($ {usdExpectedLiteral})", textAfterEq.Length > 500 ? textAfterEq[..500] : textAfterEq);
        Shot(_ctx, session, report, "3-2-daily-closure-equalized");

        // Confirm closure: confirmation dialog -> server persistence -> success dialog.
        var confirmAgain = Uia.WaitFor(() => { var b = Uia.ById(window, "DailyClosure_ConfirmButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        check.Require(confirmAgain != null, "Confirm closure enabled with equalized declarations");
        Uia.Invoke(confirmAgain!);
        var confirmDialog = FindTopWindowWith(session, "CustomDialog_ConfirmButton", 8000);
        check.Require(confirmDialog != null, "closure confirmation dialog opened");
        Thread.Sleep(500);
        var confirmDialogText = Uia.ReadAllText(confirmDialog!);
        report.Data["confirmDialogText"] = confirmDialogText.Length > 2200 ? confirmDialogText[..2200] : confirmDialogText;
        check.Check(confirmDialogText.Contains("DETALLE POR MÉTODO DE PAGO", StringComparison.OrdinalIgnoreCase) || confirmDialogText.Contains("RESUMEN DE CIERRE DIARIO", StringComparison.OrdinalIgnoreCase), "confirmation dialog shows closure audit summary", confirmDialogText.Length > 300 ? confirmDialogText[..300] : confirmDialogText);
        check.Check(confirmDialogText.Contains("DIFERENCIA NETA", StringComparison.OrdinalIgnoreCase), "confirmation dialog shows net difference line", "");
        Shot(_ctx, session, report, "3-2-confirm-dialog");
        var yesBtn = Uia.ById(confirmDialog!, "CustomDialog_ConfirmButton")?.AsButton();
        if (yesBtn != null) Uia.Invoke(yesBtn);

        var closureSaved = Uia.WaitUntil(() => _ctx.Db.Int("SELECT COUNT(*) FROM \"DailyClosures\"") >= 1, 25000);
        if (!closureSaved)
        {
            var errWin = FindTopWindowWith(session, "CustomDialog_ConfirmButton", 1500);
            var errText = errWin != null ? Uia.ReadAllText(errWin) : "(sin diálogo de error)";
            report.Data["finalClosureError"] = errText;
            Shot(_ctx, session, report, "3-2-final-confirm-error");
            check.Check(false, "DailyClosures row persisted after confirming", errText.Length > 500 ? errText[..500] : errText);
            DismissSimpleDialogs(session, "Aceptar");
            return;
        }
        Thread.Sleep(800);
        var successText = ReadAllWindowTexts(session);
        report.Data["successDialogText"] = successText.Length > 2000 ? successText[..2000] : successText;
        Shot(_ctx, session, report, "3-2-closure-success");
        check.Check(successText.Contains("Cierre diario procesado", StringComparison.OrdinalIgnoreCase) || successText.Contains("Cierre Diario", StringComparison.OrdinalIgnoreCase) || successText.Contains("xito de Cierre", StringComparison.OrdinalIgnoreCase), "success dialog confirms closure processed", successText.Length > 300 ? successText[..300] : successText);
        DismissSimpleDialogs(session, "Aceptar");
        Thread.Sleep(500);
        DismissSimpleDialogs(session, "Entendido");
        Thread.Sleep(1800);
        CloseExtraTopWindows(session);
        Thread.Sleep(500);

        // Verify persisted closure totals & details.
        var closureId = _ctx.Db.Int("SELECT \"Id\" FROM \"DailyClosures\" ORDER BY \"Id\" DESC LIMIT 1");
        var closureTotalExpected = _ctx.Db.Decimal("SELECT \"TotalExpectedBsS\" FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        var closureTotalActual = _ctx.Db.Decimal("SELECT \"TotalActualBsS\" FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        var closureTotalDiff = _ctx.Db.Decimal("SELECT \"TotalDifferenceBsS\" FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        var closureSessionId = _ctx.Db.Int("SELECT \"SessionId\" FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        var closureRate = _ctx.Db.Decimal("SELECT \"ExchangeRate\" FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        report.Data["closureId"] = closureId;
        report.Data["closureTotals"] = new { expected = closureTotalExpected, actual = closureTotalActual, difference = closureTotalDiff, sessionId = closureSessionId, exchangeRate = closureRate };
        check.Check(Math.Abs(closureTotalExpected - apiExpectedTotal) < 0.02m, "persisted closure expected total matches pre-close server totals", $"{closureTotalExpected:0.00} vs {apiExpectedTotal:0.00}");
        check.Check(Math.Abs(closureTotalActual - declaredPlanBsS) < 0.05m, "persisted closure declared total matches equalized non-negative plan", $"{closureTotalActual:0.00} vs {declaredPlanBsS:0.00}");
        check.Check(Math.Abs(closureTotalDiff - closureExpectedDiff) < 0.05m, "persisted closure difference matches declared minus expected", $"{closureTotalDiff:0.00} vs {closureExpectedDiff:0.00}");
        check.Check(closureSessionId == oldSessionId, "closure anchored to closing shift session", $"{closureSessionId} vs {oldSessionId}");
        var detailRows = _ctx.Db.Int("SELECT COUNT(*) FROM \"ClosureDetails\" WHERE \"DailyClosureId\" = @id", ("@id", closureId));
        check.Check(detailRows > 0, "closure detail rows persisted per payment method", detailRows.ToString(CultureInfo.InvariantCulture));
        var bsDetailExpected = _ctx.Db.Decimal("SELECT \"ExpectedAmountBsS\" FROM \"ClosureDetails\" WHERE \"DailyClosureId\" = @id AND \"PaymentMethodId\" = @m", ("@id", closureId), ("@m", bsId));
        var bsDetailActual = _ctx.Db.Decimal("SELECT \"ActualAmountBsS\" FROM \"ClosureDetails\" WHERE \"DailyClosureId\" = @id AND \"PaymentMethodId\" = @m", ("@id", closureId), ("@m", bsId));
        report.Data["closureDetailBsExpected"] = bsDetailExpected;
        report.Data["closureDetailBsActual"] = bsDetailActual;
        check.Check(Math.Abs(bsDetailExpected - dbExpected.GetValueOrDefault(bsId)) < 0.02m, "closure Efectivo Bs.S detail equals independent physical formula", $"{bsDetailExpected:0.00} vs {dbExpected.GetValueOrDefault(bsId):0.00}");
        var bsExpectedDeclared = Math.Max(0m, bsDetailExpected);
        check.Check(Math.Abs(bsDetailActual - bsExpectedDeclared) < 0.05m, "closure Efectivo Bs.S declared clamps negative expected net to zero", $"{bsDetailActual:0.00} vs {bsExpectedDeclared:0.00}");
        var usdDetailExpected = _ctx.Db.Decimal("SELECT COALESCE(\"ExpectedAmountBsS\",0) FROM \"ClosureDetails\" WHERE \"DailyClosureId\" = @id AND \"PaymentMethodId\" = @m", ("@id", closureId), ("@m", usdId));
        var usdDetailActual = _ctx.Db.Decimal("SELECT COALESCE(\"ActualAmountBsS\",0) FROM \"ClosureDetails\" WHERE \"DailyClosureId\" = @id AND \"PaymentMethodId\" = @m", ("@id", closureId), ("@m", usdId));
        report.Data["closureDetailUsd"] = new { expected = usdDetailExpected, actual = usdDetailActual };
        check.Check(Math.Abs(usdDetailExpected - apiExpectedUsd * closureRate) < 0.05m && Math.Abs(usdDetailActual - usdDetailExpected) < 0.05m, "closure Efectivo USD detail reconciles in Bs.S from native USD declaration and count", $"expected={usdDetailExpected:0.00} actual={usdDetailActual:0.00} usd={apiExpectedUsd} rate={closureRate}");
        var usdActualClosing = _ctx.Db.Decimal("SELECT COALESCE(\"ActualClosingBalanceUsd\",0) FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        var usdExpectedClosing = _ctx.Db.Decimal("SELECT COALESCE(\"ExpectedClosingBalanceUsd\",0) FROM \"DailyClosures\" WHERE \"Id\" = @id", ("@id", closureId));
        report.Data["closureUsd"] = new { expected = usdExpectedClosing, actual = usdActualClosing, derivedPhysicalUsd = apiExpectedUsd };
        check.Check(Math.Abs(usdExpectedClosing - expectedUsdClosing) < 0.01m && Math.Abs(usdActualClosing - apiExpectedUsd) < 0.01m, "closure USD count derives from unified physical USD row and expected closing keeps opening float", $"{usdActualClosing}/{usdExpectedClosing} derived={apiExpectedUsd} expectedClosing={expectedUsdClosing}");

        // Post-close WPF Devoluciones card must be visible and itemized (from POST response, before any reload).
        var refundsTitle = Uia.WaitFor(() => Uia.RetryUia(() => Uia.ById(window, "DailyClosure_RefundsTitle")), 4000);
        var refundsVisible = refundsTitle != null;
        var refundsText = refundsVisible ? ReadRefundSectionText(window) : string.Empty;
        report.Data["electronicRefundsUiVisible"] = refundsVisible;
        report.Data["electronicRefundsUiText"] = refundsText.Length > 1200 ? refundsText[..1200] : refundsText;
        Shot(_ctx, session, report, "3-2-daily-closure-after");
        check.Check(refundsVisible && refundsText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(refundsText, @"DEV-\d+", RegexOptions.IgnoreCase), "WPF Devoluciones electrónicas shows Pago Móvil return after closure", refundsVisible ? (refundsText.Length > 400 ? refundsText[..400] : refundsText) : "section not visible after successful closure");
        check.Check(refundsVisible && refundsText.Contains("Devoluciones", StringComparison.OrdinalIgnoreCase) && refundsText.Contains("939,92", StringComparison.OrdinalIgnoreCase), "WPF Devoluciones section shows separated totals and method group after closure", refundsText.Length > 400 ? refundsText[..400] : refundsText);

        // Persisted closure API must return the same separated refunds snapshot.
        var localDateStr = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (byDateStatus, byDateData, _) = api.GetJson("/api/dailyclosure/by-date?date=" + localDateStr);
        var apiRefundSnapshot = ReadRefundsSnapshot(byDateData);
        report.Data["closureByDateStatus"] = byDateStatus;
        report.Data["closureByDateRefunds"] = apiRefundSnapshot.ToData();
        check.Check(byDateStatus == 200, "GET /api/dailyclosure/by-date returns closure after close", byDateStatus.ToString(CultureInfo.InvariantCulture));
        check.Check(Math.Abs(apiRefundSnapshot.TotalBsS - dbRefundTotal) < 0.05m && Math.Abs(apiRefundSnapshot.ElectronicBsS - dbElectronicRefundTotal) < 0.05m && Math.Abs(apiRefundSnapshot.PhysicalBsS - dbPhysicalRefundTotal) < 0.05m, "persisted closure refundsSummary matches shift refunds total", $"total={apiRefundSnapshot.TotalBsS:0.00} electronic={apiRefundSnapshot.ElectronicBsS:0.00} physical={apiRefundSnapshot.PhysicalBsS:0.00}");
        check.Check(apiRefundSnapshot.ItemsText.Contains("DEV-", StringComparison.OrdinalIgnoreCase) && apiRefundSnapshot.ItemsText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase) && apiRefundSnapshot.ItemsText.Contains("654321", StringComparison.OrdinalIgnoreCase), "persisted Report Z refundItems lists DEV Pago Móvil return with reference", apiRefundSnapshot.ItemsText);
        check.Check(apiRefundSnapshot.ByMethodText.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase) && apiRefundSnapshot.ByMethodText.Contains("939,92", StringComparison.OrdinalIgnoreCase), "persisted Report Z refundsByMethod groups Pago Móvil electronic refund", apiRefundSnapshot.ByMethodText);
        var legacyElectronic = string.Empty;
        if (TryProp(byDateData, "electronicRefunds") is { ValueKind: JsonValueKind.Array } legacyArr)
        {
            legacyElectronic = string.Join("|", legacyArr.EnumerateArray().Select(r => r.ToString()));
        }
        report.Data["byDateElectronicRefunds"] = legacyElectronic.Length > 600 ? legacyElectronic[..600] : legacyElectronic;
        check.Check(legacyElectronic.Contains("DEV-", StringComparison.OrdinalIgnoreCase) && legacyElectronic.Contains("Pago Móvil", StringComparison.OrdinalIgnoreCase), "persisted closure keeps legacy electronicRefunds populated", legacyElectronic.Length > 300 ? legacyElectronic[..300] : legacyElectronic);

        // Rollover: old session closed, new session open with zero counters.
        var newSessionId = _ctx.Db.Int("SELECT \"Id\" FROM \"CashDrawerSessions\" WHERE \"Status\" = 0 ORDER BY \"Id\" DESC LIMIT 1");
        var oldStatus = _ctx.Db.Int("SELECT \"Status\" FROM \"CashDrawerSessions\" WHERE \"Id\" = @id", ("@id", oldSessionId));
        var oldClosedAt = _ctx.Db.Scalar("SELECT \"ClosedAt\" FROM \"CashDrawerSessions\" WHERE \"Id\" = @id", ("@id", oldSessionId));
        report.Data["newSessionId"] = newSessionId;
        check.Check(oldStatus == 1 && oldClosedAt != null, "previous shift session closed", oldStatus.ToString(CultureInfo.InvariantCulture));
        check.Check(newSessionId > 0 && newSessionId != oldSessionId, "new shift session opened after closure", newSessionId.ToString(CultureInfo.InvariantCulture));
        var newSessionTx = _ctx.Db.Int("SELECT COUNT(*) FROM \"CashTransactions\" WHERE \"SessionId\" = @id", ("@id", newSessionId));
        var newSessionOpeningTx = _ctx.Db.Int("SELECT COUNT(*) FROM \"CashTransactions\" WHERE \"SessionId\" = @id AND \"Source\" = 0", ("@id", newSessionId));
        report.Data["newSessionCashTransactions"] = newSessionTx;
        report.Data["newSessionOpeningSnapshots"] = newSessionOpeningTx;
        check.Check(newSessionTx == newSessionOpeningTx && newSessionTx <= 3, "new session has zero movement transactions (only opening snapshot)", $"{newSessionTx} total, {newSessionOpeningTx} opening");

        // WPF Cash Drawer must show new session counters at zero.
        session.NavigateTo("Nav_BtnCashDrawer");
        Thread.Sleep(1600);
        var uiRefresh = Uia.WaitFor(() => { var b = Uia.ById(window, "CashDrawer_RefreshButton")?.AsButton(); return b is { IsEnabled: true } ? b : null; }, 5000);
        if (uiRefresh != null) { Uia.Invoke(uiRefresh); Thread.Sleep(1200); }
        var incomeText = Uia.ById(window, "CashDrawer_TotalIncomeText")?.Name ?? string.Empty;
        var expenseText = Uia.ById(window, "CashDrawer_TotalExpenseText")?.Name ?? string.Empty;
        var balanceText = Uia.ById(window, "CashDrawer_BalanceText")?.Name ?? string.Empty;
        report.Data["cashDrawerAfterClosure"] = new { incomeText, expenseText, balanceText };
        check.Check(PosActions.ParseUiNumber(incomeText) == 0m, "Cash Drawer income counter is zero in new session", incomeText);
        check.Check(PosActions.ParseUiNumber(expenseText) == 0m, "Cash Drawer expense counter is zero in new session", expenseText);
        check.Check(!string.IsNullOrWhiteSpace(balanceText), "Cash Drawer balance rendered for new session", balanceText);
        Shot(_ctx, session, report, "3-2-new-session-cashdrawer");

        // Re-open Daily Closure: expected totals reload clean after closing shift.
        session.NavigateTo("Nav_BtnDailyClosure");
        Thread.Sleep(2200);
        var afterText = Uia.ReadAllText(window);
        report.Data["dailyClosureAfterTextSample"] = afterText.Length > 1400 ? afterText[..1400] : afterText;
        var expectedAfter = Uia.ById(window, "DailyClosure_ExpectedTotalText")?.Name ?? string.Empty;
        report.Data["expectedTextAfterClosure"] = expectedAfter;
        Shot(_ctx, session, report, "3-2-daily-closure-after-reload");
        var hasNoMethods = afterText.Contains("Sin métodos", StringComparison.OrdinalIgnoreCase) || afterText.Contains("Sin m", StringComparison.OrdinalIgnoreCase) || PosActions.ParseUiNumber(expectedAfter) == 0m;
        check.Check(hasNoMethods, "Daily Closure shows zero/empty expected totals after closing shift", $"{expectedAfter} | {afterText.Length}");

        AssertNoErrorDialogs(session, check, "daily closure");
    }

    private sealed class RefundsSnapshotView
    {
        public decimal TotalBsS { get; set; }
        public decimal TotalUsd { get; set; }
        public decimal PhysicalBsS { get; set; }
        public decimal ElectronicBsS { get; set; }
        public string ByMethodText { get; set; } = string.Empty;
        public string ItemsText { get; set; } = string.Empty;

        public object ToData() => new { totalBsS = TotalBsS, totalUsd = TotalUsd, physicalBsS = PhysicalBsS, electronicBsS = ElectronicBsS, byMethod = ByMethodText, items = ItemsText };
    }

    private static string ReadRefundSectionText(AutomationElement window)
    {
        try
        {
            var title = Uia.ById(window, "DailyClosure_RefundsTitle");
            if (title == null) return string.Empty;
            var best = string.Empty;
            AutomationElement? current = title;
            for (int i = 0; i < 8 && current != null; i++)
            {
                var text = Uia.ReadAllText(current);
                if (text.Length > best.Length) best = text;
                if (text.Contains("DEV-", StringComparison.OrdinalIgnoreCase) && text.Contains("939,92", StringComparison.OrdinalIgnoreCase))
                {
                    return text;
                }
                current = current.Parent;
            }
            return best;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static JsonElement? TryProp(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) return prop.Value;
        }
        return null;
    }

    private static decimal PropDecimal(JsonElement element, string name, decimal fallback = 0m)
    {
        var value = TryProp(element, name);
        if (value is { ValueKind: JsonValueKind.Number } number && number.TryGetDecimal(out var parsed)) return parsed;
        if (value is { ValueKind: JsonValueKind.String } str && decimal.TryParse(str.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedStr)) return parsedStr;
        return fallback;
    }

    private static bool PropBool(JsonElement element, string name, bool fallback = false)
    {
        var value = TryProp(element, name);
        if (value is { ValueKind: JsonValueKind.True }) return true;
        if (value is { ValueKind: JsonValueKind.False }) return false;
        if (value is { ValueKind: JsonValueKind.String } str && bool.TryParse(str.GetString(), out var parsed)) return parsed;
        return fallback;
    }

    private static string FormatEsNumber(decimal value) => value.ToString("#,##0.00", CultureInfo.GetCultureInfo("es-VE"));

    private static string DescribeRefundMethods(JsonElement? methods)
    {
        if (methods is not { ValueKind: JsonValueKind.Array } arr) return string.Empty;
        var parts = new List<string>();
        foreach (var m in arr.EnumerateArray())
        {
            var name = m.GetString("paymentMethodName") ?? string.Empty;
            var curr = m.GetString("currencyCode") ?? string.Empty;
            var total = PropDecimal(m, "totalBsS");
            var totalUsd = PropDecimal(m, "totalUsd");
            var physical = PropBool(m, "isPhysicalCash");
            parts.Add($"{name}|{curr}|{FormatEsNumber(total)}|{totalUsd.ToString("0.00", CultureInfo.InvariantCulture)}|{(physical ? "physical" : "electronic")}|{PropDecimal(m, "count")}");
        }
        return string.Join(" ; ", parts);
    }

    private static string DescribeRefundItems(JsonElement? items)
    {
        if (items is not { ValueKind: JsonValueKind.Array } arr) return string.Empty;
        var parts = new List<string>();
        foreach (var it in arr.EnumerateArray())
        {
            var rn = it.GetString("returnNumber") ?? string.Empty;
            var mn = it.GetString("paymentMethodName") ?? string.Empty;
            var rf = it.GetString("referenceNumber") ?? string.Empty;
            var amount = PropDecimal(it, "amountBsS");
            var amountUsd = PropDecimal(it, "amountUsd");
            var physical = PropBool(it, "isPhysicalCash");
            parts.Add($"{rn}|{mn}|{FormatEsNumber(amount)}|{amountUsd.ToString("0.00", CultureInfo.InvariantCulture)}|{rf}|{(physical ? "physical" : "electronic")}");
        }
        return string.Join(" ; ", parts);
    }

    private static RefundsSnapshotView ReadRefundsSnapshot(JsonElement root)
    {
        var view = new RefundsSnapshotView();
        if (TryProp(root, "refundsSummary") is { ValueKind: JsonValueKind.Object } summary)
        {
            view.TotalBsS = PropDecimal(summary, "totalRefundsBsS");
            view.TotalUsd = PropDecimal(summary, "totalRefundsUsd");
            view.PhysicalBsS = PropDecimal(summary, "physicalRefundsBsS");
            view.ElectronicBsS = PropDecimal(summary, "electronicRefundsBsS");
            view.ByMethodText = DescribeRefundMethods(TryProp(summary, "byMethod"));
            view.ItemsText = DescribeRefundItems(TryProp(summary, "items"));
        }
        if (string.IsNullOrEmpty(view.ByMethodText)) view.ByMethodText = DescribeRefundMethods(TryProp(root, "refundsByMethod"));
        if (string.IsNullOrEmpty(view.ItemsText)) view.ItemsText = DescribeRefundItems(TryProp(root, "refundItems"));
        return view;
    }

    private Button? FindButtonWithText(AutomationElement root, string textFragment, int timeoutMs = 5000)
    {
        return Uia.WaitFor(() => Uia.RetryUia(() =>
            root.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                .Select(b => b.AsButton())
                .FirstOrDefault(b => b.IsEnabled && !b.Properties.IsOffscreen.ValueOrDefault
                    && ((b.Name ?? string.Empty).Contains(textFragment, StringComparison.OrdinalIgnoreCase)
                        || b.FindAllDescendants(cf => cf.ByControlType(ControlType.Text))
                            .Any(t => (t.Name ?? string.Empty).Contains(textFragment, StringComparison.OrdinalIgnoreCase))))), timeoutMs);
    }

    private static void TypeCurrencyIntoClosureRow(TextBox box, decimal value)
    {
        try { box.Focus(); } catch { }
        Thread.Sleep(200);
        try { Keyboard.Press(VirtualKeyShort.DELETE); } catch { }
        Thread.Sleep(150);
        var cents = (long)Math.Round(value * 100m, MidpointRounding.AwayFromZero);
        if (cents > 0)
        {
            // NumericCalculatorBehavior shifts digits from cents: typing "1169900" yields 11699.00.
            Keyboard.Type(cents.ToString(CultureInfo.InvariantCulture));
            Thread.Sleep(350);
        }
    }

    private TextBox? FindClosureRowTextBox(WpfSession session, AutomationElement window, string methodName)
    {
        return Uia.WaitFor(() => Uia.RetryUia(() =>
        {
            var labels = window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text));
            foreach (var label in labels)
            {
                if (!string.Equals((label.Name ?? string.Empty).Trim(), methodName, StringComparison.OrdinalIgnoreCase)) continue;
                AutomationElement? current = label;
                for (int i = 0; i < 10 && current != null; i++)
                {
                    current = current.Parent;
                    if (current == null) break;
                    AutomationElement[] edits;
                    try { edits = current.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit)); }
                    catch { break; }
                    if (edits.Length == 1)
                    {
                        var hasEqualizeButton = current.FindAllDescendants(cf => cf.ByControlType(ControlType.Button))
                            .Any(b => string.Equals((b.Name ?? string.Empty).Trim(), "=", StringComparison.Ordinal));
                        if (hasEqualizeButton) return edits[0].AsTextBox();
                    }
                    if (edits.Length > 1) break;
                }
            }
            return null;
        }), 5000);
    }

    private Dictionary<int, decimal> ComputeExpectedTotalsByMethod(DateTime startUtc, DateTime endUtc, int bsMethodId, int usdMethodId)
    {
        var sql = @"
WITH w AS (SELECT @start::timestamptz AS s, @end::timestamptz AS e),
parts AS (
  SELECT sp.""PaymentMethodId"" AS mid, sp.""AmountBsS"" AS amt
  FROM ""SalePayments"" sp JOIN ""Sales"" sa ON sa.""Id"" = sp.""SaleId"", w
  WHERE sp.""PaymentMethodId"" IS NOT NULL AND sp.""CreatedAt"" >= w.s AND sp.""CreatedAt"" < w.e
  UNION ALL
  SELECT rp.""PaymentMethodId"", rp.""AmountBsS""
  FROM ""ReceivablePayments"" rp, w
  WHERE rp.""PaymentMethodId"" IS NOT NULL AND rp.""ReceivedAtUtc"" >= w.s AND rp.""ReceivedAtUtc"" < w.e
    AND (rp.""IsVoided"" = false OR rp.""CashTransactionId"" IS NOT NULL OR rp.""VoidedAtUtc"" >= w.e)
  UNION ALL
  SELECT ct.""PaymentMethodId"", ct.""AmountLocal""
  FROM ""CashTransactions"" ct, w
  WHERE ct.""IsPhysicalCash"" = false AND ct.""PaymentMethodId"" IS NOT NULL
    AND ct.""Source"" = 11 AND ct.""Type"" = 0
    AND ct.""TransactionTime"" >= w.s AND ct.""TransactionTime"" < w.e
  UNION ALL
  SELECT COALESCE(ct.""PaymentMethodId"", @bsId), CASE WHEN ct.""Type"" = 1 THEN -ct.""AmountLocal"" ELSE ct.""AmountLocal"" END
  FROM ""CashTransactions"" ct, w
  WHERE ct.""IsPhysicalCash"" = true
    AND ct.""Source"" NOT IN (0, 4, 7, 9, 10)
    AND NOT (ct.""Source"" = 1 AND ct.""Type"" = 0)
    AND ct.""TransactionTime"" >= w.s AND ct.""TransactionTime"" < w.e
  UNION ALL
  SELECT CASE WHEN pce.""Currency"" = 1 THEN @usdId ELSE @bsId END, -pce.""AmountBsS""
  FROM ""PettyCashExpenses"" pce, w
  WHERE pce.""Status"" = 0 AND pce.""CreatedAtUtc"" >= w.s AND pce.""CreatedAtUtc"" < w.e
)
SELECT CAST(mid AS text), CAST(COALESCE(SUM(amt), 0) AS text) FROM parts GROUP BY mid;";
        var rows = _ctx.Db.Rows(sql, ("@start", startUtc), ("@end", endUtc), ("@bsId", bsMethodId), ("@usdId", usdMethodId));
        var result = new Dictionary<int, decimal>();
        foreach (var row in rows)
        {
            if (row.Length >= 2 && int.TryParse(row[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mid)
                && decimal.TryParse(row[1], NumberStyles.Number, CultureInfo.InvariantCulture, out var amt))
            {
                result[mid] = amt;
            }
        }
        return result;
    }

    private static void ensureSearchEmpty(WpfSession session)
    {
        try
        {
            var s = Uia.ById(session.MainWindow!, "Pos_SearchInput")?.AsTextBox();
            if (s != null && !string.IsNullOrEmpty(s.Text)) s.Text = string.Empty;
        }
        catch { }
    }
}
