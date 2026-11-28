using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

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
}