using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Enterprise presentation contract for 47-estado-cuenta: full-bleed header/KPI/content/footer
/// bands, dynamic dual-currency labels, unclipped dates, status pills and the Single/Dual split.
/// No credit math, DTO or converter behavior is exercised here.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public sealed class CreditStatementDialogUiTests
{
    [Fact]
    public void Header_UsesEnterpriseCasingBadgeAndStatusPill()
    {
        var source = ReadView();

        Assert.Contains("Text=\"Estado de cuenta del cliente\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Estado de Cuenta del Cliente", source, StringComparison.Ordinal);
        Assert.Contains("Kind=\"FileAccountOutline\"", source, StringComparison.Ordinal);
        Assert.Contains("Width=\"36\" Height=\"36\" CornerRadius=\"9\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F5F3FF\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#DDD6FE\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#6D28D9\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,14\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,0,0,1\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding StatusLabel", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsStatusActive}\"", source, StringComparison.Ordinal);
        Assert.Contains("#ECFDF5", source, StringComparison.Ordinal);
        Assert.Contains("#047857", source, StringComparison.Ordinal);
        Assert.Contains("#FEF2F2", source, StringComparison.Ordinal);
        Assert.Contains("#B91C1C", source, StringComparison.Ordinal);
    }

    [Fact]
    public void HeaderRatePill_UsesHouseNumberFormattingInsteadOfProcessCulture()
    {
        var source = ReadView();

        Assert.Contains("x:Name=\"HeaderRatePill\"", source, StringComparison.Ordinal);
        Assert.Contains("{Binding TodayRateDisplay", source, StringComparison.Ordinal);
        Assert.Contains(
            "TodayRateDisplay => CurrencyDisplay.Number(TodayRate, 2)",
            File.ReadAllText(ResolveRepoFile("Desktop.Client.Core", "ViewModels", "CreditStatementDialogViewModel.cs")),
            StringComparison.Ordinal);
        Assert.Contains("Path=LocalCurrencyDisplayCode", source, StringComparison.Ordinal);
        Assert.Contains("Path=PrimaryCurrencyDisplayCode", source, StringComparison.Ordinal);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ObligationsTable_DeclaresUppercaseColumnsStatusPillAndFullDates()
    {
        var source = ReadView();

        Assert.Contains("Header=\"FACTURA\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"EMISIÓN\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"VENCIMIENTO\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"ESTADO\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding Data.ReceivablesBalanceHeader, Source={StaticResource StatementProxy}}\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding Data.ReceivablesBalanceTodayHeader, Source={StaticResource StatementProxy}}\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IssuedAtUtc, StringFormat='{}{0:dd/MM/yyyy}'}\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding DueDateUtc, StringFormat='{}{0:dd/MM/yyyy}'}\"", source, StringComparison.Ordinal);
        Assert.Contains("<DataGridTemplateColumn Header=\"ESTADO\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"9\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding IsOverdue}\" Value=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding Status}\" Value=\"Vencida\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding Status}\" Value=\"Parcial\"", source, StringComparison.Ordinal);
        Assert.Contains("Background\" Value=\"#FFFBEB\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground\" Value=\"#B45309\"", source, StringComparison.Ordinal);
        Assert.Contains("Background\" Value=\"#F1F5F9\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground\" Value=\"#475569\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PaymentsTable_DeclaresExactlyTheSixApprovedColumnsAndFullDate()
    {
        var source = ReadView();

        Assert.Contains("Header=\"FECHA\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"MÉTODO\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding Data.PaymentsAmountPrimaryHeader, Source={StaticResource StatementProxy}}\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding Data.PaymentsAmountLocalHeader, Source={StaticResource StatementProxy}}\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"TASA\"", source, StringComparison.Ordinal);
        Assert.Contains("Header=\"{Binding Data.PaymentsFxHeader, Source={StaticResource StatementProxy}}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Header=\"REFERENCIA\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Binding=\"{Binding ReferenceNumber}\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding ReceivedAtDisplay}\"", source, StringComparison.Ordinal);
        Assert.Contains("MinWidth=\"150\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Tables_UseOnlyStarColumnWidthsAndDisableHorizontalScrolling()
    {
        var source = ReadView();
        var columns = Regex.Matches(
            source,
            "<(?:DataGridTextColumn|DataGridTemplateColumn)\\b[^>]*?Width=\"([^\"]+)\"",
            RegexOptions.Singleline);

        Assert.Equal(12, columns.Count);
        foreach (System.Text.RegularExpressions.Match column in columns)
        {
            Assert.EndsWith("*", column.Groups[1].Value, StringComparison.Ordinal);
        }

        Assert.Equal(2, Regex.Matches(source, "ScrollViewer.HorizontalScrollBarVisibility=\"Disabled\"").Count);
    }

    [Fact]
    public void Footer_UsesCleanPrimaryClauseAndSecondaryCloseButton()
    {
        var source = ReadView();

        Assert.DoesNotContain("FontStyle=\"Italic\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"El saldo se mantiene en \"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\" el equivalente en \"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\" es una proyección a la tasa del día.\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,1,0,0\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cerrar\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Content=\"CERRAR\"", source, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding CloseCommand}\"", source, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CreditStatement_CloseButton\"", source, StringComparison.Ordinal);
        Assert.Contains("Height\" Value=\"36\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding\" Value=\"18,0\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush\" Value=\"#94A3B8\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground\" Value=\"#334155\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#F1F5F9\"", source, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlinedButton", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewModel_AddsOnlyReadOnlyPresentationProperties()
    {
        var previousFormat = CurrencyDisplay.Current;
        CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
        CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S"
        });
        try
        {
            var rateProperty = typeof(CreditStatementDialogViewModel).GetProperty("TodayRateDisplay");
            var activeProperty = typeof(CreditStatementDialogViewModel).GetProperty("IsStatusActive");
            var balanceHeaderProperty = typeof(CreditStatementDialogViewModel).GetProperty("ReceivablesBalanceHeader");
            var todayHeaderProperty = typeof(CreditStatementDialogViewModel).GetProperty("ReceivablesBalanceTodayHeader");
            var primaryAmountHeaderProperty = typeof(CreditStatementDialogViewModel).GetProperty("PaymentsAmountPrimaryHeader");
            var localAmountHeaderProperty = typeof(CreditStatementDialogViewModel).GetProperty("PaymentsAmountLocalHeader");
            var fxHeaderProperty = typeof(CreditStatementDialogViewModel).GetProperty("PaymentsFxHeader");

            Assert.NotNull(rateProperty);
            Assert.NotNull(activeProperty);
            Assert.NotNull(balanceHeaderProperty);
            Assert.NotNull(todayHeaderProperty);
            Assert.NotNull(primaryAmountHeaderProperty);
            Assert.NotNull(localAmountHeaderProperty);
            Assert.NotNull(fxHeaderProperty);
            Assert.True(rateProperty!.CanRead && !rateProperty.CanWrite);
            Assert.True(activeProperty!.CanRead && !activeProperty.CanWrite);
            Assert.True(balanceHeaderProperty!.CanRead && !balanceHeaderProperty.CanWrite);

            using var active = CreateViewModel(CreditStatus.Active);
            using var blocked = CreateViewModel(CreditStatus.ManuallyBlocked);

            Assert.Equal("50,00", rateProperty.GetValue(active));
            Assert.Equal(true, activeProperty.GetValue(active));
            Assert.Equal(false, activeProperty.GetValue(blocked));
            Assert.Equal("SALDO USD", balanceHeaderProperty.GetValue(active));
            Assert.Equal("SALDO HOY Bs.S", todayHeaderProperty!.GetValue(active));
            Assert.Equal("MONTO USD", primaryAmountHeaderProperty!.GetValue(active));
            Assert.Equal("Bs.S COBRADOS", localAmountHeaderProperty!.GetValue(active));
            Assert.Equal("DIFERENCIAL Bs.S", fxHeaderProperty!.GetValue(active));
        }
        finally
        {
            CurrencyDisplay.SetMonetaryProfile(null);
            CurrencyDisplay.Current = previousFormat;
        }
    }

    [Fact]
    public void Dialog_RefreshesRateAndDualVisibilityForDualAndSingleProfiles()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var previousFormat = CurrencyDisplay.Current;
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
                CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Dual,
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    SecondaryCurrencyCode = "VES",
                    SecondaryCurrencySymbol = "Bs.S"
                });

                using var vm = CreateViewModel(CreditStatus.Active);
                var dialog = new CreditStatementDialog { DataContext = vm };
                dialog.Measure(new Size(820, 620));
                dialog.Arrange(new Rect(0, 0, 820, 620));
                dialog.UpdateLayout();

                var receivables = FindByAutomationId<DataGrid>(dialog, "CreditStatement_ReceivablesGrid");
                var payments = FindByAutomationId<DataGrid>(dialog, "CreditStatement_PaymentsGrid");

                AssertFullDateFits(receivables, columnIndex: 1);
                AssertFullDateFits(receivables, columnIndex: 2);

                var ratePill = Assert.IsType<Border>(dialog.FindName("HeaderRatePill"));
                var localKpiCard = Assert.IsType<Border>(dialog.FindName("LocalKpiCard"));

                Assert.Equal(Visibility.Visible, ratePill.Visibility);
                Assert.Equal(
                    "Tasa del día: 50,00 Bs.S / USD",
                    string.Concat(Assert.IsType<TextBlock>(ratePill.Child).Inlines.OfType<Run>().Select(run => run.Text)));
                Assert.Equal(Visibility.Visible, localKpiCard.Visibility);
                Assert.Equal(Visibility.Visible, receivables.Columns[4].Visibility);
                Assert.Equal(Visibility.Visible, payments.Columns[3].Visibility);

                CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Single,
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$"
                });
                dialog.UpdateLayout();

                Assert.Equal(Visibility.Collapsed, ratePill.Visibility);
                Assert.Equal(Visibility.Collapsed, localKpiCard.Visibility);
                Assert.Equal(Visibility.Collapsed, receivables.Columns[4].Visibility);
                Assert.Equal(Visibility.Collapsed, payments.Columns[3].Visibility);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                CurrencyDisplay.SetMonetaryProfile(null);
                CurrencyDisplay.Current = previousFormat;
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }
    }

    [Fact]
    public void Tables_FillViewportAndRenderCompleteDynamicHeaders()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var previousFormat = CurrencyDisplay.Current;
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
                CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
                {
                    Mode = MonetaryMode.Dual,
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    SecondaryCurrencyCode = "VES",
                    SecondaryCurrencySymbol = "Bs.S"
                });

                using var vm = CreateViewModel(CreditStatus.Active);
                var dialog = new CreditStatementDialog { DataContext = vm };
                dialog.Measure(new Size(820, 620));
                dialog.Arrange(new Rect(0, 0, 820, 620));
                dialog.UpdateLayout();
                PumpDispatcher();
                dialog.UpdateLayout();

                var receivables = FindByAutomationId<DataGrid>(dialog, "CreditStatement_ReceivablesGrid");
                var payments = FindByAutomationId<DataGrid>(dialog, "CreditStatement_PaymentsGrid");

                Assert.Equal(6, receivables.Columns.Count);
                Assert.Equal(6, payments.Columns.Count);

                AssertColumnsFillViewport(receivables);
                AssertColumnsFillViewport(payments);

                var receivableHeaders = HeaderTexts(receivables);
                Assert.Contains(receivableHeaders, text => text.Contains("SALDO ", StringComparison.Ordinal));
                Assert.Contains(receivableHeaders, text => text.Contains("SALDO HOY ", StringComparison.Ordinal));
                Assert.DoesNotContain(receivableHeaders, text => text is "$" or "Bs.S");

                var paymentHeaders = HeaderTexts(payments);
                Assert.Contains(paymentHeaders, text => text.Contains("MONTO ", StringComparison.Ordinal));
                Assert.Contains(paymentHeaders, text => text.Contains("COBRADOS", StringComparison.Ordinal));
                Assert.Contains(paymentHeaders, text => text.Contains("DIFERENCIAL ", StringComparison.Ordinal));
                Assert.DoesNotContain(paymentHeaders, text => text.Contains("REFERENCIA", StringComparison.Ordinal));

                AssertHeadersNotTruncated(receivables);
                AssertHeadersNotTruncated(payments);
                AssertFullDateFits(receivables, columnIndex: 2);
                AssertCellTextFits(payments, columnIndex: 2);
                AssertCellTextFits(payments, columnIndex: 3);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                CurrencyDisplay.SetMonetaryProfile(null);
                CurrencyDisplay.Current = previousFormat;
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }
    }

    private static void AssertColumnsFillViewport(DataGrid grid)
    {
        grid.UpdateLayout();
        var viewer = Assert.IsType<ScrollViewer>(FindVisual<ScrollViewer>(grid));
        var columnsWidth = grid.Columns.Sum(column => column.ActualWidth);

        Assert.True(viewer.ViewportWidth > 0, "El viewport del DataGrid no se midió.");
        Assert.True(
            Math.Abs(columnsWidth - viewer.ViewportWidth) <= 1.5,
            $"Las columnas no llenan el viewport: columnas={columnsWidth:0.#}, viewport={viewer.ViewportWidth:0.#}, " +
            $"gridAttached={ScrollViewer.GetHorizontalScrollBarVisibility(grid)}, viewerVisibility={viewer.HorizontalScrollBarVisibility}, " +
            $"extent={viewer.ExtentWidth:0.#}, actual={viewer.ActualWidth:0.#}, gridActual={grid.ActualWidth:0.#}.");
    }

    private static string[] HeaderTexts(DataGrid grid)
    {
        grid.UpdateLayout();
        return FindAll<DataGridColumnHeader>(grid)
            .Where(header => header.Column is not null)
            .Select(header => string.Concat(FindAll<TextBlock>(header).Select(text => text.Text)))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToArray();
    }

    private static void AssertHeadersNotTruncated(DataGrid grid)
    {
        grid.UpdateLayout();
        var headers = FindAll<DataGridColumnHeader>(grid)
            .Where(header => header.Column is not null)
            .ToArray();

        Assert.Equal(grid.Columns.Count, headers.Length);
        foreach (var header in headers)
        {
            var text = Assert.IsType<TextBlock>(FindAll<TextBlock>(header).First());
            var available = header.ActualWidth - header.Padding.Left - header.Padding.Right;
            var formatted = FormatText(text, text.Text);

            Assert.True(
                available + 0.5 >= formatted.WidthIncludingTrailingWhitespace,
                $"El encabezado '{text.Text}' no cabe: columna={header.ActualWidth:0.#}, disponible={available:0.#}, texto={formatted.WidthIncludingTrailingWhitespace:0.#}.");
        }
    }

    private static void AssertCellTextFits(DataGrid grid, int columnIndex)
    {
        grid.UpdateLayout();
        var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
        var cells = Assert.IsType<DataGridCellsPresenter>(FindVisual<DataGridCellsPresenter>(row));
        var cell = Assert.IsType<DataGridCell>(cells.ItemContainerGenerator.ContainerFromIndex(columnIndex));
        var text = Assert.IsType<TextBlock>(cell.Content);
        var available = grid.Columns[columnIndex].ActualWidth - cell.Padding.Left - cell.Padding.Right;
        var formatted = FormatText(text, text.Text);

        Assert.True(
            available + 0.5 >= formatted.WidthIncludingTrailingWhitespace,
            $"El valor '{text.Text}' no cabe: columna={grid.Columns[columnIndex].ActualWidth:0.#}, disponible={available:0.#}, texto={formatted.WidthIncludingTrailingWhitespace:0.#}.");
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static FormattedText FormatText(TextBlock text, string value) =>
        new(
            value,
            CultureInfo.GetCultureInfo("es-VE"),
            FlowDirection.LeftToRight,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
            text.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(text).PixelsPerDip);

    private static void AssertFullDateFits(DataGrid grid, int columnIndex)
    {
        grid.UpdateLayout();
        var row = Assert.IsType<DataGridRow>(grid.ItemContainerGenerator.ContainerFromIndex(0));
        var cells = Assert.IsType<DataGridCellsPresenter>(FindVisual<DataGridCellsPresenter>(row));
        var cell = Assert.IsType<DataGridCell>(cells.ItemContainerGenerator.ContainerFromIndex(columnIndex));
        var text = Assert.IsType<TextBlock>(cell.Content);
        var padding = cell.Padding;
        var contentWidth = grid.Columns[columnIndex].ActualWidth - padding.Left - padding.Right;
        var formatted = new FormattedText(
            "28/11/2026",
            CultureInfo.GetCultureInfo("es-VE"),
            FlowDirection.LeftToRight,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
            text.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(text).PixelsPerDip);

        Assert.True(
            contentWidth >= formatted.WidthIncludingTrailingWhitespace,
            $"La fecha completa no cabe: columna={grid.Columns[columnIndex].ActualWidth:0.#}, padding={padding.Left:0.#}/{padding.Right:0.#}, disponible={contentWidth:0.#}, texto={formatted.WidthIncludingTrailingWhitespace:0.#}, fontSize={text.FontSize:0.#}.");
    }

    private static T FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
    {
        foreach (var candidate in FindAll<T>(root))
        {
            if (AutomationProperties.GetAutomationId(candidate) == automationId)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"No se encontró el control '{automationId}'.");
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var candidate in FindAll<T>(root))
        {
            return candidate;
        }

        return null;
    }

    private static System.Collections.Generic.IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
        {
            yield return match;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in FindAll<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return child;
            }
        }
    }

    private static CreditStatementDialogViewModel CreateViewModel(CreditStatus status)
    {
        var statement = new CreditStatementClientDto
        {
            Profile = new CreditProfileClientDto
            {
                CustomerId = 7,
                CustomerName = "María Rodríguez",
                IsActive = status == CreditStatus.Active,
                IsCreditEnabled = status == CreditStatus.Active,
                Status = status,
                CurrentDebtUSD = 60m,
                AvailableCreditUSD = 240m,
                UtilizationPercent = 20m
            },
            TodayRate = 50m,
            CurrentDebtTodayBsS = 3000m,
            Receivables =
            {
                new CreditStatementReceivableClientDto
                {
                    ReceivableId = 10,
                    SaleId = 1,
                    InvoiceNumber = 42,
                    BalanceUSD = 60m,
                    BalanceTodayBsS = 3000m,
                    IssuedAtUtc = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc),
                    DueDateUtc = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc),
                    Status = "Parcial"
                }
            },
            Payments =
            {
                new CreditStatementPaymentClientDto
                {
                    PaymentId = 1,
                    AmountUSD = 40m,
                    AmountBsS = 2000m,
                    PaymentRate = 50m,
                    FxDifferenceBsS = 0m,
                    ReceivedAtUtc = new DateTime(2026, 12, 7, 18, 15, 0, DateTimeKind.Utc),
                    PaymentMethodName = "Pago Móvil",
                    ReferenceNumber = "123456789"
                }
            }
        };

        return new CreditStatementDialogViewModel(statement, new Mock<IDialogService>().Object);
    }

    private static string ReadView() => File.ReadAllText(ResolveRepoFile("Desktop.Client", "Views", "CreditStatementDialog.xaml"));

    private static string ResolveRepoFile(params string[] parts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(new[] { current.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró {Path.Combine(parts)}.");
    }
}
