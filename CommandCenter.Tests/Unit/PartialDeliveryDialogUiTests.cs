using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommandCenter.Tests.Fixtures;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Enterprise polish contract for the WPF partial pickup dialog: invoice pill geometry,
/// single notes counter, clean quantity focus and high-contrast table/action chrome.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
public sealed class PartialDeliveryDialogUiTests
{
    [Fact]
    public void InvoicePill_UsesTheHalfHeightRadiusAndCompactTypography()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("Text=\"{Binding InvoiceContextLabel}\"", source, StringComparison.Ordinal);
        Assert.Contains("Height=\"24\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"12\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"10,0\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", source, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"12\"", source, StringComparison.Ordinal);
        Assert.Contains("FontWeight=\"SemiBold\"", source, StringComparison.Ordinal);
        Assert.Contains("VerticalAlignment=\"Center\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CornerRadius=\"999\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void NotesSection_KeepsOnlyTheExternalCounter()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Single(Regex.Matches(source, "NotesCounterText").Cast<Match>());
        Assert.Contains("materialDesign:TextFieldAssist.CharacterCounterVisibility=\"Collapsed\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"Ej. Retira un tercero autorizado, entrega parcial en empaque...\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#475569\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void QuantityInput_CollapsesMaterialDecorationAndKeepsTheRoundedFocusFrame()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("AutomationProperties.AutomationId=\"PartialDelivery_QuantityInput\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", source, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", source, StringComparison.Ordinal);
        Assert.Contains("materialDesign:TextFieldAssist.DecorationVisibility=\"Collapsed\"", source, StringComparison.Ordinal);
        Assert.Contains("materialDesign:TextFieldAssist.UnderlineBrush=\"Transparent\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness\" Value=\"2\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TableHeaderAndNeutralActions_UseTheEnterpriseContrast()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("Foreground\" Value=\"#1E293B\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F1F5F9\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,0,0,1.5\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush\" Value=\"#94A3B8\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Confirmar Retiro\"", source, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Lane", "WpfUi")]
    [InlineData(96)]
    [InlineData(120)]
    public void Dialog_RendersThePillAndSingleNotesCounterAtTargetDpi(int dpi)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var pickup = new PendingPickupClientDto
                {
                    SaleId = 1,
                    InvoiceNumber = 289,
                    CustomerName = "DIOni",
                    Items = new List<PendingPickupItemDto>
                    {
                        new()
                        {
                            SaleItemId = 10,
                            ProductId = 5,
                            ProductName = "Harina PAN 1Kg",
                            Quantity = 3m,
                            DeliveredQuantity = 1m,
                            PendingQuantity = 2m,
                            UnitPriceBsS = 10m,
                            SubtotalBsS = 30m
                        }
                    }
                };

                using var viewModel = new PartialDeliveryDialogViewModel(pickup)
                {
                    Notes = "123456789012"
                };

                var dialog = new PartialDeliveryDialog { DataContext = viewModel };
                try
                {
                    var root = Assert.IsType<Grid>(dialog.Content);
                    dialog.Content = null;
                    root.DataContext = viewModel;
                    root.Measure(new Size(700, double.PositiveInfinity));
                    root.Arrange(new Rect(0, 0, 700, root.DesiredSize.Height));
                    root.UpdateLayout();

                    var invoice = FindVisualChildren<TextBlock>(root)
                        .FirstOrDefault(text => text.Text == "Factura N° 00289 · DIOni");
                    Assert.NotNull(invoice);
                    var pill = FindAncestor<Border>(invoice);
                    Assert.NotNull(pill);
                    Assert.Equal(24d, pill!.Height, 1);
                    Assert.Equal(12d, pill.CornerRadius.TopLeft, 1);
                    Assert.Equal(new Thickness(10, 0, 10, 0), pill.Padding);
                    Assert.Equal(Color.FromRgb(0xCB, 0xD5, 0xE1), Assert.IsType<SolidColorBrush>(pill.BorderBrush).Color);

                    var counters = FindVisualChildren<TextBlock>(root)
                        .Where(text => text.Visibility == Visibility.Visible && text.Text == "12 / 300")
                        .ToList();
                    Assert.Single(counters);

                    var quantityInput = FindVisualChildren<TextBox>(root)
                        .FirstOrDefault(textBox => AutomationProperties.GetAutomationId(textBox) == "PartialDelivery_QuantityInput");
                    Assert.NotNull(quantityInput);
                    Assert.Equal(new Thickness(0), quantityInput!.BorderThickness);
                    Assert.Null(quantityInput.FocusVisualStyle);
                    Assert.True(quantityInput.Background is SolidColorBrush { Color.A: 0 });

                    if (Environment.GetEnvironmentVariable("PARTIAL_DELIVERY_CAPTURE") == "1")
                    {
                        Capture(root, dpi, Path.Combine(ResolveRepositoryRoot(), "artifacts", $"partial-delivery-wpf-{dpi}.png"));
                    }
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
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static void Capture(FrameworkElement visual, int dpi, string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var scale = dpi / 96d;
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(visual.ActualWidth * scale),
            (int)Math.Ceiling(visual.ActualHeight * scale),
            dpi,
            dpi,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(filePath);
        encoder.Save(stream);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static string ResolveRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Desktop.Client"))
                && Directory.Exists(Path.Combine(current.FullName, "CommandCenter.Tests")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("No se encontró la raíz del repositorio.");
    }

    private static string ResolveViewPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "PartialDeliveryDialog.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/PartialDeliveryDialog.xaml.");
    }
}
