using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Rediseño Enterprise del editor de producto: el XAML debe cargar con sus recursos, mostrar las
/// seis secciones y no necesitar scroll vertical en el tamaño estándar del diálogo (720px de alto,
/// apto para 1366×768 a 1080p). El estado de stock se resuelve desde el converter de presentación.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class ProductDialogLayoutUiTests
{
    [Fact]
    public void ProductEditor_LoadsAllSectionsAndFitsWithoutVerticalScroll()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var product = new ProductDto
                {
                    Id = 7,
                    Name = "7Up 1,5L",
                    SKU = "7591031003588",
                    Description = "Refresco",
                    UnitOfMeasure = UnitOfMeasureType.Und,
                    CostPriceUSD = 10m,
                    ProfitMarginRetail = 50m,
                    PriceRetailUSD = 15m,
                    HasWholesale = true,
                    ProfitMarginWholesale = 30m,
                    PriceWholesaleUSD = 13m,
                    MinWholesaleQuantity = 6m,
                    StockQuantity = 3m,
                    LowStockThreshold = 5m,
                    ConversionFactor = 1m,
                };

                var productService = new Mock<IProductService>();
                productService.Setup(s => s.GetParentsAsync()).ReturnsAsync(new List<ProductDto>());
                var exchangeRate = new Mock<IExchangeRateService>();
                exchangeRate.SetupGet(s => s.CurrentRate).Returns(50m);
                var session = new UserSession
                {
                    CurrentUser = new UserDto { Name = "Test Admin", Role = UserRole.Admin },
                };

                using var vm = new ProductDialogViewModel(
                    productService.Object, exchangeRate.Object, product, session);
                var dialog = new ProductDialog(vm);
                try
                {
                    var root = (FrameworkElement)dialog.Content;
                    dialog.Content = null;
                    root.DataContext = vm;
                    TextElement.SetFontFamily(root, dialog.FontFamily);

                    // Alto de cliente del diálogo por defecto (720 de ventana menos chrome).
                    root.Measure(new Size(1060, 689));
                    root.Arrange(new Rect(0, 0, 1060, 689));
                    root.UpdateLayout();

                    var scroll = Assert.IsType<ScrollViewer>(FindByName<ScrollViewer>(root, "FormScroll"));
                    Assert.True(
                        scroll.ScrollableHeight == 0,
                        $"El editor desborda verticalmente: extent={scroll.ExtentHeight:0.#}, viewport={scroll.ViewportHeight:0.#}, scrollable={scroll.ScrollableHeight:0.#}.");

                    foreach (var section in new[]
                    {
                        "Información Básica",
                        "Categorías",
                        "Propiedades Especiales",
                        "Costo y Política de Redondeo",
                        "Precios de Venta",
                        "Stock e Inventario",
                    })
                    {
                        Assert.True(
                            FindByText(root, section) is not null,
                            $"Falta la sección '{section}' en el editor de producto.");
                    }

                    var stockPill = FindByName<Border>(root, "StockPill");
                    Assert.NotNull(stockPill);
                    Assert.Equal(Visibility.Visible, stockPill!.Visibility);
                    Assert.Equal("low", stockPill.Tag);
                    Assert.Equal(
                        Color.FromRgb(0xFF, 0xFB, 0xEB),
                        Assert.IsType<SolidColorBrush>(stockPill.Background).Color);

                    var stockKpi = FindByName<Border>(root, "StockKpi");
                    Assert.NotNull(stockKpi);
                    Assert.Equal(
                        Color.FromRgb(0xFF, 0xFB, 0xEB),
                        Assert.IsType<SolidColorBrush>(stockKpi!.Background).Color);

                    var popup = FindLogical<Popup>(root, "CategoryAssignPopup");
                    Assert.NotNull(popup);
                    Assert.Same(vm, popup!.DataContext);
                }
                finally
                {
                    dialog.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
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
            throw failure;
        }
    }

    [Fact]
    public void ProductEditor_InVariantMode_ShowsParentPillReadOnlyPricingAndVariantAction()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var context = new VariantCreationContext
                {
                    ParentProductId = 7,
                    ParentName = "7Up 1,5L",
                    ParentSku = "7591031003588",
                    CategoryIds = new[] { 2 },
                    CategoryDisplay = "Bebidas",
                    IsFractional = false,
                    Unit = UnitOfMeasureType.Und,
                    InheritPrices = true,
                    ShareStock = true,
                    ParentCost = 10m,
                    ParentRetailPrice = 15m,
                    ParentRetailMargin = 50m,
                    ParentWholesalePrice = 13m,
                    ParentWholesaleMargin = 30m,
                    ParentHasWholesale = true,
                    ParentMinWholesaleQuantity = 6m,
                    ParentLowStockThreshold = 5m,
                };

                var productService = new Mock<IProductService>();
                productService.Setup(s => s.GetParentsAsync()).ReturnsAsync(new List<ProductDto>());
                var exchangeRate = new Mock<IExchangeRateService>();
                exchangeRate.SetupGet(s => s.CurrentRate).Returns(50m);
                var session = new UserSession
                {
                    CurrentUser = new UserDto { Name = "Test Admin", Role = UserRole.Admin },
                };

                using var vm = new ProductDialogViewModel(
                    productService.Object, exchangeRate.Object, product: null, session, variantContext: context);
                var dialog = new ProductDialog(vm);
                try
                {
                    var root = (FrameworkElement)dialog.Content;
                    dialog.Content = null;
                    root.DataContext = vm;
                    TextElement.SetFontFamily(root, dialog.FontFamily);

                    root.Measure(new Size(1060, 689));
                    root.Arrange(new Rect(0, 0, 1060, 689));
                    root.UpdateLayout();

                    Assert.Equal("Nueva variante", vm.DialogTitle);
                    Assert.NotNull(FindByText(root, $"Variante de: {context.ParentName} · SKU {context.ParentSku}"));
                    Assert.NotNull(FindByText(root, "Precios heredados del padre"));
                    Assert.NotNull(FindByText(root, "Heredado del producto padre"));
                    Assert.NotNull(FindByText(root, "Stock compartido con el producto padre"));

                    var save = Assert.IsType<Button>(FindByName<Button>(root, "SaveButton"));
                    Assert.Equal("Crear variante", save.Content);
                    Assert.True(save.IsEnabled);

                    var categoryToggle = FindByName<ToggleButton>(root, "CategoryAssignToggle");
                    Assert.NotNull(categoryToggle);
                    Assert.Equal(Visibility.Collapsed, categoryToggle!.Visibility);

                    var variantCategoryCard = FindByName<Border>(root, "VariantCategoryCard");
                    Assert.NotNull(variantCategoryCard);
                    Assert.Equal(Visibility.Visible, variantCategoryCard!.Visibility);
                    var inheritedCategoryLabel = FindByText(variantCategoryCard, "Heredado del producto padre");
                    Assert.NotNull(inheritedCategoryLabel);
                    Assert.Equal(Visibility.Visible, inheritedCategoryLabel!.Visibility);
                }
                finally
                {
                    dialog.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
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
            throw failure;
        }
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

    private static TextBlock? FindByText(DependencyObject root, string text)
    {
        if (root is TextBlock textBlock && textBlock.Text == text)
        {
            return textBlock;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByText(VisualTreeHelper.GetChild(root, index), text);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindLogical<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name)
        {
            return element;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dependencyObject)
            {
                var found = FindLogical<T>(dependencyObject, name);
                if (found is not null)
                {
                    return found;
                }
            }
        }

        return null;
    }
}
