using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// S1: «Salud de inventario» es una subseccion embebida del modulo de Inventario. Activarla no
/// abre dialogos (la vista vive en la misma pantalla) y volver a Catalogo restaura la seccion.
/// </summary>
public class InventoryHealthSectionNavigationTests
{
    private readonly Mock<IProductService> _productService = new();
    private readonly Mock<IExchangeRateService> _exchangeRate = new();
    private readonly Mock<IDialogService> _dialog = new();
    private readonly Mock<IInventoryRotationService> _rotation = new();

    public InventoryHealthSectionNavigationTests()
    {
        _exchangeRate.Setup(service => service.CurrentRate).Returns(36.5m);
        _productService
            .Setup(service => service.GetPagedAsync(
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<int?>()))
            .ReturnsAsync(new PagedResultDto<ProductDto>
            {
                Items = new List<ProductDto>
                {
                    new() { Id = 1, Name = "Producto 1", SKU = "SKU-1", PriceUSD = 1m, PriceBsS = 36.5m, IsActive = true }
                },
                TotalCount = 1,
                HasMore = false
            });
        _rotation
            .Setup(service => service.GetReportAsync(
                It.IsAny<InventoryRotationFilterDto>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildReport());
    }

    [Fact]
    public async Task OpenInventoryHealth_ActivatesEmbeddedSectionWithoutOpeningDialogs()
    {
        var vm = CreateViewModel();
        await WaitUntilAsync(() => vm.Products.Count == 1);

        await vm.OpenInventoryHealthCommand.ExecuteAsync(null);

        Assert.True(vm.IsHealthSectionActive);
        Assert.False(vm.IsCatalogSectionActive);
        Assert.NotNull(vm.InventoryHealth);
        Assert.Single(vm.InventoryHealth!.Products);
        _rotation.Verify(service => service.GetReportAsync(
            It.IsAny<InventoryRotationFilterDto>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _dialog.Verify(service => service.ShowError(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _dialog.Verify(service => service.ShowBulkPriceEditDialog(It.IsAny<BulkPriceEditDialogViewModel>()), Times.Never);
    }

    [Fact]
    public async Task ShowCatalog_ReturnsToCatalogSection()
    {
        var vm = CreateViewModel();
        await WaitUntilAsync(() => vm.Products.Count == 1);
        await vm.OpenInventoryHealthCommand.ExecuteAsync(null);

        await vm.ShowCatalogCommand.ExecuteAsync(null);

        Assert.False(vm.IsHealthSectionActive);
        Assert.True(vm.IsCatalogSectionActive);
    }

    [Fact]
    public async Task ReactivatingHealth_ReusesTheLoadedReport()
    {
        var vm = CreateViewModel();
        await WaitUntilAsync(() => vm.Products.Count == 1);

        await vm.OpenInventoryHealthCommand.ExecuteAsync(null);
        await vm.ShowCatalogCommand.ExecuteAsync(null);
        await vm.OpenInventoryHealthCommand.ExecuteAsync(null);

        Assert.True(vm.IsHealthSectionActive);
        Assert.NotNull(vm.InventoryHealth);
        _rotation.Verify(service => service.GetReportAsync(
            It.IsAny<InventoryRotationFilterDto>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private InventoryViewModel CreateViewModel()
    {
        var vm = new InventoryViewModel(
            _productService.Object,
            _exchangeRate.Object,
            userSession: null,
            dialogService: _dialog.Object,
            categoryService: null,
            settingsService: null,
            inventoryRotationService: _rotation.Object);

        // Aisla del bus global compartido entre pruebas.
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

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
