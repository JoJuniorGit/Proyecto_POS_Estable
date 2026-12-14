using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Desktop.Client.Views;
using MaterialDesignThemes.Wpf;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual del diálogo compartido de confirmación/información: marco neutro sin sombra,
/// badge semántico por tipo, botones planos y variante destructiva para confirmaciones peligrosas.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public class CustomDialogWindowUiTests
{
    [Fact]
    public void Xaml_DeclaresEnterpriseFrameWithoutShadowOrMaterialButtons()
    {
        var source = File.ReadAllText(ResolveView("CustomDialogWindow.xaml"));

        Assert.Contains("Width=\"460\"", source, StringComparison.Ordinal);
        Assert.Contains("MinHeight=\"190\"", source, StringComparison.Ordinal);
        Assert.Contains("MaxWidth=\"520\"", source, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"Height\"", source, StringComparison.Ordinal);
        Assert.Contains("ResizeMode=\"NoResize\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStyle=\"None\"", source, StringComparison.Ordinal);
        Assert.Contains("AllowsTransparency=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"Transparent\"", source, StringComparison.Ordinal);
        Assert.Contains("ShowInTaskbar=\"False\"", source, StringComparison.Ordinal);
        Assert.Contains("Topmost=\"True\"", source, StringComparison.Ordinal);

        Assert.Contains("<Grid Margin=\"16\">", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"12\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#CBD5E1\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"22,20,22,18\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F8FAFC\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,1,0,0\"", source, StringComparison.Ordinal);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", source, StringComparison.Ordinal);

        Assert.Contains("Height\" Value=\"36\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"8\"", source, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle\" Value=\"{x:Null}\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#5B21B6\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#B91C1C\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#F1F5F9\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignRaisedButton", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlinedButton", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CustomDialogType.Info, "#EFF6FF", "#BFDBFE", PackIconKind.InformationOutline, "#2563EB", "Aceptar")]
    [InlineData(CustomDialogType.Warning, "#FFFBEB", "#FDE68A", PackIconKind.AlertCircleOutline, "#D97706", "Aceptar")]
    [InlineData(CustomDialogType.Error, "#FEF2F2", "#FECACA", PackIconKind.AlertCircleOutline, "#DC2626", "Aceptar")]
    public void SingleActionDialogs_UseTypeBadgeAndAceptarButton(
        CustomDialogType dialogType,
        string badgeBackground,
        string badgeBorder,
        PackIconKind iconKind,
        string iconForeground,
        string buttonText)
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow("Título", "Mensaje de prueba", dialogType);
            try
            {
                AssertBadge(dialog, badgeBackground, badgeBorder, iconKind, iconForeground);

                var confirmButton = Named<Button>(dialog, "BtnYes");
                var cancelButton = Named<Button>(dialog, "BtnNo");

                Assert.Equal(buttonText, confirmButton.Content as string);
                Assert.Equal(Visibility.Collapsed, cancelButton.Visibility);
                Assert.Equal(104d, confirmButton.MinWidth);
                Assert.Equal(new Thickness(16, 0, 16, 0), confirmButton.Padding);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void StandardConfirm_UsesVioletVariantAndShowsNoButton()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow("Confirmar cierre de caja", "¿Desea continuar?", CustomDialogType.Confirm);
            try
            {
                Assert.False(dialog.IsDestructive);
                AssertBadge(dialog, "#F5F3FF", "#DDD6FE", PackIconKind.HelpCircleOutline, "#6D28D9");

                var confirmButton = Named<Button>(dialog, "BtnYes");
                var cancelButton = Named<Button>(dialog, "BtnNo");

                Assert.Equal("Sí", confirmButton.Content as string);
                Assert.Equal(Visibility.Visible, cancelButton.Visibility);
                Assert.Equal("No", cancelButton.Content as string);
                Assert.Equal(96d, confirmButton.MinWidth);
                Assert.Equal(96d, cancelButton.MinWidth);
                Assert.Equal(Hex("#6D28D9"), ((SolidColorBrush)confirmButton.Background).Color);
                Assert.Equal(Hex("#FFFFFF"), ((SolidColorBrush)cancelButton.Background).Color);
                Assert.Equal(Hex("#94A3B8"), ((SolidColorBrush)cancelButton.BorderBrush).Color);
                Assert.Equal(Hex("#334155"), ((SolidColorBrush)cancelButton.Foreground).Color);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Theory]
    [InlineData("Confirmar anulación")]
    [InlineData("ELIMINAR producto del catálogo")]
    [InlineData("Descartar cambios sin guardar")]
    public void DestructiveConfirmTitle_UsesDangerVariant(string title)
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow(title, "Mensaje de prueba", CustomDialogType.Confirm);
            try
            {
                Assert.True(dialog.IsDestructive);
                AssertBadge(dialog, "#FEF2F2", "#FECACA", PackIconKind.AlertCircleOutline, "#DC2626");

                var confirmButton = Named<Button>(dialog, "BtnYes");
                Assert.Equal("Sí", confirmButton.Content as string);
                Assert.Equal(Hex("#DC2626"), ((SolidColorBrush)confirmButton.Background).Color);
                Assert.Equal(Visibility.Visible, Named<Button>(dialog, "BtnNo").Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void ExplicitDestructiveFlag_OverridesNeutralTitle()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow(
                "Confirmar operación", "Mensaje de prueba", CustomDialogType.Confirm, isDestructive: true);
            try
            {
                Assert.True(dialog.IsDestructive);
                AssertBadge(dialog, "#FEF2F2", "#FECACA", PackIconKind.AlertCircleOutline, "#DC2626");
                Assert.Equal(Hex("#DC2626"), ((SolidColorBrush)Named<Button>(dialog, "BtnYes").Background).Color);
                Assert.Equal(Visibility.Visible, Named<Button>(dialog, "BtnNo").Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void Error_IsAlwaysDestructiveButKeepsSingleVioletAceptar()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow("Fallo de red", "No se pudo conectar.", CustomDialogType.Error);
            try
            {
                Assert.True(dialog.IsDestructive);
                Assert.Equal(Hex("#6D28D9"), ((SolidColorBrush)Named<Button>(dialog, "BtnYes").Background).Color);
                Assert.Equal(Visibility.Collapsed, Named<Button>(dialog, "BtnNo").Visibility);
                Assert.Equal("Aceptar", Named<Button>(dialog, "BtnYes").Content as string);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void NonConfirmKeyword_DoesNotTriggerDestructiveVariant()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow("Eliminar informe", "Mensaje de prueba", CustomDialogType.Info);
            try
            {
                Assert.False(dialog.IsDestructive);
                Assert.Equal(Visibility.Collapsed, Named<Button>(dialog, "BtnNo").Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void Dialog_PreservesKeyboardSemanticsAndAutomationHooks()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow("Confirmar cierre", "Mensaje de prueba", CustomDialogType.Confirm);
            try
            {
                var confirmButton = Named<Button>(dialog, "BtnYes");
                var cancelButton = Named<Button>(dialog, "BtnNo");

                Assert.True(confirmButton.IsDefault);
                Assert.True(cancelButton.IsCancel);
                Assert.Equal("CustomDialogWindow_Confirm", AutomationProperties.GetAutomationId(dialog));
                Assert.Equal("CustomDialog_ConfirmButton", AutomationProperties.GetAutomationId(confirmButton));
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void DestructiveConfirm_MovesInitialFocusToNo()
    {
        // Sin ventana visible no hay KeyboardFocus observable; se fija el comportamiento estructural.
        var codeBehind = File.ReadAllText(ResolveView("CustomDialogWindow.xaml.cs"));

        Assert.Contains("BtnNo.Focus();", codeBehind, StringComparison.Ordinal);
        Assert.Contains("IsDefault=\"True\"", File.ReadAllText(ResolveView("CustomDialogWindow.xaml")), StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_FrameFooterAndMessageUseTheEnterpriseSurface()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow("Información", "Mensaje de prueba", CustomDialogType.Info);
            try
            {
                var frame = Named<Border>(dialog, "DialogFrame");
                Assert.Equal(new CornerRadius(12), frame.CornerRadius);
                Assert.Equal(new Thickness(1), frame.BorderThickness);
                Assert.Equal(Hex("#CBD5E1"), ((SolidColorBrush)frame.BorderBrush).Color);
                Assert.Equal(Hex("#FFFFFF"), ((SolidColorBrush)frame.Background).Color);
                Assert.Null(frame.Effect);

                var footer = Named<Border>(dialog, "DialogFooter");
                Assert.Equal(Hex("#F8FAFC"), ((SolidColorBrush)footer.Background).Color);
                Assert.Equal(new Thickness(0, 1, 0, 0), footer.BorderThickness);
                Assert.Equal(Hex("#E2E8F0"), ((SolidColorBrush)footer.BorderBrush).Color);
                Assert.Equal(new Thickness(20, 12, 20, 12), footer.Padding);

                var message = Named<TextBlock>(dialog, "DialogMessage");
                Assert.Equal(13.5d, message.FontSize);
                Assert.Equal(Hex("#475569"), ((SolidColorBrush)message.Foreground).Color);
                Assert.Equal(20d, message.LineHeight);
                Assert.Equal(FontNumeralAlignment.Tabular, Typography.GetNumeralAlignment(message));

                Assert.IsType<Grid>(dialog.Content);
                Assert.Null(((FrameworkElement)dialog.Content).Effect);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void ErrorDialog_XamlPinsTitleAndWrappedMessageTypography()
    {
        // Deltas propios del caso 40-error: la suite compartida ya cubre marco, badge y pie.
        var source = File.ReadAllText(ResolveView("CustomDialogWindow.xaml"));

        Assert.Matches(
            "Text=\"\\{Binding Title\\}\"[^<]{0,240}FontWeight=\"Bold\"[^<]{0,120}Foreground=\"#0F172A\"",
            source);
        Assert.Matches(
            "Text=\"\\{Binding Message\\}\"[^<]{0,300}Foreground=\"#475569\"[^<]{0,200}TextWrapping=\"Wrap\"",
            source);
    }

    [Fact]
    public void ErrorDialog_PinsRedBadgeFlatFooterFrameAndWidth()
    {
        RunOnSta(() =>
        {
            var dialog = new CustomDialogWindow(
                "Error",
                "No se pudo conectar con el servidor. Verifique la red.",
                CustomDialogType.Error);
            try
            {
                Assert.Equal(460d, dialog.Width);
                Assert.True(dialog.IsDestructive);

                var badge = Named<Border>(dialog, "DialogBadge");
                Assert.Equal(40d, badge.Width);
                Assert.Equal(40d, badge.Height);
                Assert.Equal(new CornerRadius(10), badge.CornerRadius);
                Assert.Equal(Hex("#FEF2F2"), ((SolidColorBrush)badge.Background).Color);
                Assert.Equal(Hex("#FECACA"), ((SolidColorBrush)badge.BorderBrush).Color);

                var icon = Named<PackIcon>(dialog, "DialogIcon");
                Assert.Equal(PackIconKind.AlertCircleOutline, icon.Kind);
                Assert.Equal(Hex("#DC2626"), ((SolidColorBrush)icon.Foreground).Color);

                var frame = Named<Border>(dialog, "DialogFrame");
                Assert.Equal(new Thickness(1), frame.BorderThickness);
                Assert.Equal(Hex("#CBD5E1"), ((SolidColorBrush)frame.BorderBrush).Color);
                Assert.Null(frame.Effect);

                var footer = Named<Border>(dialog, "DialogFooter");
                Assert.Equal(Hex("#F8FAFC"), ((SolidColorBrush)footer.Background).Color);
                Assert.Null(footer.Effect);

                var confirmButton = Named<Button>(dialog, "BtnYes");
                Assert.Equal("Aceptar", confirmButton.Content as string);
                Assert.Same(dialog.FindResource("DialogPrimaryButtonStyle"), confirmButton.Style);
                Assert.Null(confirmButton.Effect);
                Assert.Equal(Visibility.Collapsed, Named<Button>(dialog, "BtnNo").Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    private static void AssertBadge(
        CustomDialogWindow dialog,
        string background,
        string border,
        PackIconKind iconKind,
        string iconForeground)
    {
        var badge = Named<Border>(dialog, "DialogBadge");
        var icon = Named<PackIcon>(dialog, "DialogIcon");

        Assert.Equal(40d, badge.Width);
        Assert.Equal(40d, badge.Height);
        Assert.Equal(new CornerRadius(10), badge.CornerRadius);
        Assert.Equal(new Thickness(1), badge.BorderThickness);
        Assert.Equal(Hex(background), ((SolidColorBrush)badge.Background).Color);
        Assert.Equal(Hex(border), ((SolidColorBrush)badge.BorderBrush).Color);
        Assert.Equal(iconKind, icon.Kind);
        Assert.Equal(Hex(iconForeground), ((SolidColorBrush)icon.Foreground).Color);
        Assert.Equal(20d, icon.Width);
        Assert.Equal(20d, icon.Height);
    }

    private static T Named<T>(FrameworkElement root, string name) where T : FrameworkElement
        => Assert.IsType<T>(root.FindName(name));

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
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
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static string ResolveView(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
