using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using CommunityToolkit.Mvvm.Input;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Desktop.Client.Views.Shared;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class OrderDetailSlideOverControlTests
{
    [Fact]
    public void DualCurrencyRows_WhenProfileIsSingle_AreHiddenAndRestoredInDual()
    {
        RunSta(() =>
        {
            var control = new OrderDetailSlideOverControl
            {
                IsOpen = true,
                Model = new OrderDetailDrawerModel { IsDualCurrency = false }
            };

            control.Measure(new Size(600, 800));
            control.Arrange(new Rect(0, 0, 600, 800));
            control.UpdateLayout();

            var metadata = Assert.IsType<TextBlock>(control.FindName("SummaryRow"));
            var secondaryRow = Assert.IsType<TextBlock>(control.FindName("SecondaryTotalRow"));
            Assert.Equal(Visibility.Collapsed, metadata.Visibility);
            Assert.Equal(Visibility.Collapsed, secondaryRow.Visibility);

            control.Model = new OrderDetailDrawerModel
            {
                IsDualCurrency = true,
                RateLabel = "Tasa aplicada",
                RateFormatted = "1 USD = 60,00 Bs.S"
            };
            control.UpdateLayout();

            Assert.Equal(Visibility.Visible, metadata.Visibility);
            Assert.Equal(Visibility.Visible, secondaryRow.Visibility);
            Assert.Contains("Tasa aplicada", metadata.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void OptionalSlots_ToggleBetweenDefaultAndSpecializedBodyAndWidth()
    {
        RunSta(() =>
        {
            var control = new OrderDetailSlideOverControl
            {
                IsOpen = true,
                Model = new OrderDetailDrawerModel
                {
                    IsDualCurrency = true,
                    ShowRateRow = false,
                    SummaryLabel = "Pendiente por entregar",
                    SummaryValue = "1 producto · 1 unidad",
                    RateFormatted = string.Empty
                }
            };

            control.Measure(new Size(1280, 820));
            control.Arrange(new Rect(0, 0, 1280, 820));
            control.UpdateLayout();

            var drawerPanel = Assert.IsType<Border>(control.FindName("DrawerPanel"));
            var defaultBody = Assert.IsType<StackPanel>(control.FindName("DefaultBodyPanel"));
            var customBody = Assert.IsType<ContentPresenter>(control.FindName("CustomBodyPresenter"));
            var summaryRow = Assert.IsType<TextBlock>(control.FindName("SummaryRow"));

            Assert.Equal(720d, drawerPanel.Width);
            Assert.Equal(Visibility.Visible, defaultBody.Visibility);
            Assert.Equal(Visibility.Collapsed, customBody.Visibility);
            Assert.Equal(Visibility.Visible, summaryRow.Visibility);
            Assert.Contains("Pendiente por entregar", summaryRow.Text, StringComparison.Ordinal);

            control.DrawerWidth = 580d;
            control.BodyContent = new TextBlock { Text = "Custodia especializada" };
            control.OperatorActionContent = new Button { Content = "Copiar" };
            control.UpdateLayout();

            Assert.Equal(580d, drawerPanel.Width);
            Assert.Equal(Visibility.Collapsed, defaultBody.Visibility);
            Assert.Equal(Visibility.Visible, customBody.Visibility);
        });
    }

    [Fact]
    public void Modal_IsCenteredFixedHeightAt1366And1920()
    {
        RunSta(() =>
        {
            var control = new OrderDetailSlideOverControl { IsOpen = true, Model = SampleModel(2) };
            control.Measure(new Size(1366, 768));
            control.Arrange(new Rect(0, 0, 1366, 768));
            control.UpdateLayout();

            var panel = Assert.IsType<Border>(control.FindName("DrawerPanel"));
            Assert.Equal(HorizontalAlignment.Center, panel.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Center, panel.VerticalAlignment);
            Assert.Equal(new CornerRadius(14), panel.CornerRadius);
            Assert.Equal(new Thickness(1), panel.BorderThickness);
            Assert.Equal(720d, panel.ActualWidth);
            Assert.True(Math.Abs(panel.MaxHeight - (768d * 0.85d)) < 0.6d, $"MaxHeight={panel.MaxHeight}");
            Assert.Equal(panel.MaxHeight, panel.MinHeight);
            Assert.True(
                Math.Abs(panel.ActualHeight - (768d * 0.85d)) < 1.5d,
                $"ActualHeight={panel.ActualHeight} (height must always equal the 85% cap, even for short orders)");
            var origin = panel.TranslatePoint(new Point(0, 0), control);
            Assert.True(Math.Abs(origin.X - ((1366d - panel.ActualWidth) / 2d)) < 1.5d, $"X={origin.X}");
            Assert.True(Math.Abs(origin.Y - ((768d - panel.ActualHeight) / 2d)) < 15d, $"Y={origin.Y} H={panel.ActualHeight}");

            var close = Assert.IsType<Button>(control.FindName("CloseFooterButton"));
            Assert.Equal(36d, close.Height);
            Assert.True(close.MinWidth >= 88d, $"MinWidth={close.MinWidth}");
            Assert.True(close.Padding.Left >= 20d, $"Padding.Left={close.Padding.Left}");

            var texts = EnumerateDescendants(control).OfType<TextBlock>().ToList();
            Assert.Contains(texts, text => text.Text == "ATENDIDO POR");
            var subtotals = texts
                .Where(text => text.Text == "Bs.S 100,00" && text.FontWeight == FontWeights.Bold)
                .ToList();
            Assert.True(subtotals.Count >= 2, $"bold subtotals found={subtotals.Count}");
            Assert.All(subtotals, text => Assert.Null(text.ToolTip));

            control.Measure(new Size(1920, 1080));
            control.Arrange(new Rect(0, 0, 1920, 1080));
            control.UpdateLayout();

            Assert.Equal(720d, panel.ActualWidth);
            Assert.True(Math.Abs(panel.MaxHeight - (1080d * 0.85d)) < 0.6d, $"MaxHeight1080={panel.MaxHeight}");
            Assert.Equal(panel.MaxHeight, panel.MinHeight);
            Assert.True(Math.Abs(panel.ActualHeight - (1080d * 0.85d)) < 1.5d, $"ActualHeight1080={panel.ActualHeight}");
        });
    }

    [Fact]
    public void Modal_LongOrderCapsHeightScrollsBodyAndKeepsFooterInside()
    {
        RunSta(() =>
        {
            var control = new OrderDetailSlideOverControl { IsOpen = true, Model = SampleModel(25) };
            control.Measure(new Size(1366, 768));
            control.Arrange(new Rect(0, 0, 1366, 768));
            control.UpdateLayout();

            var panel = Assert.IsType<Border>(control.FindName("DrawerPanel"));
            Assert.Equal(panel.MaxHeight, panel.MinHeight);
            Assert.True(
                Math.Abs(panel.ActualHeight - (768d * 0.85d)) < 1.5d,
                $"ActualHeight={panel.ActualHeight} (long order must cap at 85% of viewport)");
            var scroller = Assert.IsType<ScrollViewer>(FindDescendant<ScrollViewer>(control));
            Assert.True(scroller.ScrollableHeight > 0, $"ScrollableHeight={scroller.ScrollableHeight}");

            var close = Assert.IsType<Button>(control.FindName("CloseFooterButton"));
            var closeOrigin = close.TranslatePoint(new Point(0, 0), panel);
            Assert.True(
                closeOrigin.Y + close.ActualHeight <= panel.ActualHeight + 12d,
                $"close Y={closeOrigin.Y} H={close.ActualHeight} panelH={panel.ActualHeight}");
            Assert.True(closeOrigin.X + close.ActualWidth <= panel.ActualWidth + 1d);
        });
    }

    private static OrderDetailDrawerModel SampleModel(int itemCount) => new()
    {
        Title = "Factura N° 000123",
        Subtitle = "Emitida: 01/12/2026",
        StatusLabel = "Completada",
        StatusTone = OrderDetailStatusTone.Success,
        CustomerName = "María Rodríguez",
        CustomerDocument = "V-12345678",
        OperatorLabel = "Atendido por",
        OperatorName = "Cajero Uno",
        IsDualCurrency = true,
        RateLabel = "Tasa aplicada",
        RateFormatted = "1 USD = 60,00 Bs.S",
        PrimaryTotalLabel = "Total",
        PrimaryTotalFormatted = "Bs.S 1.234,56",
        SecondaryTotalFormatted = "USD 20,50",
        ShowPaymentsSection = true,
        Items = Enumerable.Range(1, itemCount)
            .Select(index => new OrderDetailLineItemModel
            {
                ProductName = $"Producto de prueba {index}",
                QuantityFormatted = "1",
                UnitLabel = "Kg",
                UnitPriceFormatted = "Bs.S 100,00",
                SubtotalFormatted = "Bs.S 100,00"
            })
            .ToList()
    };

    private static IEnumerable<DependencyObject> EnumerateDescendants(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in EnumerateDescendants(child))
            {
                yield return descendant;
            }
        }
    }

    [Fact]
    public void PaymentsSection_IsHiddenWithoutRecordsAndVisibleWithRecords()
    {
        RunSta(() =>
        {
            var control = new OrderDetailSlideOverControl
            {
                IsOpen = true,
                Model = new OrderDetailDrawerModel { ShowPaymentsSection = true }
            };

            control.Measure(new Size(600, 800));
            control.Arrange(new Rect(0, 0, 600, 800));
            control.UpdateLayout();

            var section = Assert.IsType<StackPanel>(control.FindName("PaymentsSection"));
            Assert.Equal(Visibility.Collapsed, section.Visibility);

            control.Model = new OrderDetailDrawerModel
            {
                ShowPaymentsSection = true,
                Payments = new[]
                {
                    new OrderDetailPaymentItemModel
                    {
                        MethodName = "Efectivo Bs.S",
                        AmountFormatted = "Bs.S 600,00",
                        Reference = "REF-1"
                    }
                }
            };
            control.UpdateLayout();

            Assert.Equal(Visibility.Visible, section.Visibility);
        });
    }

    [Fact]
    public void Footer_ShowsEscapeHintAndCloseButtonExecutesCommand()
    {
        RunSta(() =>
        {
            var executed = false;
            var closeCommand = new RelayCommand(() => executed = true);
            var control = new OrderDetailSlideOverControl
            {
                IsOpen = true,
                CloseCommand = closeCommand,
                Model = new OrderDetailDrawerModel()
            };

            control.Measure(new Size(600, 800));
            control.Arrange(new Rect(0, 0, 600, 800));
            control.UpdateLayout();

            var hint = Assert.IsType<TextBlock>(control.FindName("FooterHint"));
            var closeButton = Assert.IsType<Button>(control.FindName("CloseFooterButton"));

            Assert.Equal("Esc para cerrar", hint.Text);
            Assert.Same(closeCommand, closeButton.Command);
            Assert.True(closeButton.Command.CanExecute(null));
            closeButton.Command.Execute(null);
            Assert.True(executed);
        });
    }

    [Fact]
    public void ThemeVariant_DarkSwitchesPaletteAndLightRestoresIt()
    {
        RunSta(() =>
        {
            var control = new OrderDetailSlideOverControl
            {
                IsOpen = true,
                ThemeVariant = OrderDetailThemeVariant.Dark,
                Model = new OrderDetailDrawerModel()
            };

            control.Measure(new Size(600, 800));
            control.Arrange(new Rect(0, 0, 600, 800));
            control.UpdateLayout();

            var drawer = Assert.IsType<Border>(control.FindName("DrawerPanel"));
            var total = Assert.IsType<TextBlock>(control.FindName("PrimaryTotalText"));

            Assert.Equal(
                Color.FromRgb(0x15, 0x1C, 0x2C),
                Assert.IsType<SolidColorBrush>(drawer.Background).Color);
            Assert.Equal(
                Color.FromRgb(0xA7, 0x8B, 0xFA),
                Assert.IsType<SolidColorBrush>(total.Foreground).Color);

            control.ThemeVariant = OrderDetailThemeVariant.Light;
            control.UpdateLayout();

            Assert.Equal(
                Color.FromRgb(0xFF, 0xFF, 0xFF),
                Assert.IsType<SolidColorBrush>(drawer.Background).Color);
            Assert.Equal(
                Color.FromRgb(0x7C, 0x3A, 0xED),
                Assert.IsType<SolidColorBrush>(total.Foreground).Color);
        });
    }

    [Theory]
    [InlineData(1280, 820)] // 100% DPI
    [InlineData(1024, 656)] // 125% DPI logical viewport
    public void PendingPickupsView_RendersFullWidthTableAndSlideOverAtDpiScales(double width, double height)
    {
        RunSta(() =>
        {
            var salesMock = new Mock<ISalesService>();
            var dialogMock = new Mock<IDialogService>();
            var pickup = new PendingPickupClientDto
            {
                SaleId = 1,
                InvoiceNumber = 290,
                Date = DateTime.UtcNow.AddDays(-2),
                CustomerName = "Maria Rodriguez",
                CustomerCedula = "V-12354444",
                CustomerPhone = "0416-2582616",
                TotalUSD = 0.77m,
                TotalBsS = 713.30m,
                AppliedRate = 926.36m,
                TotalUnits = 1m,
                DeliveredUnits = 0m,
                DeliveryStatus = "PendingPickup",
                Items = new List<PendingPickupItemDto>
                {
                    new()
                    {
                        SaleItemId = 10,
                        ProductId = 5,
                        ProductName = "Harina PAN 1Kg",
                        Quantity = 1m,
                        DeliveredQuantity = 0m,
                        PendingQuantity = 1m,
                        UnitPriceBsS = 713.30m,
                        SubtotalBsS = 713.30m
                    }
                }
            };

            using var vm = new PendingPickupsViewModel(salesMock.Object, dialogMock.Object);
            vm.FilteredPickups.Add(pickup);
            vm.Pickups.Add(pickup);
            vm.OpenDetailCommand.Execute(pickup);

            var view = new PendingPickupsView { DataContext = vm };
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();

            var grid = Assert.IsType<DataGrid>(view.FindName("PickupsGrid"));
            Assert.Equal(5, grid.Columns.Count);
            Assert.Equal("PEDIDO / FECHA", grid.Columns[0].Header?.ToString());
            Assert.Equal("ESTADO", grid.Columns[3].Header?.ToString());
            Assert.Equal(string.Empty, grid.Columns[4].Header?.ToString());
            Assert.True(vm.IsDetailOpen);
            Assert.NotNull(vm.DetailModel);
            Assert.Equal("1 producto · 1 unidad", vm.DetailModel!.SummaryValue);
            Assert.Equal("1 ítem", vm.DetailItemsCountLabel);

            // Los slots de la vista resuelven la paleta del control compartido.
            var banner = FindDescendantByAutomationId(view, "PendingPickups_DetailLockBanner");
            Assert.NotNull(banner);
            Assert.Equal(
                Color.FromRgb(0xFE, 0xF3, 0xC7),
                Assert.IsType<SolidColorBrush>(banner.Background).Color);

            var slideOver = FindDescendant<OrderDetailSlideOverControl>(view);
            Assert.NotNull(slideOver);
            slideOver.ThemeVariant = OrderDetailThemeVariant.Dark;
            view.UpdateLayout();
            Assert.Equal(
                Color.FromRgb(0x3A, 0x2C, 0x10),
                Assert.IsType<SolidColorBrush>(banner.Background).Color);

            // Escape closes via shared interaction helper
            var closed = OrderDetailSlideOverInteraction.TryCloseOnEscape(
                Key.Escape, vm.IsDetailOpen, vm.CloseDetailCommand);
            Assert.True(closed);
            Assert.False(vm.IsDetailOpen);
        });
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
        {
            return match;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            if (FindDescendant<T>(VisualTreeHelper.GetChild(root, index)) is { } descendant)
            {
                return descendant;
            }
        }

        return null;
    }

    private static Border? FindDescendantByAutomationId(DependencyObject root, string automationId)
    {
        if (root is Border border && AutomationProperties.GetAutomationId(border) == automationId)
        {
            return border;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            if (FindDescendantByAutomationId(VisualTreeHelper.GetChild(root, index), automationId) is { } descendant)
            {
                return descendant;
            }
        }

        return null;
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }
}
