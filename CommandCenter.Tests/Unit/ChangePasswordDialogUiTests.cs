using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Enterprise layout contract for the forced password change (36-cambio-contrasena): fixed header,
/// canvas body with explicit labels and a compact validation strip, and an anchored footer that
/// keeps the secondary action left of the single solid CTA. The window is code-behind based, so the
/// layout is fixed at the XAML level and the password contract is fixed in the code-behind.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public sealed class ChangePasswordDialogUiTests
{
    [Fact]
    public void Dialog_DeclaresSafeGeometryAndThreeRowShell_WithoutFixedInternalWidths()
    {
        var source = Read("ChangePasswordDialog.xaml");

        Assert.Contains("Width=\"480\"", source, StringComparison.Ordinal);
        Assert.Contains("SizeToContent=\"Height\"", source, StringComparison.Ordinal);
        Assert.Contains("ResizeMode=\"NoResize\"", source, StringComparison.Ordinal);
        Assert.Contains("WindowStartupLocation=\"CenterOwner\"", source, StringComparison.Ordinal);

        Assert.Contains("<RowDefinition Height=\"Auto\"/>", source, StringComparison.Ordinal);
        Assert.Contains("<RowDefinition Height=\"*\"/>", source, StringComparison.Ordinal);
        Assert.Contains("Grid.Row=\"0\"", source, StringComparison.Ordinal);
        Assert.Contains("Grid.Row=\"1\"", source, StringComparison.Ordinal);
        Assert.Contains("Grid.Row=\"2\"", source, StringComparison.Ordinal);

        Assert.Contains("BorderThickness=\"0,0,0,1\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderThickness=\"0,1,0,0\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,14\"", source, StringComparison.Ordinal);
        Assert.Contains("Padding=\"20,12\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("Width=\"440\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Width=\"300\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Header_DeclaresBadgeTitleAndSecuritySubtitle()
    {
        var source = Read("ChangePasswordDialog.xaml");

        Assert.Contains("Text=\"Cambio de contraseña\"", source, StringComparison.Ordinal);
        Assert.Contains(
            "Por seguridad, debe establecer una nueva contraseña antes de continuar.",
            source,
            StringComparison.Ordinal);

        Assert.Contains("Width=\"36\"", source, StringComparison.Ordinal);
        Assert.Contains("Height=\"36\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"9\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#F5F3FF\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#DDD6FE\"", source, StringComparison.Ordinal);
        Assert.Contains("Kind=\"LockReset\"", source, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"16\"", source, StringComparison.Ordinal);
        Assert.Contains("FontWeight=\"Bold\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#0F172A\"", source, StringComparison.Ordinal);
        Assert.Contains("FontSize=\"12\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#64748B\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Body_ReplacesMaterialHintsWithExplicitLabelsAndEnterprisePasswordInputs()
    {
        var source = Read("ChangePasswordDialog.xaml");

        Assert.Contains("Text=\"Contraseña actual\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"Nueva contraseña\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"Confirmar nueva contraseña\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\" *\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#DC2626\"", source, StringComparison.Ordinal);
        Assert.Contains("FontWeight=\"SemiBold\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#334155\"", source, StringComparison.Ordinal);
        Assert.Contains("Margin=\"0,0,0,5\"", source, StringComparison.Ordinal);
        Assert.Contains("Margin=\"0,12,0,0\"", source, StringComparison.Ordinal);

        Assert.Contains("x:Name=\"CurrentPasswordBox\"", source, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"NewPasswordBox\"", source, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ConfirmPasswordBox\"", source, StringComparison.Ordinal);
        Assert.Contains("Property=\"Height\" Value=\"38\"", source, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"8\"", source, StringComparison.Ordinal);
        Assert.Contains("Property=\"Padding\" Value=\"10,0\"", source, StringComparison.Ordinal);
        Assert.Contains("Property=\"BorderBrush\" Value=\"#94A3B8\"", source, StringComparison.Ordinal);
        Assert.Contains("TargetName=\"FocusRing\" Property=\"BorderBrush\" Value=\"#6D28D9\"", source, StringComparison.Ordinal);

        Assert.DoesNotContain("HintAssist.Hint", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignOutlinedPasswordBox", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignRaisedButton", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MaterialDesignFlatButton", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidationStrip_ShowsNeutralRequirementAndRedErrorOnlyWhenVisible()
    {
        var source = Read("ChangePasswordDialog.xaml");

        Assert.Contains(
            "Mínimo 8 caracteres, con al menos una letra y un número.",
            source,
            StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ErrorText\"", source, StringComparison.Ordinal);
        Assert.Contains("Binding=\"{Binding Visibility, ElementName=ErrorText}\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"Visible\"", source, StringComparison.Ordinal);
        Assert.Contains("Background=\"#FEF2F2\"", source, StringComparison.Ordinal);
        Assert.Contains("BorderBrush=\"#FECACA\"", source, StringComparison.Ordinal);
        Assert.Contains("Foreground=\"#B91C1C\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Footer_KeepsSecondaryLeftOfPrimaryWithNormalCasingAndNoShadow()
    {
        var source = Read("ChangePasswordDialog.xaml");

        var cancelIndex = source.IndexOf("Content=\"Cancelar\"", StringComparison.Ordinal);
        var changeIndex = source.IndexOf("Content=\"Cambiar contraseña\"", StringComparison.Ordinal);

        Assert.True(cancelIndex >= 0, "No se encontró el botón secundario Cancelar.");
        Assert.True(changeIndex >= 0, "No se encontró el CTA Cambiar contraseña.");
        Assert.True(cancelIndex < changeIndex, "Cancelar debe quedar a la izquierda del CTA.");
        Assert.DoesNotContain("CANCELAR", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CAMBIAR CONTRASEÑA", source, StringComparison.Ordinal);

        Assert.Contains("IsCancel=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("IsDefault=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("Click=\"Cancel_Click\"", source, StringComparison.Ordinal);
        Assert.Contains("Click=\"Save_Click\"", source, StringComparison.Ordinal);
        Assert.Contains("Margin=\"0,0,10,0\"", source, StringComparison.Ordinal);

        Assert.Contains("Property=\"Background\" Value=\"#6D28D9\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#5B21B6\"", source, StringComparison.Ordinal);
        Assert.Contains("Property=\"Background\" Value=\"#E2E8F0\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#CBD5E1\"", source, StringComparison.Ordinal);
        Assert.Contains("Value=\"#94A3B8\"", source, StringComparison.Ordinal);
        Assert.Contains("Property=\"Padding\" Value=\"16,0\"", source, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", source, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", source, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeBehind_PreservesPasswordContractValidationMessagesAndInitialFocus()
    {
        var source = Read("ChangePasswordDialog.xaml.cs");

        Assert.Contains("public string CurrentPassword => CurrentPasswordBox.Password;", source, StringComparison.Ordinal);
        Assert.Contains("public string NewPassword => NewPasswordBox.Password;", source, StringComparison.Ordinal);

        Assert.Contains("Ingrese su contraseña actual.", source, StringComparison.Ordinal);
        Assert.Contains("Ingrese una nueva contraseña.", source, StringComparison.Ordinal);
        Assert.Contains("La nueva contraseña y su confirmación no coinciden.", source, StringComparison.Ordinal);
        Assert.Contains("La nueva contraseña debe tener al menos 8 caracteres.", source, StringComparison.Ordinal);
        Assert.Contains("La nueva contraseña debe incluir al menos una letra.", source, StringComparison.Ordinal);
        Assert.Contains("La nueva contraseña debe incluir al menos un número.", source, StringComparison.Ordinal);

        Assert.Contains("DialogResult = true;", source, StringComparison.Ordinal);
        Assert.Contains("DialogResult = false;", source, StringComparison.Ordinal);
        Assert.Contains("Loaded += (_, _) => CurrentPasswordBox.Focus();", source, StringComparison.Ordinal);
    }

    private static string Read(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
