using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato de presentación de la tabla de variantes: el modo de precios decide las columnas
/// visibles (5 heredadas o 7 propias), el pie pluraliza el contador y la cabecera blanca expone
/// un único botón de cierre.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class VariantManagementDialogLayoutUiTests
{
    private static readonly string[] InheritedHeaders = { "NOMBRE", "STOCK", "PRECIO", "ESTADO", "ACCIONES" };
    private static readonly string[] OwnPricingHeaders = { "NOMBRE", "STOCK", "COSTO USD", "MARGEN %", "PRECIO", "ESTADO", "ACCIONES" };

    [Fact]
    public void InheritedPricing_ShowsFiveColumnsAndSingularFooter()
    {
        RunOnSta(() =>
        {
            var vm = CreateViewModel(hasIndependentPricing: false, isStockShared: false);
            var dialog = new VariantManagementDialog(vm);
            try
            {
                Assert.Equal("Gestionar variantes", dialog.Title);

                var root = DetachContent(dialog, vm);
                Layout(root);

                var grid = FindByName<DataGrid>(root, "VariantsGrid");
                Assert.NotNull(grid);
                var visibleHeaders = VisibleHeaders(grid!);
                Assert.Equal(InheritedHeaders, visibleHeaders);

                foreach (var removed in new[] { "NOMBRE / SABOR", "SKU", "COSTO USD", "MARGEN %", "PRECIO USD", "PRECIO Bs.S" })
                {
                    Assert.DoesNotContain(removed, visibleHeaders);
                }

                Assert.Equal("1 variante cargada", vm.StatusMessage);

                AssertSingleCloseButton(root);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void IndependentPricing_ShowsSevenColumns()
    {
        RunOnSta(() =>
        {
            var vm = CreateViewModel(hasIndependentPricing: true, isStockShared: false);
            var dialog = new VariantManagementDialog(vm);
            try
            {
                var root = DetachContent(dialog, vm);
                Layout(root);

                var grid = FindByName<DataGrid>(root, "VariantsGrid");
                Assert.NotNull(grid);
                Assert.Equal(OwnPricingHeaders, VisibleHeaders(grid!));

                AssertSingleCloseButton(root);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void FooterStatusBadge_WhenStatusMessageIsSuccess_ShowsGreenCheck()
    {
        RunOnSta(() =>
        {
            var vm = CreateViewModel(hasIndependentPricing: false, isStockShared: false);
            var dialog = new VariantManagementDialog(vm);
            try
            {
                var root = DetachContent(dialog, vm);
                Layout(root);

                var badge = FindByName<Border>(root, "StatusBadge");
                var icon = FindByName<MaterialDesignThemes.Wpf.PackIcon>(root, "StatusBadgeIcon");
                var text = FindByName<TextBlock>(root, "StatusBadgeText");
                Assert.NotNull(badge);
                Assert.NotNull(icon);
                Assert.NotNull(text);

                Assert.Equal(MaterialDesignThemes.Wpf.PackIconKind.InformationOutline, icon!.Kind);
                Assert.Equal(Color.FromRgb(0x64, 0x74, 0x8B), ((SolidColorBrush)icon.Foreground).Color);
                Assert.Equal(Color.FromRgb(0x47, 0x55, 0x69), ((SolidColorBrush)text!.Foreground).Color);

                vm.StatusMessageIsSuccess = true;
                Layout(root);

                Assert.Equal(MaterialDesignThemes.Wpf.PackIconKind.CheckCircleOutline, icon.Kind);
                Assert.Equal(Color.FromRgb(0x04, 0x78, 0x57), ((SolidColorBrush)icon.Foreground).Color);
                Assert.Equal(Color.FromRgb(0xEC, 0xFD, 0xF5), ((SolidColorBrush)badge!.Background).Color);
                Assert.Equal(Color.FromRgb(0xA7, 0xF3, 0xD0), ((SolidColorBrush)badge.BorderBrush).Color);
                Assert.Equal(Color.FromRgb(0x04, 0x78, 0x57), ((SolidColorBrush)text.Foreground).Color);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void EmptyState_UsesFormalTreatmentCopy()
    {
        RunOnSta(() =>
        {
            var vm = CreateViewModel(hasIndependentPricing: false, isStockShared: false, includeVariant: false);
            var dialog = new VariantManagementDialog(vm);
            try
            {
                var root = DetachContent(dialog, vm);
                Layout(root);

                var description = FindByName<TextBlock>(root, "EmptyStateDescriptionText");
                Assert.NotNull(description);
                Assert.Equal(
                    "Agregue presentaciones o sabores nuevos en lote, o vincule productos existentes del catálogo.",
                    description!.Text);
                Assert.DoesNotContain("Agrega presentaciones", description.Text);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    private static VariantManagementViewModel CreateViewModel(
        bool hasIndependentPricing,
        bool isStockShared,
        bool includeVariant = true)
    {
        var parent = new ProductDto
        {
            Id = 900,
            Name = "Refresco 2L Sabores",
            SKU = "7590000000001",
            IsGroupHeader = true,
            HasIndependentPricing = hasIndependentPricing,
            IsStockShared = isStockShared,
            CostPriceUSD = 0.61m,
            ProfitMarginRetail = 28m,
            PriceRetailUSD = 0.79m,
        };
        var variant = new ProductDto
        {
            Id = 901,
            Name = "Refresco 2L Fresa",
            SKU = "0000012",
            ParentProductId = parent.Id,
            CostPriceUSD = 0.61m,
            ProfitMarginRetail = 28m,
            PriceRetailUSD = 0.79m,
            StockQuantity = 24m,
        };

        var productService = new Mock<IProductService>();
        productService.Setup(s => s.GetVariantsAsync(parent.Id))
            .ReturnsAsync(includeVariant ? new List<ProductDto> { variant } : new List<ProductDto>());
        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(s => s.CurrentRate).Returns(36.50m);

        var vm = new VariantManagementViewModel(
            productService.Object,
            exchangeRate.Object,
            Mock.Of<IDialogService>(),
            parent);
        vm.LoadVariantsAsync().GetAwaiter().GetResult();
        return vm;
    }

    private static List<string> VisibleHeaders(DataGrid grid) =>
        grid.Columns
            .Where(column => column.Visibility == Visibility.Visible)
            .Select(column => column.Header as string ?? string.Empty)
            .ToList();

    private static void AssertSingleCloseButton(FrameworkElement root)
    {
        var header = FindByName<Border>(root, "DialogHeader");
        Assert.NotNull(header);
        var headerButtons = FindAll<Button>(header!).ToList();
        var closeButton = Assert.Single(headerButtons);
        Assert.Equal("HeaderCloseButton", closeButton.Name);
    }

    private static void RunOnSta(Action action)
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

                action();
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
        root.Measure(new Size(1040, 640));
        root.Arrange(new Rect(0, 0, 1040, 640));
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
