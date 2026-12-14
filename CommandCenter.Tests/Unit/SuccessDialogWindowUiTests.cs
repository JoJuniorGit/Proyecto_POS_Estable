using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CommandCenter.Tests.Fixtures;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual del modal "32-exito": marco enterprise sin sombra, badge verde,
/// jerarquía título/mensaje y pie con hint de teclado + CTA sólido.
/// Los tests de comportamiento fijan el constructor, el timer de 7 s y la acción secundaria.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public sealed class SuccessDialogWindowUiTests
{
    private const string Message = "Venta #42 completada correctamente.";

    [Fact]
    public void Dialog_DeclaresEnterpriseFrameWithoutShadow()
    {
        var source = ReadView();

        Assert.Contains("Width=\"460\"", source, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"Height\"", source, StringComparison.Ordinal);
        Assert.Contains("ResizeMode=\"NoResize\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStartupLocation=\"CenterOwner\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStyle=\"None\"", source, StringComparison.Ordinal);
        Assert.Contains("AllowsTransparency=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", source, StringComparison.Ordinal);
        Assert.Contains("ShowInTaskbar=\"False\"", source, StringComparison.Ordinal);
        Assert.Contains("Topmost=\"True\"", source, StringComparison.Ordinal);

        Assert.Contains("<Grid Margin=\"16\">", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"12\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#FFFFFF\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F8FAFC\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,1,0,0\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#047857\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#F1F5F9\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignFlatButton", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlinedButton", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_DeclaresTitleMessageSubtitleAndKeyboardHint()
    {
        var source = ReadView();

        Assert.Contains("Text=\"Venta completada\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding Message}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"La transacción fue registrada correctamente en el sistema.\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"Enter continuar\"", source, StringComparison.Ordinal);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"16.5\"", source, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"13.5\"", source, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"11.5\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#0F172A\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#475569\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#64748B\"", source, StringComparison.Ordinal);
        Assert.Contains("LineHeight=\"20\"", source, StringComparison.Ordinal);
        Assert.Contains("Width=\"42\"", source, StringComparison.Ordinal);
        Assert.Contains("Height=\"42\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#ECFDF5\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#A7F3D0\"", source, StringComparison.Ordinal);
        Assert.Contains("Kind=\"Check\"", source, StringComparison.Ordinal);
        Assert.Contains("Kind=\"Printer\"", source, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Continuar_IsSolidDefaultButtonWithoutFocusAdorner()
    {
        RunOnSta(() =>
        {
            var (window, root) = CreateMeasuredWindow(Message);
            try
            {
                var primary = FindDescendants<Button>(root).Single(button => Equals(button.Content, "Continuar"));
                var secondary = FindDescendants<Button>(root).Single(button => button.Name == "SecondaryActionButton");

                Assert.True(primary.IsDefault);
                Assert.Equal(36d, primary.Height);
                Assert.Equal(112d, primary.MinWidth);
                Assert.Null(primary.FocusVisualStyle);
                Assert.Null(secondary.FocusVisualStyle);
                Assert.Equal(36d, secondary.Height);

                var primaryBrush = Assert.IsType<SolidColorBrush>(primary.Background);
                Assert.Equal(Color.FromRgb(0x05, 0x96, 0x69), primaryBrush.Color);
                Assert.Equal(new Thickness(16, 0, 16, 0), primary.Padding);
                Assert.Equal(new Thickness(14, 0, 14, 0), secondary.Padding);

                primary.ApplyTemplate();
                secondary.ApplyTemplate();
                var primaryBorder = Assert.IsType<Border>(primary.Template.FindName("PrimaryBorder", primary));
                var secondaryBorder = Assert.IsType<Border>(secondary.Template.FindName("SecondaryBorder", secondary));
                Assert.Equal(new CornerRadius(8), primaryBorder.CornerRadius);
                Assert.Equal(new CornerRadius(8), secondaryBorder.CornerRadius);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SecondaryButton_VisibilityFollowsSecondaryActionLabel()
    {
        RunOnSta(() =>
        {
            var (withoutLabel, withoutLabelRoot) = CreateMeasuredWindow(Message);
            try
            {
                var button = FindDescendants<Button>(withoutLabelRoot)
                    .Single(candidate => candidate.Name == "SecondaryActionButton");
                Assert.Equal(Visibility.Collapsed, button.Visibility);
            }
            finally
            {
                withoutLabel.Close();
            }

            var (withLabel, withLabelRoot) = CreateMeasuredWindow(Message, "Imprimir comprobante");
            try
            {
                var button = FindDescendants<Button>(withLabelRoot)
                    .Single(candidate => candidate.Name == "SecondaryActionButton");
                Assert.Equal(Visibility.Visible, button.Visibility);
                Assert.Equal("Imprimir comprobante", button.Content);
            }
            finally
            {
                withLabel.Close();
            }
        });
    }

    [Fact]
    public void Constructor_StartsSevenSecondTimerAndSecondaryClickSetsFlag()
    {
        RunOnSta(() =>
        {
            var (window, root) = CreateMeasuredWindow(Message, "Imprimir comprobante");
            try
            {
                Assert.False(window.SecondaryActionClicked);

                var timer = GetTimer(window);
                Assert.Equal(TimeSpan.FromSeconds(7), timer.Interval);
                Assert.True(timer.IsEnabled);

                var secondary = FindDescendants<Button>(root)
                    .Single(button => button.Name == "SecondaryActionButton");

                // Sin ShowDialog la ventana no puede fijar DialogResult; el handler debe detener
                // el timer y marcar la acción secundaria antes de pedir el resultado.
                var exception = Record.Exception(() =>
                    secondary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));

                Assert.True(window.SecondaryActionClicked);
                Assert.False(timer.IsEnabled);

                if (exception is not null)
                {
                    Assert.IsType<InvalidOperationException>(exception);
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Dialog_RendersStaticCopyAndBoundMessage()
    {
        RunOnSta(() =>
        {
            var (window, root) = CreateMeasuredWindow(Message);
            try
            {
                var texts = FindDescendants<TextBlock>(root).Select(block => block.Text).ToList();

                Assert.Contains("Venta completada", texts);
                Assert.Contains("La transacción fue registrada correctamente en el sistema.", texts);
                Assert.Contains("Enter continuar", texts);

                var messageBlock = FindDescendants<TextBlock>(root)
                    .Single(block => block.GetBindingExpression(TextBlock.TextProperty) is not null);
                messageBlock.GetBindingExpression(TextBlock.TextProperty)!.UpdateTarget();
                Assert.Equal(Message, messageBlock.Text);
                Assert.Equal(TextWrapping.Wrap, messageBlock.TextWrapping);
                Assert.Equal(20d, messageBlock.LineHeight);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static (SuccessDialogWindow Window, FrameworkElement Root) CreateMeasuredWindow(
        string message,
        string? secondaryActionLabel = null)
    {
        var window = new SuccessDialogWindow(message, secondaryActionLabel);
        var root = (FrameworkElement)window.Content;
        window.Content = null;
        root.DataContext = window.DataContext;

        // Unshown windows do not load their content, so bindings never evaluate. Detach and
        // measure the root offscreen, mirroring the existing WPF UI tests in this suite.
        root.Measure(new Size(428, double.PositiveInfinity));
        root.Arrange(new Rect(0, 0, 428, root.DesiredSize.Height));
        root.UpdateLayout();

        return (window, root);
    }

    private static DispatcherTimer GetTimer(SuccessDialogWindow window)
    {
        var field = typeof(SuccessDialogWindow).GetField(
            "_timer",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<DispatcherTimer>(field!.GetValue(window));
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T match)
            {
                yield return match;
            }

            foreach (var descendant in FindDescendants<T>(child))
            {
                yield return descendant;
            }
        }
    }

    private static void RunOnSta(Action action)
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

                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        })
        {
            IsBackground = true
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(30)))
        {
            throw new Xunit.Sdk.XunitException("La prueba WPF no terminó en 30 segundos.");
        }

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static string ReadView()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "SuccessDialogWindow.xaml");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/SuccessDialogWindow.xaml.");
    }
}
