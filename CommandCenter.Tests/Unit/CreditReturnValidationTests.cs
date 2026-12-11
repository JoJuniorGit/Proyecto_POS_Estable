using System.Collections.Generic;
using System.Linq;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T4 (F3, S5/S7): superficie del VM de línea y del contador de motivo para la devolución CxC.
/// </summary>
public class CreditReturnValidationTests
{
    private static CreditReturnLineViewModel Line(bool isFractional, decimal soldQuantity)
        => new(new SaleItemDto
        {
            Id = 1,
            ProductId = 1,
            ProductName = "Producto",
            Quantity = soldQuantity,
            IsFractional = isFractional,
            UnitOfMeasure = isFractional ? UnitOfMeasureType.Kg : UnitOfMeasureType.Und,
            UnitPrice = 10m
        });

    private static CreditReturnDialogViewModel ViewModel()
        => new(
            new Mock<ISalesService>().Object,
            new Mock<IDialogService>().Object,
            new CreditReceivableClientItemDto
            {
                ReceivableId = 3,
                CustomerId = 7,
                CustomerName = "Ana Pérez",
                SaleId = 11,
                InvoiceNumber = 21,
                OriginalUSD = 100m,
                BalanceUSD = 40m,
                Status = "Parcial"
            },
            new SaleDto
            {
                Id = 11,
                Items = new List<SaleItemDto>
                {
                    new()
                    {
                        Id = 4,
                        ProductId = 1,
                        ProductName = "Producto",
                        Quantity = 2m,
                        IsFractional = false,
                        UnitPrice = 50m
                    }
                }
            });

    [Fact]
    public void Line_ExposesWhetherItsProductIsFractional()
    {
        Assert.False(Line(isFractional: false, soldQuantity: 2m).IsFractional);
        Assert.True(Line(isFractional: true, soldQuantity: 1.5m).IsFractional);
    }

    [Fact]
    public void UseMaxCommand_SetsTheLineToItsSoldMaximum()
    {
        var line = Line(isFractional: true, soldQuantity: 1.5m);

        line.UseMaxCommand.Execute(null);

        Assert.Equal("1.5", line.QuantityText);
        Assert.Equal(1.5m, line.Quantity);
    }

    [Fact]
    public void ReasonCounter_TracksTheCurrentReasonLength()
    {
        var vm = ViewModel();

        Assert.Equal("0 / 500", vm.ReasonCounterDisplay);

        vm.Reason = "Producto dañado";

        Assert.Equal("15 / 500", vm.ReasonCounterDisplay);
        Assert.Equal(15, vm.ReasonLength);
    }
}
