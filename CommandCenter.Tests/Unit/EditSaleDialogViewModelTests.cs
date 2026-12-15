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

    public static IEnumerable<object[]> CanonicalFractionalUnitSteps()
    {
        yield return new object[] { UnitOfMeasureType.Und, 1m };
        yield return new object[] { UnitOfMeasureType.Oz, 1m };
        yield return new object[] { UnitOfMeasureType.Kg, 0.100m };
        yield return new object[] { UnitOfMeasureType.Lt, 0.100m };
        yield return new object[] { UnitOfMeasureType.Lb, 0.250m };
        yield return new object[] { UnitOfMeasureType.Grs, 100m };
        yield return new object[] { UnitOfMeasureType.Ml, 100m };
    }

    [Theory]
    [MemberData(nameof(CanonicalFractionalUnitSteps))]
    public void StepAmount_WhenIsFractional_UsesCanonicalUnitStep(
        UnitOfMeasureType unitOfMeasure,
        decimal expectedStep)
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(
            CreateSale(totalPaid: 0m, itemUnitPrice: 5m, isFractional: true, unitOfMeasure: unitOfMeasure),
            exchangeRate: 50m);

        var item = Assert.Single(vm.Items);
        Assert.True(item.IsFractional);
        Assert.Equal(unitOfMeasure, item.UnitOfMeasure);
        Assert.Equal(expectedStep, item.StepAmount);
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
    public void ManualPriceLine_ExposesLockBadgeAndFixedQuantity()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateManualSale(), exchangeRate: 50m);

        var item = Assert.Single(vm.Items);
        Assert.True(item.IsManualPrice);
        Assert.True(item.IsQuantityLocked);
        Assert.Equal("3", item.LockedQuantityText);
        Assert.Equal(7m, item.UnitPrice);
        Assert.Equal(21m, item.Subtotal);
        Assert.Equal(1050m, vm.NewTotalBsS);
        vm.Dispose();
    }

    [Fact]
    public void ManualPriceLine_KeyboardQuantityCommandsAreIgnored()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateManualSale(), exchangeRate: 50m);
        var item = Assert.Single(vm.Items);

        item.IncreaseQuantityCommand.Execute(null);
        item.DecreaseQuantityCommand.Execute(null);

        Assert.Equal(3m, item.Quantity);
        Assert.Equal(7m, item.UnitPrice);
        Assert.Equal(1050m, vm.NewTotalBsS);
        vm.Dispose();
    }

    [Fact]
    public void QuantityCommand_ReachesWholesaleMinimum_ReappliesMayorLive()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateWholesaleSale(quantity: 5m, unitPrice: 10m), exchangeRate: 50m);
        var item = Assert.Single(vm.Items);

        Assert.Equal(10m, item.UnitPrice);
        item.IncreaseQuantityCommand.Execute(null);

        Assert.Equal(6m, item.Quantity);
        Assert.Equal(8m, item.UnitPrice);
        Assert.Equal(48m, item.Subtotal);
        Assert.False(item.ShowsRetailFallback);
        vm.Dispose();
    }

    [Fact]
    public void AddingSameSku_WhenOnlyManualLineExists_AppendsSeparateCatalogLine()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateManualSale(), exchangeRate: 50m);

        vm.Suggestions = new List<ProductQuickInfoDto>
        {
            new() { Id = 700, Name = "Harina Mayorista", PriceRetailUSD = 10m, PriceWholesaleUSD = 8m, MinWholesaleQuantity = 6m, HasWholesale = true }
        };
        vm.SelectedSuggestion = vm.Suggestions[0];
        vm.SelectSuggestionCommand.Execute(null);

        Assert.Equal(2, vm.Items.Count);
        var manual = vm.Items[0];
        Assert.Equal(3m, manual.Quantity);
        Assert.Equal(7m, manual.UnitPrice);

        var catalog = vm.Items[1];
        Assert.False(catalog.IsManualPrice);
        Assert.Equal(0, catalog.SaleItemId);
        Assert.Equal(1m, catalog.Quantity);
        Assert.Equal(10m, catalog.UnitPrice);
        Assert.True(vm.IsDirty);
        Assert.Equal(1550m, vm.NewTotalBsS);
        vm.Dispose();
    }

    [Fact]
    public void AddingSameSku_WhenCatalogLineExists_IncrementsCatalogLineAndLeavesManualUntouched()
    {
        var sale = CreateManualSale();
        sale.Items.Add(new SaleItemDto
        {
            Id = 11,
            ProductId = 700,
            ProductName = "Harina Mayorista",
            Quantity = 1m,
            UnitPrice = 10m,
            UnitPriceBsS = 500m,
            Subtotal = 10m,
            SubtotalBsS = 500m,
            RetailUnitPrice = 10m,
            WholesaleUnitPrice = 8m,
            MinWholesaleQuantity = 6m,
            HasWholesale = true
        });

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(sale, exchangeRate: 50m);

        vm.Suggestions = new List<ProductQuickInfoDto>
        {
            new() { Id = 700, Name = "Harina Mayorista", PriceRetailUSD = 10m, PriceWholesaleUSD = 8m, MinWholesaleQuantity = 6m, HasWholesale = true }
        };
        vm.SelectedSuggestion = vm.Suggestions[0];
        vm.SelectSuggestionCommand.Execute(null);

        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(3m, vm.Items[0].Quantity);
        Assert.Equal(7m, vm.Items[0].UnitPrice);
        Assert.Equal(2m, vm.Items[1].Quantity);
        vm.Dispose();
    }

    [Fact]
    public void DeletingManualLine_IsAllowed()
    {
        var sale = CreateManualSale();
        sale.Items.Add(new SaleItemDto
        {
            Id = 11,
            ProductId = 800,
            ProductName = "Arroz Primor",
            Quantity = 2m,
            UnitPrice = 10m,
            UnitPriceBsS = 500m,
            Subtotal = 20m,
            SubtotalBsS = 1000m,
            RetailUnitPrice = 10m
        });

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(sale, exchangeRate: 50m);

        vm.Items[0].RemoveItemCommand.Execute(null);

        var remaining = Assert.Single(vm.Items);
        Assert.Equal(800, remaining.ProductId);
        Assert.True(vm.IsDirty);
        Assert.True(vm.SaveCommand.CanExecute(null));
        vm.Dispose();
    }

    [Fact]
    public void Save_SendsManualIdentityAndSeparateCatalogLine()
    {
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateManualSale(), exchangeRate: 50m);

        vm.Suggestions = new List<ProductQuickInfoDto>
        {
            new() { Id = 700, Name = "Harina Mayorista", PriceRetailUSD = 10m, PriceWholesaleUSD = 8m, MinWholesaleQuantity = 6m, HasWholesale = true }
        };
        vm.SelectedSuggestion = vm.Suggestions[0];
        vm.SelectSuggestionCommand.Execute(null);

        vm.SaveCommand.Execute(null);

        Assert.True(vm.HasChanges);
        var sent = vm.ModifiedItems!.ToList();
        Assert.Equal(2, sent.Count);
        var manual = Assert.Single(sent, i => i.SaleItemId == 10);
        Assert.Equal(3m, manual.Quantity);
        Assert.Equal(7m, manual.UnitPrice);
        var catalog = Assert.Single(sent, i => i.SaleItemId == 0);
        Assert.Equal(1m, catalog.Quantity);
        Assert.Equal(10m, catalog.UnitPrice);
        vm.Dispose();
    }

    private static SaleDto CreateManualSale(decimal quantity = 3m, decimal manualPrice = 7m)
    {
        return new SaleDto
        {
            Id = 1,
            Status = "OnHold",
            PriceListType = "Retail",
            AppliedRate = 50m,
            CustomerName = "María Rodríguez",
            CustomerCedula = "V-12354444",
            Items = new List<SaleItemDto>
            {
                new()
                {
                    Id = 10,
                    ProductId = 700,
                    ProductName = "Harina Mayorista",
                    Quantity = quantity,
                    UnitPrice = manualPrice,
                    UnitPriceBsS = manualPrice * 50m,
                    Subtotal = quantity * manualPrice,
                    SubtotalBsS = quantity * manualPrice * 50m,
                    RetailUnitPrice = 10m,
                    WholesaleUnitPrice = 8m,
                    MinWholesaleQuantity = 6m,
                    HasWholesale = true,
                    IsCustomPrice = true,
                    PriceSource = "Manual"
                }
            },
            Payments = new List<Core.DTOs.SalePaymentDto>()
        };
    }

    [Fact]
    public void ManualPriceLine_BypassesCashRoundingHelper()
    {
        var sale = CreateRoundingSale(
            new SaleItemDto
            {
                Id = 10,
                ProductId = 700,
                ProductName = "Harina Manual",
                Quantity = 5m,
                UnitPrice = 1m,
                UnitPriceBsS = 940m,
                RetailUnitPrice = 1m,
                IsCustomPrice = true,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(sale, exchangeRate: 939.56m);

        var item = Assert.Single(vm.Items);
        Assert.Equal(939.56m, item.UnitPriceBsS);
        Assert.Equal(4697.80m, item.SubtotalBsS);
        Assert.Equal(4697.80m, vm.NewTotalBsS);
        Assert.Equal(5m, vm.NewTotalUsd);
        vm.Dispose();
    }

    [Fact]
    public void MixedOrder_KeepsCashRoundingOnlyOnCatalogLines()
    {
        var sale = CreateRoundingSale(
            new SaleItemDto
            {
                Id = 10,
                ProductId = 700,
                ProductName = "Harina Manual",
                Quantity = 5m,
                UnitPrice = 1m,
                UnitPriceBsS = 940m,
                RetailUnitPrice = 1m,
                IsCustomPrice = true,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            },
            new SaleItemDto
            {
                Id = 11,
                ProductId = 800,
                ProductName = "Arroz Detal",
                Quantity = 1m,
                UnitPrice = 2m,
                UnitPriceBsS = 1880m,
                RetailUnitPrice = 2m,
                RoundingRuleCashBs = RoundingRuleType.VesCashFriendlyInteger
            });

        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(sale, exchangeRate: 939.56m);

        Assert.Equal(939.56m, vm.Items[0].UnitPriceBsS);
        Assert.Equal(4697.80m, vm.Items[0].SubtotalBsS);
        // 2,00 × 939,56 = 1.879,12; regla de enteros nunca-hacia-abajo → 1.880.
        Assert.Equal(1880m, vm.Items[1].UnitPriceBsS);
        Assert.Equal(6577.80m, vm.NewTotalBsS);
        vm.Dispose();
    }

    private static SaleDto CreateRoundingSale(params SaleItemDto[] items)
    {
        return new SaleDto
        {
            Id = 1,
            Status = "OnHold",
            PriceListType = "Retail",
            AppliedRate = 939.56m,
            CustomerName = "María Rodríguez",
            CustomerCedula = "V-12354444",
            Items = items.ToList(),
            Payments = new List<Core.DTOs.SalePaymentDto>()
        };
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
    public async Task SubmitSearchOrScanCommand_WithSelectedSuggestion_AddsItWithoutQuerying()
    {
        var productServiceMock = new Mock<IProductService>();
        var vm = new EditSaleDialogViewModel();
        vm.LoadSale(CreateSale(totalPaid: 0m, itemUnitPrice: 5m), exchangeRate: 50m, productServiceMock.Object);

        var selected = new ProductQuickInfoDto
        {
            Id = 42,
            Name = "Harina PAN",
            SKU = "HP1",
            PriceUSD = 1.2m,
            PriceRetailUSD = 1.2m,
            PriceBsS = 60m,
            IsActive = true
        };

        Assert.True(vm.SubmitSearchOrScanCommand.CanExecute(null));
        Assert.True(vm.SubmitSearchOrScanCommand.CanExecute(selected));

        await vm.SubmitSearchOrScanCommand.ExecuteAsync(selected);

        Assert.Contains(vm.Items, item => item.ProductId == 42);
        Assert.Equal(string.Empty, vm.SearchText);
        Assert.Empty(vm.Suggestions);
        Assert.False(vm.IsSuggestionsOpen);
        productServiceMock.Verify(
            s => s.GetSuggestionsAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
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
                var searchBox = Assert.IsType<Desktop.Client.Controls.ProductSearchBox>(dialog.FindName("ProductSearch"));
                Assert.NotNull(searchBox);
                searchBox.FocusInput();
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