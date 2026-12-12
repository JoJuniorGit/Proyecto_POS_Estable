using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.Messaging;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Regresión del commit de cantidad tipeada en el carrito POS WPF: la columna Cant. es una
/// DataGridTemplateColumn, y WPF entrega su ContentPresenter como EditingElement (no el TextBox).
/// El handler debe confirmar el texto del binding QuantityText para que el servidor recalcule la
/// línea con la lista Mayor cuando se cumple la cantidad mínima.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class PosCartTypedQuantityCommitTests
{
    private const decimal Rate = 842.21m;

    [Fact]
    public void CellEditEnding_WithTemplateColumnPresenter_CommitsTypedQuantityAndAppliesWholesale()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            CartViewModel? cart = null;
            PosViewModel? posVm = null;
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var initial = PendingSale(quantity: 1m, unitPrice: 10m);
                var updated = PendingSale(quantity: 6m, unitPrice: 8m);
                updated.Items[0].IsWholesaleApplied = true;

                var mockSales = new Mock<ISalesService>();
                mockSales
                    .Setup(s => s.UpdateItemQuantityAsync(101, 1, 6m, Rate))
                    .ReturnsAsync(updated);
                var mockRate = new Mock<IExchangeRateService>();
                mockRate.SetupGet(r => r.CurrentRate).Returns(Rate);

                cart = new CartViewModel(mockSales.Object, mockRate.Object);
                // Aísla el carrito del bus global compartido entre pruebas.
                WeakReferenceMessenger.Default.UnregisterAll(cart);
                cart.CurrentSale = initial;

                var itemVm = cart.CartItems.Single();
                // El TextBox del CellEditingTemplate escribe QuantityText por PropertyChanged.
                itemVm.QuantityText = "6";

                posVm = new PosViewModel(
                    mockSales.Object,
                    new Mock<IProductService>().Object,
                    new Mock<IPaymentService>().Object,
                    mockRate.Object,
                    cart);

                var view = new PosView { DataContext = posVm };
                var args = new DataGridCellEditEndingEventArgs(
                    new DataGridTemplateColumn(),
                    new DataGridRow { DataContext = itemVm },
                    new ContentPresenter(),
                    DataGridEditAction.Commit);

                var handler = typeof(PosView).GetMethod(
                    "DataGrid_CellEditEnding",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(handler);
                handler!.Invoke(view, new object?[] { new DataGrid(), args });

                mockSales.Verify(s => s.UpdateItemQuantityAsync(101, 1, 6m, Rate), Times.Once);
                var line = cart.CartItems.Single();
                Assert.True(line.IsWholesaleApplied);
                Assert.Equal(8m, line.UnitPrice);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                posVm?.Dispose();
                cart?.Dispose();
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

    private static SaleDto PendingSale(decimal quantity, decimal unitPrice)
    {
        return new SaleDto
        {
            Id = 101,
            Status = "Pending",
            PriceListType = "Wholesale",
            AppliedRate = Rate,
            Items = new List<SaleItemDto>
            {
                new()
                {
                    Id = 1,
                    ProductId = 1,
                    ProductName = "Producto Mayor",
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                    Subtotal = quantity * unitPrice,
                    UnitPriceBsS = unitPrice * Rate,
                    SubtotalBsS = quantity * unitPrice * Rate,
                },
            },
        };
    }
}
