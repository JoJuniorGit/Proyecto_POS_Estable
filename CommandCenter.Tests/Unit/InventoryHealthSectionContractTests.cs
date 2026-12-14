using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S1 contract for the embedded inventory-health section: the catalog tab consumes the applied
/// promotion flag exactly once and reloads the catalog, and the view stays embedded with F5
/// routed to the health refresh instead of the hidden catalog.
/// </summary>
public class InventoryHealthSectionContractTests
{
    [Fact]
    public async Task ShowCatalog_AfterAppliedPromotion_ReloadsCatalogOnlyOnce()
    {
        var productQueries = 0;
        var productService = new Mock<IProductService>();
        productService
            .Setup(service => service.GetPagedAsync(
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>()))
            .Returns(() => Task.FromResult(BuildPage()))
            .Callback(() => productQueries++);

        var exchangeRate = new Mock<IExchangeRateService>();
        exchangeRate.SetupGet(service => service.CurrentRate).Returns(36.5m);

        var dialog = new Mock<IDialogService>();
        dialog
            .Setup(service => service.ShowBulkPriceEditDialog(It.IsAny<BulkPriceEditDialogViewModel>()))
            .Returns(true);

        var rotation = new Mock<IInventoryRotationService>();
        rotation
            .Setup(service => service.GetReportAsync(
                It.IsAny<InventoryRotationFilterDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildReport());
        rotation
            .Setup(service => service.GetDeadStockProductIdsAsync(
                It.IsAny<InventoryRotationFilterDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeadStockSelectionDto
            {
                ProductIds = new[] { 2 },
                TotalCount = 1,
                Truncated = false
            });

        var viewModel = new InventoryViewModel(
            productService.Object,
            exchangeRate.Object,
            userSession: null,
            dialogService: dialog.Object,
            categoryService: null,
            settingsService: null,
            inventoryRotationService: rotation.Object);

        // Aisla del bus global compartido entre pruebas.
        WeakReferenceMessenger.Default.UnregisterAll(viewModel);

        await WaitUntilAsync(() => productQueries > 0 && viewModel.Products.Count == 1);

        await viewModel.OpenInventoryHealthCommand.ExecuteAsync(null);
        Assert.NotNull(viewModel.InventoryHealth);
        Assert.True(viewModel.InventoryHealth!.HasDeadStock);

        await viewModel.InventoryHealth.ApplyPromotionCommand.ExecuteAsync(null);
        Assert.True(viewModel.InventoryHealth.HasAppliedPriceChanges);

        var queriesBeforeShowCatalog = productQueries;
        await viewModel.ShowCatalogCommand.ExecuteAsync(null);

        Assert.False(viewModel.InventoryHealth.HasAppliedPriceChanges);
        Assert.True(
            productQueries > queriesBeforeShowCatalog,
            "Volver a Catálogo tras aplicar la promoción no volvió a consultar el catálogo.");

        var queriesAfterShowCatalog = productQueries;
        await viewModel.ShowCatalogCommand.ExecuteAsync(null);

        Assert.Equal(queriesAfterShowCatalog, productQueries);
    }

    [Fact]
    public void InventoryView_WiresTheEmbeddedHealthSectionAndFreshF5Route()
    {
        var view = Resolve("Desktop.Client", "Views", "InventoryView.xaml");
        var healthView = Resolve("Desktop.Client", "Views", "InventoryHealthView.xaml");
        var codeBehind = Resolve("Desktop.Client", "Views", "InventoryView.xaml.cs");

        Assert.Contains(
            "AutomationProperties.AutomationId=\"Inventory_CatalogTabButton\"",
            view,
            StringComparison.Ordinal);
        Assert.Contains(
            "AutomationProperties.AutomationId=\"Inventory_HealthButton\"",
            view,
            StringComparison.Ordinal);
        Assert.Contains(
            "DataContext=\"{Binding InventoryHealth}\"",
            view,
            StringComparison.Ordinal);

        Assert.DoesNotContain("ChartBoxOutline", view, StringComparison.Ordinal);
        Assert.DoesNotContain("ChartBoxOutline", healthView, StringComparison.Ordinal);

        Assert.Contains("vm.IsHealthSectionActive", codeBehind, StringComparison.Ordinal);
        Assert.Contains(
            "vm.InventoryHealth?.RefreshCommand.CanExecute(null)",
            codeBehind,
            StringComparison.Ordinal);
        Assert.Contains(
            "vm.InventoryHealth.RefreshCommand.Execute(null)",
            codeBehind,
            StringComparison.Ordinal);
    }

    private static PagedResultDto<ProductDto> BuildPage() => new()
    {
        Items = new List<ProductDto>
        {
            new()
            {
                Id = 1,
                Name = "Producto 1",
                SKU = "SKU-1",
                PriceUSD = 1m,
                PriceBsS = 36.5m,
                IsActive = true
            }
        },
        TotalCount = 1,
        HasMore = false
    };

    private static InventoryRotationReportDto BuildReport() => new()
    {
        GeneratedAtUtc = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc),
        FromUtc = new DateTime(2026, 8, 18, 12, 0, 0, DateTimeKind.Utc),
        ToUtc = new DateTime(2026, 11, 16, 12, 0, 0, DateTimeKind.Utc),
        SalesWindowDays = 90,
        DeadStockDays = 60,
        Summary = new InventoryRotationSummaryDto
        {
            TotalProducts = 1,
            DeadStockCount = 1,
            TotalInventoryValueUsd = 100m,
            ImmobilizedCapitalUsd = 100m,
            ImmobilizedCapitalPercent = 100m
        },
        Products = new[]
        {
            new InventoryRotationProductDto
            {
                ProductId = 2,
                Name = "Queso",
                SKU = "QUESO-2",
                CategoryName = "Lacteos",
                StockQuantity = 10m,
                InventoryValueUsd = 100m,
                DaysSinceLastSale = 90,
                RotationClass = InventoryRotationClass.DeadStock
            }
        },
        Categories = Array.Empty<InventoryRotationCategoryDto>(),
        Page = 1,
        PageSize = 50,
        TotalCount = 1,
        TotalPages = 1
    };

    private static string Resolve(params string[] relativeParts)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(new[] { current.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException(
            $"No se encontró {Path.Combine(relativeParts)}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.ElapsedMilliseconds < timeoutMs)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "La condición esperada no se cumplió dentro del tiempo límite.");
    }
}
