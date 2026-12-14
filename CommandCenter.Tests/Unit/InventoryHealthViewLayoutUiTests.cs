using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
/// Enterprise layout of the embedded inventory-health section: complete ComboBox text at both
/// viewports (100% and the 125% logical viewport of 1366×768), a violet selected row instead of
/// the system highlight, and centered 24px status capsules.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class InventoryHealthViewLayoutUiTests
{
    private const double WideWidth = 1366;
    private const double WideHeight = 720;
    private const double ScaledWidth = 1092;
    private const double ScaledHeight = 614;

    [Fact]
    public void HealthView_RendersCompleteComboTextAndVioletSelectionAtBothViewports()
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

                var viewModel = BuildViewModel();
                var view = new InventoryHealthView { DataContext = viewModel };

                AssertViewport(view, WideWidth, WideHeight);
                AssertViewport(view, ScaledWidth, ScaledHeight);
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
    public void HealthViewSource_UsesTheEnterpriseTokensAndAccentedCopy()
    {
        var xaml = ResolveView();

        Assert.DoesNotContain("#0078D7", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlined", xaml, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", xaml, StringComparison.Ordinal);

        foreach (var label in new[]
                 {
                     "CATEGORÍA",
                     "ÚLTIMA VENTA",
                     "DÍAS SIN VENTA",
                     "DÍAS INV.",
                     "Rotación",
                     "Categoría",
                 })
        {
            Assert.Contains(label, xaml, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("46.931,84", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("377", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("47.409,26", xaml, StringComparison.Ordinal);
    }

    private static InventoryHealthViewModel BuildViewModel()
    {
        var viewModel = new InventoryHealthViewModel(
            new Mock<IInventoryRotationService>().Object,
            new Mock<IProductService>().Object);

        viewModel.Summary = new InventoryRotationSummaryDto
        {
            TotalProducts = 573,
            HighRotationCount = 12,
            MediumRotationCount = 0,
            LowRotationCount = 184,
            DeadStockCount = 377,
            HighRotationPercent = 2.1m,
            MediumRotationPercent = 0m,
            LowRotationPercent = 32.1m,
            DeadStockPercent = 65.8m,
            TotalInventoryValueUsd = 47409.26m,
            ImmobilizedCapitalUsd = 46931.84m,
            ImmobilizedCapitalPercent = 99.0m,
        };
        viewModel.CurrentPage = 1;
        viewModel.TotalPages = 12;
        viewModel.TotalCount = 573;

        viewModel.CategoryFilterOptions.Add(CategoryOption.AllFilter);
        viewModel.SelectedCategoryFilter = CategoryOption.AllFilter;

        viewModel.Products.Add(new InventoryRotationProductDto
        {
            ProductId = 1,
            Name = "Harina P.A.N.",
            SKU = "759000123",
            CategoryName = "Alimentos",
            StockQuantity = 10m,
            InventoryValueUsd = 125.5m,
            UnitsSold = 4m,
            SalesVelocityPerDay = 0.044m,
            AverageInventoryDays = null,
            LastSaleDateUtc = null,
            DaysSinceLastSale = 90,
            RotationClass = InventoryRotationClass.High,
        });

        viewModel.Categories.Add(new InventoryRotationCategoryDto
        {
            CategoryId = 7,
            CategoryName = "Alimentos",
            ProductCount = 10,
            StockQuantity = 80m,
            InventoryValueUsd = 1250m,
            UnitsSold = 40m,
            AverageInventoryDays = null,
            DeadStockCount = 2,
            ImmobilizedCapitalUsd = 300m,
            RotationClass = InventoryRotationClass.High,
        });

        return viewModel;
    }

    private static void AssertViewport(InventoryHealthView view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();

        AssertComboBox(view, "InventoryHealth_CategoryFilter", "Todas");
        AssertComboBox(view, "InventoryHealth_SalesWindow", "90 días");
        AssertComboBox(view, "InventoryHealth_DeadStockDays", "60 días");
        AssertComboBox(view, "InventoryHealth_RotationClass", "Todas las rotaciones");

        var grid = FindByAutomationId<DataGrid>(view, "InventoryHealth_ProductsGrid");
        Assert.NotNull(grid);
        Assert.True(grid!.Items.Count > 0, "La tabla de productos no recibió la fila de prueba.");

        grid.SelectedIndex = 0;
        grid.ScrollIntoView(grid.Items[0]);
        view.UpdateLayout();

        var row = grid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow;
        Assert.NotNull(row);
        Assert.True(row!.IsSelected, "La fila de productos no quedó seleccionada.");
        Assert.Equal(44d, row.MinHeight, 3);
        Assert.Equal(
            Color.FromRgb(0xF5, 0xF3, 0xFF),
            Assert.IsType<SolidColorBrush>(row.Background).Color);

        var pill = FindStatusPill(row);
        Assert.NotNull(pill);
        Assert.Equal(24d, pill!.Height, 3);
        Assert.Equal(VerticalAlignment.Center, pill.VerticalAlignment);
        Assert.Equal(HorizontalAlignment.Center, pill.HorizontalAlignment);
        Assert.Equal(12d, pill.CornerRadius.TopLeft, 3);
        Assert.Equal(24d, pill.ActualHeight, 3);
        Assert.True(
            pill.ActualHeight < row.ActualHeight,
            $"La píldora ESTADO se estiró al alto de la fila ({pill.ActualHeight:0.#} de {row.ActualHeight:0.#}).");
    }

    private static void AssertComboBox(FrameworkElement root, string automationId, string expectedText)
    {
        var combo = FindByAutomationId<ComboBox>(root, automationId);
        Assert.NotNull(combo);
        Assert.Equal(36d, combo!.ActualHeight, 3);
        Assert.Equal(VerticalAlignment.Center, combo.VerticalContentAlignment);

        var visibleTexts = FindAll<TextBlock>(combo)
            .Where(text => text.Visibility == Visibility.Visible && !string.IsNullOrWhiteSpace(text.Text))
            .ToList();

        Assert.True(
            visibleTexts.Count > 0,
            $"{automationId} no muestra texto seleccionado en la caja cerrada.");

        var selectedText = visibleTexts.FirstOrDefault(text => text.Text == expectedText);
        Assert.True(
            selectedText is not null,
            $"{automationId} no muestra '{expectedText}'. Textos encontrados: {string.Join(" | ", visibleTexts.Select(text => text.Text))}.");

        Assert.True(
            selectedText!.ActualHeight >= selectedText.FontSize,
            $"{automationId} recorta el texto verticalmente ({selectedText.ActualHeight:0.#} < {selectedText.FontSize:0.#}).");

        var bounds = selectedText
            .TransformToAncestor(combo)
            .TransformBounds(new Rect(selectedText.RenderSize));

        Assert.True(
            bounds.Top >= -0.5 && bounds.Bottom <= combo.ActualHeight + 0.5,
            $"{automationId} recorta verticalmente el texto: bounds={bounds.Top:0.#}..{bounds.Bottom:0.#}, combo=0..{combo.ActualHeight:0.#}.");
        Assert.True(
            bounds.Left >= -0.5 && bounds.Right <= combo.ActualWidth + 0.5,
            $"{automationId} recorta horizontalmente el texto: bounds={bounds.Left:0.#}..{bounds.Right:0.#}, combo=0..{combo.ActualWidth:0.#}.");
    }

    private static Border? FindStatusPill(DependencyObject root)
    {
        if (root is Border border
            && Math.Abs(border.Height - 24d) < 0.5
            && Math.Abs(border.CornerRadius.TopLeft - 12d) < 0.5)
        {
            return border;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindStatusPill(VisualTreeHelper.GetChild(root, index));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static T? FindByAutomationId<T>(DependencyObject root, string automationId)
        where T : FrameworkElement
    {
        if (root is T element
            && AutomationProperties.GetAutomationId(element) == automationId)
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByAutomationId<T>(VisualTreeHelper.GetChild(root, index), automationId);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T element)
        {
            yield return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in FindAll<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return child;
            }
        }
    }

    private static string ResolveView()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(
                current.FullName,
                "Desktop.Client",
                "Views",
                "InventoryHealthView.xaml");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/InventoryHealthView.xaml.");
    }
}
