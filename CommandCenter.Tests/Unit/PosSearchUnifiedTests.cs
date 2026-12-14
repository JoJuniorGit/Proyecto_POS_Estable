using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
/// Unified product search in the POS: name/SKU lookup, empty results, keyboard/click selection
/// through SubmitSearchOrScan and the typed-barcode Enter fallback. The shared WPF control passes
/// the active/first suggestion as the command parameter; these tests pin that viewmodel contract.
/// </summary>
public class PosSearchUnifiedTests
{
    private static (PosViewModel Vm, Mock<IProductService> Products, Mock<ISalesService> Sales) CreateViewModel()
    {
        var mockSales = new Mock<ISalesService>();
        var mockProducts = new Mock<IProductService>();
        var mockPayments = new Mock<IPaymentService>();
        var mockRate = new Mock<IExchangeRateService>();
        mockRate.SetupGet(r => r.CurrentRate).Returns(50m);

        var cartVm = new CartViewModel(mockSales.Object, mockRate.Object);
        cartVm.CurrentSale = new SaleDto { Id = 1, Items = new List<SaleItemDto>() };
        WeakReferenceMessenger.Default.UnregisterAll(cartVm);

        var vm = new PosViewModel(
            mockSales.Object,
            mockProducts.Object,
            mockPayments.Object,
            mockRate.Object,
            cartVm,
            new UserSession());

        WeakReferenceMessenger.Default.UnregisterAll(vm);
        return (vm, mockProducts, mockSales);
    }

    private static ProductQuickInfoDto Product(int id = 42, string name = "Harina PAN", string sku = "HP1")
        => new()
        {
            Id = id,
            Name = name,
            SKU = sku,
            PriceUSD = 1.2m,
            PriceRetailUSD = 1.2m,
            PriceBsS = 60m,
            StockQuantity = 7m,
            IsActive = true
        };

    private static SaleDto SaleWithItem(int productId)
        => new()
        {
            Id = 1,
            Items = new List<SaleItemDto>
            {
                new() { Id = 7, ProductId = productId, Quantity = 1m }
            }
        };

    [Fact]
    public async Task SearchText_ByName_ShowsMatchingSuggestions()
    {
        var (vm, products, _) = CreateViewModel();
        products.Setup(p => p.GetSuggestionsAsync("Harina", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProductQuickInfoDto> { Product() });

        vm.SearchText = "Harina";

        await WaitUntilAsync(() => vm.Suggestions.Count == 1);

        Assert.Equal("Harina PAN", vm.Suggestions[0].Name);
        Assert.True(vm.HasSuggestions);
        Assert.False(vm.HasSearchNotFound);
        Assert.Equal(string.Empty, vm.SearchNotFoundMessage);
    }

    [Fact]
    public async Task SearchText_BySku_ShowsMatchingSuggestion()
    {
        var (vm, products, _) = CreateViewModel();
        products.Setup(p => p.GetSuggestionsAsync("HP1", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProductQuickInfoDto> { Product() });

        vm.SearchText = "HP1";

        await WaitUntilAsync(() => vm.Suggestions.Count == 1);

        Assert.Equal("HP1", vm.Suggestions[0].SKU);
        Assert.True(vm.HasSuggestions);
    }

    [Fact]
    public async Task SearchText_WithoutResults_ShowsInlineMessageAndClosesThePopup()
    {
        var (vm, products, _) = CreateViewModel();
        products.Setup(p => p.GetSuggestionsAsync("NOPE", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProductQuickInfoDto>());

        vm.SearchText = "NOPE";

        await WaitUntilAsync(() => vm.HasSearchNotFound);

        Assert.Empty(vm.Suggestions);
        Assert.False(vm.HasSuggestions);
        Assert.Contains("No se encontró", vm.SearchNotFoundMessage);
    }

    [Fact]
    public async Task SubmitSearchOrScan_WithKeyboardSelectedSuggestion_AddsItAndClearsTheField()
    {
        var (vm, _, sales) = CreateViewModel();
        var product = Product();
        sales.Setup(s => s.AddItemAsync(1, product.Id, 1m, 50m, null, null))
            .ReturnsAsync(SaleWithItem(product.Id));

        vm.Suggestions.Add(product);
        vm.SelectedSuggestion = product;
        vm.HasSuggestions = true;

        Assert.True(vm.SubmitSearchOrScanCommand.CanExecute(null));
        Assert.True(vm.SubmitSearchOrScanCommand.CanExecute(product));

        await vm.SubmitSearchOrScanCommand.ExecuteAsync(product);

        sales.Verify(s => s.AddItemAsync(1, product.Id, 1m, 50m, null, null), Times.Once);
        Assert.Equal(string.Empty, vm.SearchText);
        Assert.Empty(vm.Suggestions);
        Assert.False(vm.HasSuggestions);
        Assert.Null(vm.SelectedSuggestion);
    }

    [Fact]
    public async Task SubmitSearchOrScan_WithClickFallback_UsesSelectedSuggestion()
    {
        var (vm, _, sales) = CreateViewModel();
        var product = Product(sku: "CLICK1");
        sales.Setup(s => s.AddItemAsync(1, product.Id, 1m, 50m, null, null))
            .ReturnsAsync(SaleWithItem(product.Id));

        vm.Suggestions.Add(product);
        vm.SelectedSuggestion = product;

        // Click on the suggestion sets SelectedItem; the control also passes the item explicitly.
        // Null covers the command fallback path when only SelectedSuggestion is available.
        await vm.SubmitSearchOrScanCommand.ExecuteAsync(null);

        sales.Verify(s => s.AddItemAsync(1, product.Id, 1m, 50m, null, null), Times.Once);
        Assert.Null(vm.SelectedSuggestion);
        Assert.Empty(vm.Suggestions);
    }

    [Fact]
    public async Task SubmitSearchOrScan_WithTypedBarcode_FallsBackToScanAndClearsTheField()
    {
        var (vm, products, sales) = CreateViewModel();
        var barcode = "12345670";
        var product = Product(sku: barcode);
        products.Setup(p => p.GetSuggestionsAsync(barcode, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProductQuickInfoDto>());
        products.Setup(p => p.GetQuickInfoAsync(barcode)).ReturnsAsync(product);
        sales.Setup(s => s.AddItemAsync(1, product.Id, 1m, 50m, null, null))
            .ReturnsAsync(SaleWithItem(product.Id));

        vm.SearchText = barcode;
        await WaitUntilAsync(() => vm.HasSearchNotFound);

        await vm.SubmitSearchOrScanCommand.ExecuteAsync(null);

        sales.Verify(s => s.AddItemAsync(1, product.Id, 1m, 50m, null, null), Times.Once);
        Assert.Equal(string.Empty, vm.SearchText);
        Assert.Single(vm.RecentScannedProducts);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(25);
        }
    }
}
