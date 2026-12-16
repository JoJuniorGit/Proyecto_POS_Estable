using System;
using System.IO;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato enterprise de los dos modales legacy de caja mostrados por DialogHost
/// (41-monto-efectivo / 42-transaccion-caja): geometría fija, copy en español y
/// símbolo/formatos monetarios tomados del perfil vigente.
/// </summary>
[Collection(CurrencyDisplayStateCollection.Name)]
public class CashLegacyDialogsTests
{
    [Fact]
    public void ExpectedCashLabel_UsesTheActiveLocalSymbolAndStandardFormatter()
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.SetMonetaryProfile(null);
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;

            Assert.Equal(
                "Usar efectivo esperado (Bs.S 1.500,00)",
                CashAmountDialog.BuildExpectedCashLabel(1500));

            CurrencyDisplay.SetMonetaryProfile(new MonetaryProfileDto
            {
                Mode = MonetaryMode.Single,
                PrimaryCurrencyCode = "EUR",
                PrimaryCurrencySymbol = "€",
                IsConfigured = true
            });

            Assert.Equal(
                "Usar efectivo esperado (€ 1.500,00)",
                CashAmountDialog.BuildExpectedCashLabel(1500));
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Theory]
    [InlineData("Cash In (Add Funds)", "Ingreso de caja")]
    [InlineData("Cash Out (Withdraw Funds)", "Retiro de caja")]
    [InlineData("Ingreso de caja", "Ingreso de caja")]
    [InlineData("Retiro de caja", "Retiro de caja")]
    public void TransactionDialog_ResolvesTheLocalizedTitle(string legacyTitle, string expected)
    {
        Assert.Equal(expected, CashTransactionDialog.ResolveTitle(legacyTitle));
    }

    [Theory]
    [InlineData("Cash In (Add Funds)", "Confirmar ingreso")]
    [InlineData("Cash Out (Withdraw Funds)", "Confirmar retiro")]
    [InlineData("Movimiento manual", "Confirmar")]
    public void TransactionDialog_ResolvesTheSemanticConfirmLabel(string title, string expected)
    {
        Assert.Equal(expected, CashTransactionDialog.ResolveConfirmLabel(title));
    }

    [Theory]
    [InlineData("1500,50", 1500.50)]
    [InlineData("1500.50", 1500.50)]
    [InlineData("1.500,50", 1500.50)]
    [InlineData("0,50", 0.50)]
    public void TryParseAmount_AcceptsDecimalCommaAndDotCents(string input, double expected)
    {
        Assert.True(CashTransactionDialog.TryParseAmount(input, out decimal amount));
        Assert.Equal((decimal)expected, amount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("1.2.3")]
    [InlineData("0")]
    [InlineData("0,00")]
    [InlineData("-1500,50")]
    public void TryParseAmount_RejectsNonPositiveOrInvalidText(string? input)
    {
        Assert.False(CashTransactionDialog.TryParseAmount(input, out decimal amount));
        Assert.Equal(0m, amount);
    }

    [Fact]
    public void CashAmountXaml_DeclaresTheEnterpriseContractWithoutLegacyEnglishActions()
    {
        var xaml = File.ReadAllText(ResolveFile("CashAmountDialog.xaml"));
        var codeBehind = File.ReadAllText(ResolveFile("CashAmountDialog.xaml.cs"));

        Assert.Contains("Width=\"460\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Monto en efectivo\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Ingrese el monto físico en efectivo para continuar.\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cancelar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Confirmar\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", xaml, StringComparison.Ordinal);

        Assert.Contains("BuildExpectedCashLabel", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CurrencyDisplay.LocalCurrencySymbol", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CurrencyDisplay.FormatSecondary", codeBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", codeBehind, StringComparison.Ordinal);

        Assert.DoesNotContain("CANCEL", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CONFIRM", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Keep expected cash", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Enter Amount", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void CashTransactionXaml_DeclaresTheEnterpriseContractWithoutLegacyEnglishCopy()
    {
        var xaml = File.ReadAllText(ResolveFile("CashTransactionDialog.xaml"));
        var codeBehind = File.ReadAllText(ResolveFile("CashTransactionDialog.xaml.cs"));

        Assert.Contains("Width=\"480\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Ingrese el monto y el motivo del movimiento.\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Motivo / Descripción\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"Ej. Reposición de cambio o pago de flete...\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Text=\"0 / 40\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxLength=\"40\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cancelar\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"CashTransaction_ConfirmButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("b:NumericInputBehavior.IsEnabled=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("b:NumericInputBehavior.Kind=\"Money\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("IntegerTextBoxBehavior.IsIntegerOnly", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Bs.S", xaml, StringComparison.Ordinal);

        Assert.Contains("\"Ingreso de caja\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("\"Retiro de caja\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("\"Confirmar ingreso\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("\"Confirmar retiro\"", codeBehind, StringComparison.Ordinal);
        Assert.Contains("CurrencyDisplay.LocalCurrencySymbol", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ReasonBox.Text.Length", codeBehind, StringComparison.Ordinal);
        Assert.Contains("DesktopMoneyParser.TryParse", codeBehind, StringComparison.Ordinal);

        Assert.DoesNotContain("CANCEL", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CONFIRM", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Enter the amount and reason below.", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Reason / Description", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
    }

    private static string ResolveFile(string fileName)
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
