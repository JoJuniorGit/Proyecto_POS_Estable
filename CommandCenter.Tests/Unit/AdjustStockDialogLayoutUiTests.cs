using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Rediseño Enterprise del ajuste manual de stock: cabecera de producto, tarjeta KPI con
/// proyección en vivo, contadores sin solapamiento y un alto que cabe en 1366×768 sin scroll.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class AdjustStockDialogLayoutUiTests
{
    [Fact]
    public void AdjustStockDialog_FitsWithoutScrollAndProjectsLiveChanges()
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

                var product = new ProductDto
                {
                    Id = 5,
                    Name = "Harina P.A.N.",
                    SKU = "759000123",
                    StockQuantity = 3m,
                    UnitOfMeasure = UnitOfMeasureType.Und,
                };

                var dialog = new AdjustStockDialog(product);
                try
                {
                    var root = (FrameworkElement)dialog.Content;
                    dialog.Content = null;
                    TextElement.SetFontFamily(root, dialog.FontFamily);

                    // Ancho de cliente de la ventana (540 menos chrome) y alto libre: el diálogo
                    // debe medir por debajo de 700 DIP para caber holgado en 1366×768.
                    root.Measure(new Size(524, double.PositiveInfinity));
                    var desiredHeight = root.DesiredSize.Height;
                    root.Arrange(new Rect(0, 0, 524, desiredHeight));
                    root.UpdateLayout();

                    Assert.True(
                        desiredHeight <= 700,
                        $"El diálogo de ajuste excede 700 DIP de alto: {desiredHeight:0.#}.");

                    var reasonInput = FindByName<TextBox>(root, "ReasonInput");
                    var observationInput = FindByName<TextBox>(root, "ObservationInput");
                    var reasonCodeCombo = FindByName<ComboBox>(root, "ReasonCodeCombo");
                    var validationBanner = FindByName<Border>(root, "ValidationBanner");
                    var reasonCounter = FindByName<TextBlock>(root, "ReasonCounterText");
                    var observationCounter = FindByName<TextBlock>(root, "ObservationCounterText");

                    Assert.NotNull(reasonInput);
                    Assert.NotNull(observationInput);
                    Assert.NotNull(reasonCodeCombo);
                    Assert.NotNull(validationBanner);
                    Assert.NotNull(reasonCounter);
                    Assert.NotNull(observationCounter);

                    Assert.Equal(200, reasonInput!.MaxLength);
                    Assert.Equal(500, observationInput!.MaxLength);
                    Assert.True(reasonCodeCombo!.Items.Count > 0, "El combo de motivo estandarizado está vacío.");
                    Assert.Equal(Visibility.Collapsed, validationBanner!.Visibility);
                    Assert.Equal("0 / 200", reasonCounter!.Text);
                    Assert.Equal("0 / 500", observationCounter!.Text);

                    // El contador vive en la fila del label y nunca invade el TextBox: fija el
                    // bug de solapamiento "Reabastecim0 / 200".
                    AssertCounterAbove(reasonCounter, "ReasonCounterText", reasonInput, "ReasonInput", root);
                    AssertCounterAbove(observationCounter, "ObservationCounterText", observationInput!, "ObservationInput", root);

                    var subtitle = FindByName<TextBlock>(root, "ProductSubtitleText");
                    Assert.NotNull(subtitle);
                    Assert.Contains("Harina P.A.N.", subtitle!.Text, StringComparison.Ordinal);
                    Assert.Contains("759000123", subtitle.Text, StringComparison.Ordinal);

                    var quantityInput = FindByName<TextBox>(root, "QuantityInput");
                    var pillText = FindByName<TextBlock>(root, "ProjectionPillText");
                    var projectionPill = FindByName<Border>(root, "ProjectionPill");
                    var quantitySignFrame = FindByName<Border>(root, "QuantitySignFrame");
                    var quantitySignText = FindByName<TextBlock>(root, "QuantitySignText");
                    var projectedStock = FindByName<TextBlock>(root, "ProjectedStockValueText");
                    var radioDecrease = FindByName<RadioButton>(root, "RadioDecrease");

                    Assert.NotNull(quantityInput);
                    Assert.NotNull(pillText);
                    Assert.NotNull(projectionPill);
                    Assert.NotNull(quantitySignFrame);
                    Assert.NotNull(quantitySignText);
                    Assert.NotNull(projectedStock);
                    Assert.NotNull(radioDecrease);

                    quantityInput!.Text = "5";
                    root.UpdateLayout();

                    Assert.Contains("+5", pillText!.Text, StringComparison.Ordinal);
                    Assert.Contains("8", projectedStock!.Text, StringComparison.Ordinal);
                    Assert.Equal(
                        Color.FromRgb(0x04, 0x78, 0x57),
                        Assert.IsType<SolidColorBrush>(projectedStock.Foreground).Color);
                    Assert.Equal(
                        Color.FromArgb(0xFF, 0xEC, 0xFD, 0xF5),
                        Assert.IsType<SolidColorBrush>(projectionPill!.Background).Color);
                    Assert.Equal(
                        Color.FromArgb(0xFF, 0xA7, 0xF3, 0xD0),
                        Assert.IsType<SolidColorBrush>(projectionPill.BorderBrush).Color);
                    Assert.Equal(
                        Color.FromRgb(0x04, 0x78, 0x57),
                        Assert.IsType<SolidColorBrush>(pillText.Foreground).Color);
                    Assert.Equal("+", quantitySignText!.Text);
                    Assert.Equal(
                        Color.FromRgb(0x04, 0x78, 0x57),
                        Assert.IsType<SolidColorBrush>(quantitySignText.Foreground).Color);
                    Assert.Equal(
                        Color.FromArgb(0xFF, 0xEC, 0xFD, 0xF5),
                        Assert.IsType<SolidColorBrush>(quantitySignFrame!.Background).Color);

                    radioDecrease!.IsChecked = true;
                    root.UpdateLayout();

                    Assert.Contains("−5", pillText.Text, StringComparison.Ordinal);
                    Assert.Contains("-2", projectedStock.Text, StringComparison.Ordinal);
                    Assert.Equal(
                        Color.FromRgb(0xDC, 0x26, 0x26),
                        Assert.IsType<SolidColorBrush>(projectedStock.Foreground).Color);
                    Assert.Equal(
                        Color.FromArgb(0xFF, 0xFE, 0xF2, 0xF2),
                        Assert.IsType<SolidColorBrush>(projectionPill.Background).Color);
                    Assert.Equal(
                        Color.FromArgb(0xFF, 0xFE, 0xCA, 0xCA),
                        Assert.IsType<SolidColorBrush>(projectionPill.BorderBrush).Color);
                    Assert.Equal(
                        Color.FromRgb(0xB9, 0x1C, 0x1C),
                        Assert.IsType<SolidColorBrush>(pillText.Foreground).Color);
                    Assert.Equal("−", quantitySignText.Text);
                    Assert.Equal(
                        Color.FromRgb(0xB9, 0x1C, 0x1C),
                        Assert.IsType<SolidColorBrush>(quantitySignText.Foreground).Color);
                    Assert.Equal(
                        Color.FromArgb(0xFF, 0xFE, 0xF2, 0xF2),
                        Assert.IsType<SolidColorBrush>(quantitySignFrame.Background).Color);
                }
                finally
                {
                    dialog.Close();
                }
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
            throw failure;
        }
    }

    private static void AssertCounterAbove(
        TextBlock counter,
        string counterName,
        FrameworkElement input,
        string inputName,
        FrameworkElement root)
    {
        var counterBounds = counter.TransformToAncestor(root).TransformBounds(new Rect(counter.RenderSize));
        var inputBounds = input.TransformToAncestor(root).TransformBounds(new Rect(input.RenderSize));
        Assert.True(
            counterBounds.Bottom <= inputBounds.Top,
            $"El contador {counterName} se solapa con {inputName}: contador. Bottom={counterBounds.Bottom:0.#}, input. Top={inputBounds.Top:0.#}.");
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
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
