using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Behaviors;
using Desktop.Client.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class DesktopMoneyParserTests
{
    [Theory]
    [InlineData("1,5", 1.5)]
    [InlineData("1.5", 1.5)]
    [InlineData("1.500", 1.5)]
    [InlineData("1,500", 1.5)]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("1.234.567,89", 1234567.89)]
    [InlineData("1,234,567.89", 1234567.89)]
    [InlineData("Bs.S 1.234,56", 1234.56)]
    [InlineData("$ 1,234.56", 1234.56)]
    [InlineData("-1.234,56", -1234.56)]
    [InlineData("-$ 1.500", -1.5)]
    [InlineData("72915", 72915)]
    [InlineData(",50", 0.50)]
    [InlineData(".50", 0.50)]
    public void TryParse_ValidInputs_ReturnsExpectedDecimal(string input, double expectedDouble)
    {
        decimal expected = (decimal)expectedDouble;

        Assert.True(DesktopMoneyParser.TryParse(input, out var parsed));
        Assert.Equal(expected, parsed);
        Assert.Equal(expected, DesktopMoneyParser.ParseOrZero(input));
        Assert.Equal(expected, NumericCalculatorBehavior.ParseAmount(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1.2.3")]
    [InlineData("12.34.56")]
    [InlineData("1,234.567,89")]
    [InlineData("1.234.")]
    [InlineData(".234,56")]
    [InlineData("1,,5")]
    [InlineData("1..5")]
    [InlineData("1.,5")]
    [InlineData("1,.5")]
    [InlineData("$")]
    public void TryParse_MalformedOrInvalidInputs_ReturnsFalseAndZero(string? input)
    {
        Assert.False(DesktopMoneyParser.TryParse(input, out var parsed));
        Assert.Equal(0m, parsed);
        Assert.Equal(0m, DesktopMoneyParser.ParseOrZero(input));
    }

    [Fact]
    public void ExchangeRateViewModel_TryParseRate_TreatsSingleDotThreeDigitsAsDecimalNotThousands()
    {
        Assert.True(ExchangeRateViewModel.TryParseRate("36.500", out var rate));
        Assert.Equal(36.5m, rate);

        Assert.True(ExchangeRateViewModel.TryParseRate("36,500", out var rateComma));
        Assert.Equal(36.5m, rateComma);

        Assert.False(ExchangeRateViewModel.TryParseRate("1.2.3", out _));
    }

    [Theory]
    [InlineData("1,5", 1.5)]
    [InlineData("1.5", 1.5)]
    [InlineData("1.500", 1.5)]
    [InlineData("1,500", 1.5)]
    [InlineData("1.5000", 0)]
    [InlineData("1.2.3", 0)]
    [InlineData("abc", 0)]
    public void CartItemViewModel_QuantityText_ParsesThroughQuantityInputParserWithoutMultiplying(
        string text,
        double expectedDouble)
    {
        decimal expected = (decimal)expectedDouble;
        var item = new CartItemViewModel(
            new SaleItemDto { Id = 1, ProductId = 1, ProductName = "Queso", Quantity = 1m, IsFractional = true, UnitOfMeasure = UnitOfMeasureType.Kg, UnitPrice = 10m },
            onQuantityChanged: () => { },
            currentRate: 50m,
            isHistorical: false);

        item.QuantityText = text;

        Assert.Equal(expected, item.Model.Quantity);
    }

    [Fact]
    public async Task CartViewModel_CommitItemQuantityFromTextAsync_RejectsFourDecimalsCleanlyInsteadOfMultiplying()
    {
        var mockSales = new Mock<ISalesService>();
        mockSales.Setup(s => s.UpdateItemQuantityAsync(101, 1, 1.5m, 50m))
            .ReturnsAsync(new SaleDto { Id = 101, Status = "Pending", Items = new List<SaleItemDto> { new() { Id = 1, Quantity = 1.5m, UnitOfMeasure = UnitOfMeasureType.Kg } } });
        mockSales.Setup(s => s.UpdateItemQuantityAsync(101, 1, 1m, 50m))
            .ReturnsAsync(new SaleDto { Id = 101, Status = "Pending", Items = new List<SaleItemDto> { new() { Id = 1, Quantity = 1m, UnitOfMeasure = UnitOfMeasureType.Kg } } });

        var mockRate = new Mock<IExchangeRateService>();
        mockRate.SetupGet(r => r.CurrentRate).Returns(50m);

        using var cart = new CartViewModel(mockSales.Object, mockRate.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        cart.CurrentSale = new SaleDto
        {
            Id = 101,
            Status = "Pending",
            Items = new List<SaleItemDto> { new() { Id = 1, ProductId = 1, Quantity = 1m, IsFractional = true, UnitOfMeasure = UnitOfMeasureType.Kg } }
        };

        await cart.CommitItemQuantityFromTextAsync(1, "1.500");
        mockSales.Verify(s => s.UpdateItemQuantityAsync(101, 1, 1.5m, 50m), Times.Once);

        // 4 decimals fails QuantityInputParser cleanly -> reverts to 1m rather than 15000m.
        await cart.CommitItemQuantityFromTextAsync(1, "1.5000");
        mockSales.Verify(s => s.UpdateItemQuantityAsync(101, 1, 1m, 50m), Times.Once);
    }

    [Fact]
    public async Task StockCountViewModel_EditItemAsync_ParsesValidQuantitiesAndRejectsFourDecimalsOrEmpty()
    {
        var service = new Mock<IStockCountClientService>();
        service.Setup(s => s.ListAsync(It.IsAny<StockCountStatus?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StockCountSessionDto>
            {
                new(1, "Conteo 1", StockCountStatus.Open, null, null, 1, "u1", DateTime.UtcNow, null, null)
            });
        var item = new StockCountItemDto(10, "SKU-1", "Queso", 1m, DateTime.UtcNow);
        service.Setup(s => s.GetDetailAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockCountDetailDto(
                new(1, "Conteo 1", StockCountStatus.Open, null, null, 1, "u1", DateTime.UtcNow, null, null),
                new List<StockCountItemDto> { item }));
        service.Setup(s => s.SetCountedQuantityAsync(1, 10, It.IsAny<decimal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int _, int _, decimal q, CancellationToken _) => item with { CountedQuantity = q });
        service.Setup(s => s.GetReviewAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockCountReviewDto(
                1, StockCountStatus.Open, TheoreticalIsPreview: true,
                Items: new List<StockCountReviewItemDto>(),
                TotalSurplusQuantity: 0m, TotalShortageQuantity: 0m,
                TotalSurplusValueUsd: 0m, TotalShortageValueUsd: 0m, NetValueUsd: 0m,
                UnscannedInScopeCount: 0));
        var categories = new Mock<ICategoryService>();
        categories.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CategoryDto>());

        var inputs = new Queue<string?>(new[] { "1,5", "1.500", "1.5000", "   " });
        var dialogs = new Mock<IDialogService>();
        dialogs.Setup(d => d.ShowTextInputAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(() => inputs.Dequeue());

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });

        using var vm = new StockCountViewModel(service.Object, categories.Object, dialogs.Object, session);
        await vm.EnsureLoadedAsync();
        await vm.SelectSessionCommand.ExecuteAsync(vm.Sessions[0]);
        var row = vm.Items[0];

        await vm.EditItemCommand.ExecuteAsync(row); // "1,5" -> 1.5
        await vm.EditItemCommand.ExecuteAsync(row); // "1.500" -> 1.5
        await vm.EditItemCommand.ExecuteAsync(row); // "1.5000" -> rejected
        await vm.EditItemCommand.ExecuteAsync(row); // "   " -> rejected

        service.Verify(s => s.SetCountedQuantityAsync(1, 10, 1.5m, It.IsAny<CancellationToken>()), Times.Exactly(2));
        service.Verify(s => s.SetCountedQuantityAsync(1, 10, It.Is<decimal>(q => q != 1.5m), It.IsAny<CancellationToken>()), Times.Never);
        dialogs.Verify(d => d.ShowWarning("Cantidad inválida", It.IsAny<string>()), Times.Exactly(2));
    }
}
