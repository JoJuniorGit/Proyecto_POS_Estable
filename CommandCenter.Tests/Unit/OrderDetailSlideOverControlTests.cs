using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommandCenter.Tests.Fixtures;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Desktop.Client.Views.Shared;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class OrderDetailSlideOverControlTests
{
    [Fact]
    public void DualCurrencyRows_WhenProfileIsSingle_AreHiddenAndRestoredInDual()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var control = new OrderDetailSlideOverControl
                {
                    IsOpen = true,
                    Model = new OrderDetailDrawerModel { IsDualCurrency = false }
                };

                control.Measure(new Size(600, 800));
                control.Arrange(new Rect(0, 0, 600, 800));
                control.UpdateLayout();

                var rateRow = Assert.IsType<Grid>(control.FindName("RateRow"));
                var secondaryRow = Assert.IsType<Grid>(control.FindName("SecondaryTotalRow"));
                Assert.Equal(Visibility.Collapsed, rateRow.Visibility);
                Assert.Equal(Visibility.Collapsed, secondaryRow.Visibility);

                control.Model = new OrderDetailDrawerModel { IsDualCurrency = true };
                control.UpdateLayout();

                Assert.Equal(Visibility.Visible, rateRow.Visibility);
                Assert.Equal(Visibility.Visible, secondaryRow.Visibility);
            }
            catch (Exception exception)
            {
                failure = exception;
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

    [Fact]
    public void OptionalSlots_ToggleBetweenDefaultAndSpecializedBodyAndWidth()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var control = new OrderDetailSlideOverControl
                {
                    IsOpen = true,
                    Model = new OrderDetailDrawerModel
                    {
                        IsDualCurrency = true,
                        ShowRateRow = false,
                        SummaryLabel = "Pendiente por entregar",
                        SummaryValue = "1 producto · 1 unidad",
                        RateFormatted = string.Empty
                    }
                };

                control.Measure(new Size(1280, 820));
                control.Arrange(new Rect(0, 0, 1280, 820));
                control.UpdateLayout();

                var drawerPanel = Assert.IsType<Border>(control.FindName("DrawerPanel"));
                var defaultBody = Assert.IsType<StackPanel>(control.FindName("DefaultBodyPanel"));
                var customBody = Assert.IsType<ContentPresenter>(control.FindName("CustomBodyPresenter"));
                var summaryRow = Assert.IsType<Grid>(control.FindName("SummaryRow"));
                var rateRow = Assert.IsType<Grid>(control.FindName("RateRow"));

                Assert.Equal(520d, drawerPanel.Width);
                Assert.Equal(Visibility.Visible, defaultBody.Visibility);
                Assert.Equal(Visibility.Collapsed, customBody.Visibility);
                Assert.Equal(Visibility.Visible, summaryRow.Visibility);
                Assert.Equal(Visibility.Collapsed, rateRow.Visibility);

                control.DrawerWidth = 580d;
                control.BodyContent = new TextBlock { Text = "Custodia especializada" };
                control.OperatorActionContent = new Button { Content = "Copiar" };
                control.UpdateLayout();

                Assert.Equal(580d, drawerPanel.Width);
                Assert.Equal(Visibility.Collapsed, defaultBody.Visibility);
                Assert.Equal(Visibility.Visible, customBody.Visibility);
            }
            catch (Exception exception)
            {
                failure = exception;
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

    [Theory]
    [InlineData(1280, 820)] // 100% DPI
    [InlineData(1024, 656)] // 125% DPI logical viewport
    public void PendingPickupsView_RendersFullWidthTableAndSlideOverAtDpiScales(double width, double height)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var salesMock = new Mock<ISalesService>();
                var dialogMock = new Mock<IDialogService>();
                var pickup = new PendingPickupClientDto
                {
                    SaleId = 1,
                    InvoiceNumber = 290,
                    Date = DateTime.UtcNow.AddDays(-2),
                    CustomerName = "Maria Rodriguez",
                    CustomerCedula = "V-12354444",
                    CustomerPhone = "0416-2582616",
                    TotalUSD = 0.77m,
                    TotalBsS = 713.30m,
                    AppliedRate = 926.36m,
                    TotalUnits = 1m,
                    DeliveredUnits = 0m,
                    DeliveryStatus = "PendingPickup",
                    Items = new List<PendingPickupItemDto>
                    {
                        new()
                        {
                            SaleItemId = 10,
                            ProductId = 5,
                            ProductName = "Harina PAN 1Kg",
                            Quantity = 1m,
                            DeliveredQuantity = 0m,
                            PendingQuantity = 1m,
                            UnitPriceBsS = 713.30m,
                            SubtotalBsS = 713.30m
                        }
                    }
                };

                using var vm = new PendingPickupsViewModel(salesMock.Object, dialogMock.Object);
                vm.FilteredPickups.Add(pickup);
                vm.Pickups.Add(pickup);
                vm.OpenDetailCommand.Execute(pickup);

                var view = new PendingPickupsView { DataContext = vm };
                view.Measure(new Size(width, height));
                view.Arrange(new Rect(0, 0, width, height));
                view.UpdateLayout();

                var grid = Assert.IsType<DataGrid>(view.FindName("PickupsGrid"));
                Assert.Equal(5, grid.Columns.Count);
                Assert.Equal("PEDIDO / FECHA", grid.Columns[0].Header?.ToString());
                Assert.Equal("ESTADO", grid.Columns[3].Header?.ToString());
                Assert.Equal(string.Empty, grid.Columns[4].Header?.ToString());
                Assert.True(vm.IsDetailOpen);
                Assert.NotNull(vm.DetailModel);
                Assert.Equal("1 producto · 1 unidad", vm.DetailModel!.SummaryValue);

                // Escape closes via shared interaction helper
                var closed = OrderDetailSlideOverInteraction.TryCloseOnEscape(
                    Key.Escape, vm.IsDetailOpen, vm.CloseDetailCommand);
                Assert.True(closed);
                Assert.False(vm.IsDetailOpen);
            }
            catch (Exception exception)
            {
                failure = exception;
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
