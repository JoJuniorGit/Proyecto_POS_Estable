using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Behaviors;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El XAML del diálogo debe enganchar el filtro reutilizable de cantidad y propagar la unidad
/// y la cantidad precargada de una línea fraccionaria del carrito.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class ManualPriceDialogUiTests
{
    [Fact]
    public void Dialog_AttachesQuantityFilterAndPreloadsDecimalQuantity()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var fractionalProduct = new ProductQuickInfoDto
                {
                    Id = 1,
                    Name = "Queso Gouda",
                    IsFractional = true,
                    UnitOfMeasure = UnitOfMeasureType.Kg,
                    PriceUSD = 10m,
                    PriceBsS = 500m
                };
                var fractionalVm = new ManualPriceDialogViewModel(
                    50m, fractionalProduct, isSingleMode: true, initialQuantity: 0.750m);
                var fractionalDialog = new ManualPriceDialog();
                try
                {
                    var fractionalRoot = (FrameworkElement)fractionalDialog.Content;
                    fractionalDialog.Content = null;
                    fractionalRoot.DataContext = fractionalVm;
                    fractionalRoot.Measure(new Size(580, 700));
                    fractionalRoot.Arrange(new Rect(0, 0, 580, fractionalRoot.DesiredSize.Height));
                    fractionalRoot.UpdateLayout();
                    var fractionalInput = Assert.IsType<TextBox>(FindByName<TextBox>(fractionalRoot, "QuantityInput"));

                    Assert.True(QuantityInputBehavior.GetIsEnabled(fractionalInput));
                    Assert.True(QuantityInputBehavior.GetAllowDecimals(fractionalInput));
                    Assert.Equal(3, QuantityInputBehavior.GetMaxDecimalPlaces(fractionalInput));
                    Assert.Equal("0.750", fractionalInput.Text);
                    Assert.Contains("peso / decimal", fractionalVm.QuantityLabel);
                    Assert.Contains("Kg", fractionalVm.QuantityLabel);
                }
                finally
                {
                    fractionalDialog.Close();
                }

                var unitProduct = new ProductQuickInfoDto
                {
                    Id = 2,
                    Name = "Harina PAN",
                    IsFractional = false,
                    PriceUSD = 2m
                };
                var unitVm = new ManualPriceDialogViewModel(50m, unitProduct, isSingleMode: true);
                var unitDialog = new ManualPriceDialog();
                try
                {
                    var unitRoot = (FrameworkElement)unitDialog.Content;
                    unitDialog.Content = null;
                    unitRoot.DataContext = unitVm;
                    unitRoot.Measure(new Size(580, 700));
                    unitRoot.Arrange(new Rect(0, 0, 580, unitRoot.DesiredSize.Height));
                    unitRoot.UpdateLayout();
                    var unitInput = Assert.IsType<TextBox>(FindByName<TextBox>(unitRoot, "QuantityInput"));

                    Assert.True(QuantityInputBehavior.GetIsEnabled(unitInput));
                    Assert.False(QuantityInputBehavior.GetAllowDecimals(unitInput));
                    Assert.Equal("1", unitInput.Text);
                    Assert.Equal("Cantidad * (entera)", unitVm.QuantityLabel);
                }
                finally
                {
                    unitDialog.Close();
                }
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

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T element && element.Name == name)
        {
            return element;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var found = FindByName<T>(VisualTreeHelper.GetChild(root, index), name);
            if (found is not null) return found;
        }

        return null;
    }
}

