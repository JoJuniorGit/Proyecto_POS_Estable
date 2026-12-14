using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using MaterialDesignThemes.Wpf;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato de presentación de la selección de variante: geometría compacta, cabecera blanca,
/// tarjetas con precio local + referencia USD y pie con el orden Cancelar → Seleccionar.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class VariantSelectionDialogLayoutUiTests : IClassFixture<WpfUiThreadFixture>
{
    private readonly WpfUiThreadFixture _wpfThread;

    public VariantSelectionDialogLayoutUiTests(WpfUiThreadFixture wpfThread)
    {
        _wpfThread = wpfThread;
    }

    [Fact]
    public void Dialog_ShowsEnterpriseChromeAndExactCopy()
    {
        _wpfThread.Run(() =>
        {
            UseProfile(MonetaryMode.Dual);
            var dialog = CreateDialog(Variant(101, "Jabón Asepxia 2x110g", 25m, 1.50m, 24m));
            try
            {
                Assert.Equal(640d, dialog.Width);
                Assert.Equal(580d, dialog.MaxHeight);
                Assert.Equal(SizeToContent.Height, dialog.SizeToContent);
                Assert.Equal(ResizeMode.NoResize, dialog.ResizeMode);
                Assert.Equal(WindowStartupLocation.CenterOwner, dialog.WindowStartupLocation);

                var vm = (VariantSelectionViewModel)dialog.DataContext!;
                var root = DetachContent(dialog, vm);
                Layout(root);

                var header = FindByName<Border>(root, "DialogHeader");
                Assert.NotNull(header);
                AssertColor("#FFFFFF", header!.Background);
                AssertColor("#E2E8F0", header.BorderBrush);
                Assert.Equal(0d, header.BorderThickness.Left);
                Assert.Equal(0d, header.BorderThickness.Top);
                Assert.Equal(0d, header.BorderThickness.Right);
                Assert.Equal(1d, header.BorderThickness.Bottom);
                Assert.Equal(20d, header.Padding.Left);
                Assert.Equal(14d, header.Padding.Top);
                Assert.Equal(20d, header.Padding.Right);
                Assert.Equal(14d, header.Padding.Bottom);

                var badge = FindByName<Border>(root, "HeaderBadge");
                Assert.NotNull(badge);
                Assert.Equal(36d, badge!.Width);
                Assert.Equal(36d, badge.Height);
                Assert.Equal(9d, badge.CornerRadius.TopLeft);
                AssertColor("#F5F3FF", badge.Background);
                AssertColor("#DDD6FE", badge.BorderBrush);

                var icon = FindByName<PackIcon>(root, "HeaderBadgeIcon");
                Assert.NotNull(icon);
                Assert.Equal(PackIconKind.PackageVariantClosed, icon!.Kind);
                AssertColor("#6D28D9", icon.Foreground);

                var title = FindByName<TextBlock>(root, "ParentProductNameText");
                Assert.NotNull(title);
                Assert.Equal("Jabón Asepxia", title!.Text);
                Assert.Equal(16d, title.FontSize);
                Assert.Equal(FontWeights.Bold, title.FontWeight);
                AssertColor("#0F172A", title.Foreground);

                var subtitle = FindByName<TextBlock>(root, "HeaderSubtitleText");
                Assert.NotNull(subtitle);
                Assert.Equal("Seleccione la variante para agregar a la venta.", subtitle!.Text);
                Assert.Equal(12d, subtitle.FontSize);
                AssertColor("#64748B", subtitle.Foreground);

                var close = FindByName<Button>(root, "HeaderCloseButton");
                Assert.NotNull(close);
                Assert.Equal(32d, close!.Width);
                Assert.Equal(32d, close.Height);
                Assert.False(close.Focusable);
                Assert.False(close.IsTabStop);

                var body = FindByName<Border>(root, "VariantsBodyCanvas");
                Assert.NotNull(body);
                AssertColor("#F1F5F9", body!.Background);
                Assert.Equal(20d, body.Padding.Left);
                Assert.Equal(14d, body.Padding.Top);

                var footer = FindByName<Border>(root, "DialogFooter");
                Assert.NotNull(footer);
                AssertColor("#FFFFFF", footer!.Background);
                AssertColor("#E2E8F0", footer.BorderBrush);
                Assert.Equal(0d, footer.BorderThickness.Left);
                Assert.Equal(1d, footer.BorderThickness.Top);
                Assert.Equal(0d, footer.BorderThickness.Right);
                Assert.Equal(0d, footer.BorderThickness.Bottom);
                Assert.Equal(20d, footer.Padding.Left);
                Assert.Equal(12d, footer.Padding.Top);

                var hint = FindByName<TextBlock>(root, "FooterHintText");
                Assert.NotNull(hint);
                Assert.Equal("↑ ↓ navegar · Enter seleccionar · Esc cancelar", hint!.Text);
                Assert.Equal(11.5d, hint.FontSize);
                AssertColor("#64748B", hint.Foreground);

                var footerButtons = FindAll<Button>(footer).ToList();
                Assert.Equal(2, footerButtons.Count);
                Assert.Equal("Cancelar", footerButtons[0].Content as string);
                Assert.Equal("Seleccionar", footerButtons[1].Content as string);
                Assert.True(footerButtons[1].IsEnabled);
            }
            finally
            {
                dialog.Close();
                CurrencyDisplay.SetMonetaryProfile(null);
            }
        });
    }

    [Fact]
    public void VariantCards_ShowLocalPriceUsdReferenceStockPillsAndKeyboardSelection()
    {
        _wpfThread.Run(() =>
        {
            UseProfile(MonetaryMode.Dual);
            var dialog = CreateDialog(
                Variant(101, "Jabón Asepxia 2x110g", 25m, 1.50m, 24m),
                Variant(102, "Jabón Asepxia 3x110g", 35m, 2.60m, 5m),
                Variant(103, "Jabón Asepxia 4x110g", 45m, 3.40m, 0m));
            try
            {
                var vm = (VariantSelectionViewModel)dialog.DataContext!;
                var root = DetachContent(dialog, vm);
                Layout(root);

                var listBox = FindByName<ListBox>(root, "VariantsListBox");
                Assert.NotNull(listBox);
                Assert.Equal(3, listBox!.Items.Count);

                var healthy = Container(listBox, 0);
                var low = Container(listBox, 1);
                var zero = Container(listBox, 2);

                Assert.Equal("Jabón Asepxia 2x110g", Text(healthy, "VariantNameText"));
                Assert.Equal("SKU: VAR-101", Text(healthy, "VariantSkuText"));
                Assert.Equal(CurrencyDisplay.FormatSecondary(25m), Text(healthy, "PriceLocalText"));
                Assert.Equal(CurrencyDisplay.FormatPrimary(1.50m), Text(healthy, "UsdReferenceText"));
                Assert.Equal(Visibility.Visible, Element<StackPanel>(healthy, "UsdReferencePanel").Visibility);
                Assert.Equal(Visibility.Visible, Element<TextBlock>(healthy, "PriceLocalText").Visibility);
                Assert.Equal(Visibility.Collapsed, Element<TextBlock>(healthy, "PricePrimaryText").Visibility);

                var rowAction = Element<Button>(healthy, "RowSelectButton");
                Assert.Equal("Seleccionar →", rowAction.Content as string);
                Assert.False(rowAction.Focusable);

                AssertCard(healthy, "#F5F3FF", "#6D28D9", 1.5);
                AssertCard(low, "#FFFFFF", "#E2E8F0", 1.0);

                AssertPill(healthy, "24 disponibles", "#ECFDF5", "#A7F3D0", "#047857");
                AssertPill(low, "5 disponibles", "#FFFBEB", "#FDE68A", "#B45309");
                AssertPill(zero, "0 disponibles", "#FEF2F2", "#FECACA", "#B91C1C");
            }
            finally
            {
                dialog.Close();
                CurrencyDisplay.SetMonetaryProfile(null);
            }
        });
    }

    [Fact]
    public void SingleCurrencyProfile_HidesUsdReferenceAndShowsPrimaryPrice()
    {
        _wpfThread.Run(() =>
        {
            UseProfile(MonetaryMode.Single);
            var dialog = CreateDialog(Variant(101, "Jabón Asepxia 2x110g", 25m, 1.50m, 24m));
            try
            {
                var vm = (VariantSelectionViewModel)dialog.DataContext!;
                var root = DetachContent(dialog, vm);
                Layout(root);

                var listBox = FindByName<ListBox>(root, "VariantsListBox");
                Assert.NotNull(listBox);
                var card = Container(listBox!, 0);

                Assert.Equal(Visibility.Collapsed, Element<TextBlock>(card, "PriceLocalText").Visibility);
                Assert.Equal(Visibility.Visible, Element<TextBlock>(card, "PricePrimaryText").Visibility);
                Assert.Equal(CurrencyDisplay.FormatPrimary(1.50m), Text(card, "PricePrimaryText"));
                Assert.Equal(Visibility.Collapsed, Element<StackPanel>(card, "UsdReferencePanel").Visibility);
            }
            finally
            {
                dialog.Close();
                CurrencyDisplay.SetMonetaryProfile(null);
            }
        });
    }

    private static void UseProfile(MonetaryMode mode)
    {
        CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
        CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
        {
            Mode = mode,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = mode == MonetaryMode.Dual ? "VES" : null,
            SecondaryCurrencySymbol = mode == MonetaryMode.Dual ? "Bs.S" : null,
            IsConfigured = true,
        });
    }

    private static VariantSelectionDialog CreateDialog(params ProductDto[] variants)
    {
        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(It.IsAny<int>()))
            .ReturnsAsync(new List<ProductDto>());
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var vm = new VariantSelectionViewModel(
            productService.Object,
            exchangeRate.Object,
            new ProductQuickInfoDto
            {
                Id = 0,
                Name = "Jabón Asepxia",
                SKU = "7591010",
                PriceRetailUSD = 1.50m,
                PriceBsS = 25m,
            });

        foreach (var variant in variants)
        {
            vm.Variants.Add(variant);
        }

        vm.CurrentSelectedVariant = variants.FirstOrDefault();
        return new VariantSelectionDialog(vm);
    }

    private static ProductDto Variant(
        int id,
        string name,
        decimal localPrice,
        decimal usdPrice,
        decimal stock,
        decimal lowStockThreshold = 10m) => new()
    {
        Id = id,
        Name = name,
        SKU = $"VAR-{id}",
        ParentProductId = 10,
        PriceBsS = localPrice,
        PriceRetailUSD = usdPrice,
        StockQuantity = stock,
        LowStockThreshold = lowStockThreshold,
        IsActive = true,
    };

    private static ListBoxItem Container(ListBox listBox, int index)
    {
        listBox.UpdateLayout();
        var container = listBox.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
        if (container is null)
        {
            listBox.ScrollIntoView(listBox.Items[index]);
            listBox.UpdateLayout();
            container = listBox.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
        }

        return Assert.IsType<ListBoxItem>(container);
    }

    private static void AssertCard(ListBoxItem container, string background, string border, double borderThickness)
    {
        var card = Assert.IsType<Border>(VisualTreeHelper.GetChild(container, 0));
        AssertColor(background, card.Background);
        AssertColor(border, card.BorderBrush);
        Assert.Equal(borderThickness, card.BorderThickness.Left);
    }

    private static void AssertPill(
        ListBoxItem container,
        string expectedText,
        string background,
        string border,
        string foreground)
    {
        var pill = FindByName<Border>(container, "StockPill");
        Assert.NotNull(pill);
        var text = FindByName<TextBlock>(container, "StockPillText");
        Assert.NotNull(text);

        Assert.Equal(expectedText, text!.Text);
        AssertColor(background, pill!.Background);
        AssertColor(border, pill.BorderBrush);
        AssertColor(foreground, text.Foreground);
    }

    private static string Text(DependencyObject root, string name)
    {
        var element = FindByName<TextBlock>(root, name);
        Assert.NotNull(element);
        return element!.Text;
    }

    private static T Element<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        var element = FindByName<T>(root, name);
        Assert.NotNull(element);
        return element!;
    }

    private static void AssertColor(string expectedHex, Brush? brush)
    {
        var expected = (Color)ColorConverter.ConvertFromString(expectedHex)!;
        var actual = Assert.IsType<SolidColorBrush>(brush).Color;
        Assert.Equal(expected, actual);
    }

    private static FrameworkElement DetachContent(Window dialog, object dataContext)
    {
        var root = (FrameworkElement)dialog.Content;
        dialog.Content = null;
        root.DataContext = dataContext;
        TextElement.SetFontFamily(root, dialog.FontFamily);
        return root;
    }

    private static void Layout(FrameworkElement root)
    {
        root.Measure(new Size(640, double.PositiveInfinity));
        var height = Math.Min(580, Math.Max(1, root.DesiredSize.Height));
        root.Arrange(new Rect(0, 0, 640, height));
        root.UpdateLayout();
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name)
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByName<T>(VisualTreeHelper.GetChild(root, index), name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : FrameworkElement
    {
        if (root is T element)
        {
            yield return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var found in FindAll<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return found;
            }
        }
    }
}
