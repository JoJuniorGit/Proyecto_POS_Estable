using System.Windows;
using System.Windows.Controls;

namespace Desktop.Client.Behaviors;

/// <summary>
/// Alias of <see cref="PercentageInputBehavior"/> for the fee-rule amount/fixed editors.
/// It reuses the same strict keystroke and paste filter (digits, one decimal separator, two
/// decimals) without sharing the attached-property name with the cash-advance commission form.
/// </summary>
public static class StrictDecimalInputBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(StrictDecimalInputBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBox textBox)
        {
            PercentageInputBehavior.SetIsEnabled(textBox, (bool)e.NewValue);
        }
    }
}
