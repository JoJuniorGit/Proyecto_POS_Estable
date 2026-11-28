using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Desktop.Client.Presentation;
using Desktop.Client.Views.Shared;
using Xunit;

namespace CommandCenter.Tests.Unit;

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
