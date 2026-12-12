using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

[Collection(WpfUiSerialCollection.Name)]
public class EditSaleDialogViewModelTests
{
    private static SaleDto CreateSale(
        decimal totalPaid,
        decimal? itemUnitPrice = null,
        decimal paidBsS = 0m,
        bool isFractional = false,
        UnitOfMeasureType unitOfMeasure = UnitOfMeasureType.Und)
    {
        var items = new List<SaleItemDto>();
        if (itemUnitPrice.HasValue)
        {
            items.Add(new SaleItemDto
            {
                Id = 1,
                ProductId = 100,
                ProductName = "Producto A",
                Quantity = 1m,
                IsFractional = isFractional,
                UnitOfMeasure = unitOfMeasure,
                UnitPrice = itemUnitPrice.Value,
                Subtotal = itemUnitPrice.Value,
                UnitPriceBsS = itemUnitPrice.Value * 50m,
                SubtotalBsS = itemUnitPrice.Value * 50m
            });
        }

        return new SaleDto
        {
            Id = 1,
            Status = "OnHold",
            TotalUSD = items.Sum(i => i.Subtotal),
            TotalBsS = items.Sum(i => i.SubtotalBsS),
            TotalPaidUSD = totalPaid,
            AppliedRate = 50m,
            PriceListType = "Retail",
            CustomerName = "María Rodríguez",
            CustomerCedula = "V-12354444",
            Items = items,
            Payments = paidBsS > 0m
                ? new List<Core.DTOs.SalePaymentDto>
                {
                    new() { Amount = totalPaid, AmountBsS = paidBsS, ExchangeRate = 50m }
                }
                : new List<Core.DTOs.SalePaymentDto>()
        };
    }

