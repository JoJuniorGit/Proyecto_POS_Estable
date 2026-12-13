using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El modal de devoluciones separa una línea de factura en filas Entregado / En custodia sin
/// duplicar el SaleItemId al confirmar.
/// </summary>
public class RegisterReturnRowsTests
{
    private static ReturnableSaleDto BuildSale()
    {
        return new ReturnableSaleDto
        {
            SaleId = 77,
            InvoiceNumber = 1077,
            CustomerId = 5,
            CustomerName = "María Cliente",
            CustomerCedula = "V-12345678",
            IsGeneralCustomer = false,
            OriginalExchangeRate = 50m,
            IsDual = true,
            IsWithinReturnWindow = true,
            IsEligible = true,
            Items =
            {
                new ReturnableSaleItemDto
                {
                    OriginalOrderItemId = 901,
                    ProductId = 1,
                    ProductName = "Solo entregado",
                    OriginalQuantity = 2m,
                    DeliveredQuantity = 2m,
                    AvailableDeliveredQuantity = 2m,
                    AvailableCustodyQuantity = 0m,
                    TotalAvailableToReturnQuantity = 2m,
                    OriginalUnitPriceBsS = 500m,
                    OriginalUnitPriceUsd = 10m
                },
                new ReturnableSaleItemDto
                {
                    OriginalOrderItemId = 902,
                    ProductId = 2,
                    ProductName = "Solo custodia",
                    OriginalQuantity = 3m,
                    DeliveredQuantity = 0m,
                    AvailableDeliveredQuantity = 0m,
                    AvailableCustodyQuantity = 3m,
                    TotalAvailableToReturnQuantity = 3m,
                    OriginalUnitPriceBsS = 500m,
                    OriginalUnitPriceUsd = 10m
                },
                new ReturnableSaleItemDto
                {
                    OriginalOrderItemId = 903,
                    ProductId = 3,
                    ProductName = "Mixto",
                    OriginalQuantity = 5m,
                    DeliveredQuantity = 2m,
                    AvailableDeliveredQuantity = 2m,
                    AvailableCustodyQuantity = 3m,
                    TotalAvailableToReturnQuantity = 5m,
                    OriginalUnitPriceBsS = 500m,
                    OriginalUnitPriceUsd = 10m
                }
            }
        };
    }

    private static Mock<ISalesReturnClientService> BuildService()
    {
        var service = new Mock<ISalesReturnClientService>();
        service.Setup(s => s.GetReturnableSaleAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildSale());
        service.Setup(s => s.PreviewReturnAsync(77, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto
            {
                OriginalSaleId = 77,
                TotalReturnedBsS = 500m,
                TotalReturnedUsd = 10m
            });
        service.Setup(s => s.ExecuteReturnAsync(
                77,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 1,
                ReturnNumber = "DEV-00001",
                OriginalOrderId = 77,
                ResolutionType = SalesReturnResolutionType.StoreCredit
            });
        return service;
    }

    [Fact]
    public async Task Rows_SplitPureAndMixedItemsByOrigin()
    {
        var service = BuildService();
        using var vm = new RegisterReturnViewModel(77, service.Object, new Mock<IDialogService>().Object);
        await vm.InitializeAsync();

        Assert.Equal(4, vm.Rows.Count);
        Assert.Single(vm.Rows, r => r.ProductName == "Solo entregado" && r.IsDelivered);
        Assert.Single(vm.Rows, r => r.ProductName == "Solo custodia" && r.IsCustody);
        Assert.Equal(2, vm.Rows.Count(r => r.ProductName == "Mixto"));

        var custodyOnly = vm.Rows.Single(r => r.ProductName == "Solo custodia");
        Assert.Equal("3", custodyOnly.AvailableDisplay);
        Assert.False(custodyOnly.MermaEnabled);
        Assert.Equal("En custodia · sin +stock", custodyOnly.OriginLabel);
        Assert.True(custodyOnly.ShowOriginPill);

        var mixedDelivered = vm.Rows.Single(r => r.ProductName == "Mixto" && r.IsDelivered);
        var mixedCustody = vm.Rows.Single(r => r.ProductName == "Mixto" && r.IsCustody);
        Assert.True(mixedDelivered.ShowOriginPill);
        Assert.Equal("Entregado", mixedDelivered.OriginLabel);
        Assert.Equal("2", mixedDelivered.AvailableDisplay);
        Assert.Equal("3", mixedCustody.AvailableDisplay);
        Assert.False(mixedCustody.MermaEnabled);
    }

    [Fact]
    public async Task Rows_ShareStateWithTheLineAndConsolidateThePayloadBySaleItemId()
    {
        var service = BuildService();
        CreateSalesReturnRequest? captured = null;
        service.Setup(s => s.ExecuteReturnAsync(
                77,
                It.IsAny<CreateSalesReturnRequest>(),
                null,
                It.IsAny<SalesReturnClaimClientContext?>(),
                It.IsAny<CancellationToken>()))
            .Callback<int, CreateSalesReturnRequest, string?, SalesReturnClaimClientContext?, CancellationToken>(
                (_, request, _, _, _) => captured = request)
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 1,
                ReturnNumber = "DEV-00001",
                OriginalOrderId = 77,
                ResolutionType = SalesReturnResolutionType.StoreCredit
            });