    [Fact]
    public async Task LoadSale_PopulatesItemsAndSummary()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 10m, itemUnitPrice: 5m), exchangeRate: 50m);

        Assert.Single(vm.Items);
        Assert.Equal("Producto A", vm.Items[0].ProductName);
        Assert.Equal(5m, vm.Items[0].UnitPrice);
        Assert.Equal(5m, vm.Items[0].Subtotal);
        Assert.Equal("María Rodríguez · V-12354444", vm.Subheader);
        Assert.DoesNotContain("Total Abonado", vm.Subheader);
        Assert.False(string.IsNullOrWhiteSpace(vm.NewTotalText));
        Assert.False(string.IsNullOrWhiteSpace(vm.TotalPaidText));
        Assert.False(string.IsNullOrWhiteSpace(vm.RemainingText));
        Assert.Equal(250m, vm.OriginalTotalBsS);
        Assert.Equal(5m, vm.OriginalTotalUsd);
        Assert.Equal(250m, vm.NewTotalBsS);
        Assert.False(vm.IsDirty);
        Assert.False(vm.SaveCommand.CanExecute(null));
        vm.Dispose();
    }

    [Fact]
    public void Save_WhenNewTotalBelowPaid_SetsValidationError()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 100m, itemUnitPrice: 5m), exchangeRate: 50m);

        vm.SaveCommand.Execute(null);

        Assert.True(vm.HasValidationError);
        Assert.False(vm.HasChanges);
        Assert.Contains("no puede ser menor", vm.ValidationMessage);
        vm.Dispose();
    }

    [Fact]
    public void Save_WhenNewTotalCoversPaid_SetsHasChangesAndModifiedItems()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 2m, itemUnitPrice: 5m), exchangeRate: 50m);

        Assert.False(vm.SaveCommand.CanExecute(null));
        vm.Items[0].Quantity = 2m;
        Assert.True(vm.IsDirty);
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.SaveCommand.Execute(null);

        Assert.False(vm.HasValidationError);
        Assert.True(vm.HasChanges);
        Assert.NotNull(vm.ModifiedItems);
        var item = Assert.Single(vm.ModifiedItems!);
        Assert.Equal(100, item.ProductId);
        Assert.Equal(2m, item.Quantity);
        vm.Dispose();
    }

    [Fact]
    public void SelectSuggestion_WithExistingProduct_IncrementsQuantity()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 10m, itemUnitPrice: 5m), exchangeRate: 50m);

        vm.Suggestions = new List<ProductQuickInfoDto>
        {
            new ProductQuickInfoDto { Id = 100, Name = "Producto A", PriceUSD = 5m, PriceWholesaleUSD = 4m, MinWholesaleQuantity = 6m }
        };
        vm.SelectedSuggestion = vm.Suggestions[0];
        vm.SelectSuggestionCommand.Execute(null);

        var item = Assert.Single(vm.Items);
        Assert.Equal(2m, item.Quantity);
        vm.Dispose();
    }

    [Fact]
    public void SelectSuggestion_WithNewProduct_AddsItem()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m), exchangeRate: 50m);

        vm.Suggestions = new List<ProductQuickInfoDto>
        {
            new ProductQuickInfoDto { Id = 200, Name = "Producto B", PriceUSD = 3m, PriceWholesaleUSD = 2m, MinWholesaleQuantity = 6m }
        };
        vm.SelectedSuggestion = vm.Suggestions[0];
        vm.SelectSuggestionCommand.Execute(null);

        var item = Assert.Single(vm.Items);
        Assert.Equal(200, item.ProductId);
        Assert.Equal(1m, item.Quantity);
        vm.Dispose();
    }

    [Fact]
    public void RefreshSummary_ClassifiesZeroPaidPositiveRemaining()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m);

        Assert.False(vm.HasPaid);
        Assert.Equal(0m, vm.TotalPaidBsS);
        Assert.True(vm.RemainingIsPositive);
        Assert.False(vm.RemainingIsZero);
        Assert.False(vm.RemainingIsNegative);
        Assert.Equal(250m, vm.RemainingBsS);
        vm.Dispose();
    }

    [Fact]
    public void RefreshSummary_ClassifiesPaidAndZeroRemaining()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 5m, itemUnitPrice: 5m, paidBsS: 250m), exchangeRate: 50m);

        Assert.True(vm.HasPaid);
        Assert.True(vm.RemainingIsZero);
        Assert.False(vm.RemainingIsPositive);
        Assert.Equal(0m, vm.RemainingBsS);
        vm.Dispose();
    }

    [Fact]
    public void RefreshSummary_ClassifiesNegativeRemainingAsCustomerCredit()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 6m, itemUnitPrice: 5m, paidBsS: 300m), exchangeRate: 50m);

        Assert.True(vm.RemainingIsNegative);
        Assert.False(vm.RemainingIsZero);
        Assert.Equal(-50m, vm.RemainingBsS);
        Assert.False(vm.SaveCommand.CanExecute(null));
        vm.Dispose();
    }

    [Fact]
    public void QuantityChange_TracksDeltaDirtyAndSaveCanExecute()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m);

        Assert.False(vm.IsDirty);
        Assert.False(vm.HasTotalDelta);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.Items[0].Quantity = 2m;

        Assert.True(vm.IsDirty);
        Assert.True(vm.HasTotalDelta);
        Assert.True(vm.DeltaIsPositive);
        Assert.Equal(250m, vm.DeltaBsS);
        Assert.StartsWith("+", vm.DeltaText);
        Assert.True(vm.SaveCommand.CanExecute(null));

        vm.Items[0].Quantity = 1m;

        Assert.False(vm.IsDirty);
        Assert.False(vm.HasTotalDelta);
        Assert.False(vm.SaveCommand.CanExecute(null));
        vm.Dispose();
    }

    [Fact]
    public void FractionalItem_UsesFractionalStepAndRespectsMinimum()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(
            CreateSale(totalPaid: 0m, itemUnitPrice: 5m, isFractional: true, unitOfMeasure: UnitOfMeasureType.Kg),
            exchangeRate: 50m);

        var item = Assert.Single(vm.Items);
        Assert.True(item.IsFractional);
        Assert.Equal(0.100m, item.StepAmount);
        Assert.True(item.CanDecrease);

        item.DecreaseQuantityCommand.Execute(null);
        Assert.Equal(0.900m, item.Quantity);

        item.Quantity = 0.100m;
        Assert.False(item.CanDecrease);
        item.DecreaseQuantityCommand.Execute(null);
        Assert.Equal(0.100m, item.Quantity);
        vm.Dispose();
    }

    private static SaleDto CreateWholesaleSale(
        decimal quantity,
        decimal unitPrice,
        bool isCustomPrice = false,
        decimal retail = 10m,
        decimal wholesale = 8m,
        decimal minWholesale = 6m)
    {
        return new SaleDto
        {
            Id = 1,
            Status = "OnHold",
            PriceListType = "Wholesale",
            AppliedRate = 50m,
            CustomerName = "María Rodríguez",
            CustomerCedula = "V-12354444",
            Items = new List<SaleItemDto>
            {
                new()
                {
                    Id = 1,
                    ProductId = 700,
                    ProductName = "Harina Mayorista",
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                    Subtotal = quantity * unitPrice,
                    UnitPriceBsS = unitPrice * 50m,
                    SubtotalBsS = quantity * unitPrice * 50m,
                    RetailUnitPrice = retail,
                    WholesaleUnitPrice = wholesale,
                    MinWholesaleQuantity = minWholesale,
                    HasWholesale = true,
                    IsWholesaleApplied = !isCustomPrice && quantity >= minWholesale,
                    IsCustomPrice = isCustomPrice
                }
            },
            Payments = new List<Core.DTOs.SalePaymentDto>()
        };
    }

    [Fact]
    public void WholesaleLine_BelowMinimum_RepricesToRetailLive()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateWholesaleSale(quantity: 6m, unitPrice: 8m), exchangeRate: 50m);

        var item = Assert.Single(vm.Items);
        Assert.Equal(8m, item.UnitPrice);
        Assert.False(item.ShowsRetailFallback);

        item.Quantity = 2m;

        Assert.Equal(10m, item.UnitPrice);
        Assert.Equal(20m, item.Subtotal);
        Assert.True(item.ShowsRetailFallback);
        Assert.Equal("Aplicó Detal · mín. mayor: 6", item.RetailFallbackHint);
        Assert.Equal(1000m, vm.NewTotalBsS);
    }

    [Fact]
    public void WholesaleLine_BackToMinimum_ReappliesWholesaleAndHidesHint()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateWholesaleSale(quantity: 2m, unitPrice: 10m), exchangeRate: 50m);
        var item = Assert.Single(vm.Items);
        Assert.True(item.ShowsRetailFallback);

        item.Quantity = 6m;

        Assert.Equal(8m, item.UnitPrice);
        Assert.Equal(48m, item.Subtotal);
        Assert.False(item.ShowsRetailFallback);
        Assert.Equal(string.Empty, item.RetailFallbackHint);
        Assert.Equal(2400m, vm.NewTotalBsS);
    }

    [Fact]
    public void ManualPriceLine_KeepsApprovedPriceWhenQuantityChanges()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateWholesaleSale(quantity: 6m, unitPrice: 7m, isCustomPrice: true), exchangeRate: 50m);

        var item = Assert.Single(vm.Items);
        item.Quantity = 2m;

        Assert.Equal(7m, item.UnitPrice);
        Assert.Equal(14m, item.Subtotal);
        Assert.False(item.ShowsRetailFallback);
    }

    [Fact]
    public void Save_AfterFallingBelowMinimum_SendsRetailPrice()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateWholesaleSale(quantity: 6m, unitPrice: 8m), exchangeRate: 50m);

        vm.Items[0].Quantity = 2m;
        vm.SaveCommand.Execute(null);

        Assert.True(vm.HasChanges);
        var sent = Assert.Single(vm.ModifiedItems!);
        Assert.Equal(10m, sent.UnitPrice);
        Assert.Equal(2m, sent.Quantity);
        vm.Dispose();
    }

    [Fact]
    public void LegacyPayloadWithoutCatalogReferences_KeepsPersistedPrice()
    {
        var sale = CreateSale(totalPaid: 0m, itemUnitPrice: 9m);
        sale.PriceListType = "Wholesale";

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(sale, exchangeRate: 50m);

        var item = Assert.Single(vm.Items);
        item.Quantity = 2m;

        Assert.Equal(9m, item.UnitPrice);
        Assert.Equal(18m, item.Subtotal);
        Assert.False(item.ShowsRetailFallback);
        vm.Dispose();
    }

    [Fact]
    public void Cancel_WithSearchText_ClearsBeforeClosing()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m);
        bool closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        vm.SearchText = "harina";
        vm.CancelCommand.Execute(null);

        Assert.False(closed);
        Assert.Equal(string.Empty, vm.SearchText);

        vm.CancelCommand.Execute(null);
        Assert.True(closed);
        vm.Dispose();
    }

    [Fact]
    public void RemoveAllItems_ShowsEmptyStateAndDisablesSave()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m);

        vm.Items[0].RemoveItemCommand.Execute(null);

        Assert.True(vm.IsOrderEmpty);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Contains("0 productos", vm.ProductCountText);
        vm.Dispose();
    }

    [Fact]
    public async Task SubmitSearchOrScanAsync_ClearsSearchIncrementsOnRescanAndNeverTriggersSave()
    {
        var productServiceMock = new Mock<IProductService>();
        var scannedProduct = new ProductQuickInfoDto
        {
            Id = 205,
            SKU = "7591234567890",
            Name = "Harina Budare 900gr",
            PriceUSD = 1.50m,
            StockQuantity = 20m
        };

        productServiceMock
            .Setup(s => s.GetSuggestionsAsync("7591234567890", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProductQuickInfoDto> { scannedProduct });

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m, productServiceMock.Object);

        int focusCount = 0;
        vm.FocusSearchRequested += (_, _) => focusCount++;

        // First scan via Enter
        vm.SearchText = "7591234567890";
        await vm.SubmitSearchOrScanAsync();

        Assert.Equal(string.Empty, vm.SearchText);
        Assert.False(vm.IsSuggestionsOpen);
        Assert.False(vm.HasChanges);
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(1m, vm.Items.Single(i => i.ProductId == 205).Quantity);
        Assert.Equal(1, focusCount);

        // Second scan of the same product increments quantity
        vm.SearchText = "7591234567890";
        await vm.SubmitSearchOrScanAsync();

        Assert.Equal(string.Empty, vm.SearchText);
        Assert.Equal(2m, vm.Items.Single(i => i.ProductId == 205).Quantity);
        Assert.False(vm.HasChanges);
        Assert.Equal(2, focusCount);
        vm.Dispose();
    }

    [Fact]
    public async Task SubmitSearchOrScanAsync_WhenNotFound_SetsInlineMessageAndRequestsSelectAll()
    {
        var productServiceMock = new Mock<IProductService>();
        productServiceMock
            .Setup(s => s.GetSuggestionsAsync("999999", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProductQuickInfoDto>());

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m, productServiceMock.Object);

        bool selectAllRequested = false;
        vm.SelectAllSearchRequested += (_, _) => selectAllRequested = true;

        vm.SearchText = "999999";
        await vm.SubmitSearchOrScanAsync();

        Assert.True(vm.HasSearchNotFound);
        Assert.Equal("No se encontró ningún producto para ese código.", vm.SearchNotFoundMessage);
        Assert.True(selectAllRequested);
        Assert.False(vm.HasChanges);
        vm.Dispose();
    }

    [Fact]
    [Trait("Lane", "WpfUi")]
    public void EditSaleDialog_Calculates90PercentHeightAndLoadsInStaWithSearchFocus()
    {
        var size100 = EditSaleDialog.CalculateDialogSize(new Rect(0, 0, 1920, 1040));
        Assert.Equal(1600d, size100.Width);
        Assert.Equal(936d, size100.Height);

        var size125 = EditSaleDialog.CalculateDialogSize(new Rect(0, 0, 1536, 824));
        Assert.Equal(1536d * 0.85d, size125.Width, 2);
        Assert.Equal(824d * 0.90d, size125.Height, 2);

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dialog = new EditSaleDialog();
                dialog.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m);
                var searchBox = Assert.IsType<TextBox>(dialog.FindName("SearchTextBox"));
                Assert.NotNull(searchBox);
                dialog.Close();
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
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }
}