        using var vm = new RegisterReturnViewModel(77, service.Object, new Mock<IDialogService>().Object);
        await vm.InitializeAsync();

        var mixedDelivered = vm.Rows.Single(r => r.ProductName == "Mixto" && r.IsDelivered);
        var mixedCustody = vm.Rows.Single(r => r.ProductName == "Mixto" && r.IsCustody);
        mixedDelivered.MainQtyText = "1";
        mixedDelivered.MermaQtyText = "1";
        mixedCustody.MainQtyText = "2";

        var line = vm.Lines.Single(l => l.ProductName == "Mixto");
        Assert.Equal(1m, line.GoodConditionQty);
        Assert.Equal(1m, line.DamagedMermaQty);
        Assert.Equal(2m, line.CustodyReleasedQty);
        Assert.Contains("Reingresa 1 al stock", vm.ImpactSummary);
        Assert.Contains("Libera 2 de custodia", vm.ImpactSummary);

        vm.Notes = "Mixta: 1 buena, 1 merma y 2 de custodia";
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        var sent = Assert.Single(captured!.Items);
        Assert.Equal(903, sent.OriginalOrderItemId);
        Assert.Equal(1m, sent.GoodConditionQty);
        Assert.Equal(1m, sent.DamagedMermaQty);
        Assert.Equal(2m, sent.CustodyReleasedQty);
    }

    [Fact]
    public async Task RowMax_FillsOnlyItsOwnOriginAndFillAllCoversEveryVisibleRow()
    {
        var service = BuildService();
        using var vm = new RegisterReturnViewModel(77, service.Object, new Mock<IDialogService>().Object);
        await vm.InitializeAsync();

        var mixedCustody = vm.Rows.Single(r => r.ProductName == "Mixto" && r.IsCustody);
        mixedCustody.FillMaxCommand.Execute(null);
        var mixedLine = vm.Lines.Single(l => l.ProductName == "Mixto");
        Assert.Equal(3m, mixedLine.CustodyReleasedQty);
        Assert.Equal(0m, mixedLine.GoodConditionQty);

        vm.FillAllMaxCommand.Execute(null);
        Assert.Equal(2m, mixedLine.GoodConditionQty);
        Assert.Equal(3m, mixedLine.CustodyReleasedQty);
        Assert.Equal(2m, vm.Lines.Single(l => l.ProductName == "Solo entregado").GoodConditionQty);
        Assert.Equal(3m, vm.Lines.Single(l => l.ProductName == "Solo custodia").CustodyReleasedQty);
    }
}
