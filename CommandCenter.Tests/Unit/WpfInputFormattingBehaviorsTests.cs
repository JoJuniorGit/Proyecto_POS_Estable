using System;
using System.IO;
using Desktop.Client.Behaviors;
using Desktop.Client.Validation;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Pure candidate rules for <see cref="NumericInputBehavior"/> plus the fractional-aware
/// quantity rules of <see cref="QuantityInputParser"/>, and source-text XAML coverage guards
/// (same style as RegisterReturnDialogUiTests) for the high-priority attachments.
/// </summary>
public class WpfInputFormattingBehaviorsTests
{
    // ---------------------------------------------------------------- Integer
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("123456")]
    public void Integer_AcceptsDigitsOnly(string text) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.Integer));

    [Theory]
    [InlineData("12a")]
    [InlineData("1.5")]
    [InlineData("-3")]
    [InlineData("+3")]
    [InlineData("1e5")]
    [InlineData(" 12")]
    [InlineData("12 ")]
    [InlineData("1 2")]
    public void Integer_RejectsNonDigits(string text) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.Integer));

    [Fact]
    public void Integer_EnforcesMaxLength_OversizedPasteRejected()
    {
        Assert.True(NumericInputBehavior.IsValidCandidate("123456", InputKind.Integer, maxLength: 6));
        // 10-digit pagination paste (§6 cap = 6).
        Assert.False(NumericInputBehavior.IsValidCandidate("1234567890", InputKind.Integer, maxLength: 6));
    }

    // ----------------------------------------------------------------- Decimal
    [Theory]
    [InlineData("", 2)]
    [InlineData("0", 2)]
    [InlineData("1,5", 2)]
    [InlineData("1.5", 2)]
    [InlineData("12,34", 2)]
    [InlineData("1.", 2)]
    [InlineData("1.2345", 4)]
    [InlineData("1,2345", 4)]
    public void Decimal_AcceptsSingleSeparatorWithinMaxDecimals(string text, int maxDecimals) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.Decimal, maxDecimals));

    [Theory]
    [InlineData("1.234", 2)]
    [InlineData("1.2345", 3)]
    [InlineData("-3", 2)]
    [InlineData("+3", 2)]
    [InlineData("1e5", 2)]
    [InlineData("abc", 2)]
    [InlineData("1,2,3", 2)]
    [InlineData("1..2", 2)]
    [InlineData(" 1", 2)]
    [InlineData("1 ", 2)]
    public void Decimal_RejectsSignsLettersMultiSeparatorAndExcessDecimals(string text, int maxDecimals) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.Decimal, maxDecimals));

    // ------------------------------------------------------------------- Money
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("1500.50")]
    [InlineData("1500,50")]
    [InlineData("0,5")]
    // Local thousands candidate: single separator with a 3-digit group (DesktopMoneyParser
    // semantics stay untouched; the candidate only keeps the text typable/pasteable).
    [InlineData("1.500")]
    [InlineData("1.500,00")]
    [InlineData("1.500.000,00")]
    [InlineData("1,500.00")]
    public void Money_AcceptsEsVeAndUsdConventions(string text) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.Money));

    [Theory]
    [InlineData("abc")]
    [InlineData("-3")]
    [InlineData("1e5")]
    [InlineData(" 100")]
    [InlineData("100 ")]
    [InlineData("1.2345")]
    [InlineData("1..500")]
    [InlineData("1,2345")]
    public void Money_RejectsLettersSignsSpacesAndExcessDecimals(string text) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.Money));

    [Fact]
    public void Money_RejectsOversizedIntegerPart()
    {
        // 20-digit paste and 13 integer digits exceed the §6 money cap (<=12 integer digits).
        Assert.False(NumericInputBehavior.IsValidCandidate("12345678901234567890", InputKind.Money));
        Assert.False(NumericInputBehavior.IsValidCandidate("1234567890123", InputKind.Money));
        Assert.True(NumericInputBehavior.IsValidCandidate("123456789012,50", InputKind.Money, maxLength: 15));
        Assert.False(NumericInputBehavior.IsValidCandidate("123456789012,50", InputKind.Money, maxLength: 14));
    }

    // ---------------------------------------------------------------- Quantity
    [Theory]
    [InlineData("1,5", true, 3, true)]
    [InlineData("1.5", true, 3, true)]
    [InlineData("1.234", true, 3, true)]
    [InlineData("1,234", true, 3, true)]
    [InlineData("15", false, 3, true)]
    [InlineData("1.5", false, 3, false)]
    [InlineData("1,5", false, 3, false)]
    [InlineData("1.2345", true, 3, false)]
    [InlineData("abc", true, 3, false)]
    [InlineData("1e5", true, 3, false)]
    [InlineData("-3", true, 3, false)]
    [InlineData("1 5", true, 3, false)]
    public void Quantity_FractionalAwareTypingRules(string text, bool allowDecimals, int maxDecimals, bool expected) =>
        Assert.Equal(expected, QuantityInputParser.IsValidTypingText(text, allowDecimals, maxDecimals));

    [Fact]
    public void Quantity_EsVeCommaParsesAsDecimalNeverAsThousands()
    {
        Assert.True(QuantityInputParser.TryParse("1,5", allowDecimals: true, 3, out var value, out _));
        Assert.Equal(1.5m, value);
    }

    // ---------------------------------------------------------------- TimeHHmm
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("02")]
    [InlineData("2")]
    [InlineData("2:")]
    [InlineData("02:")]
    [InlineData("02:3")]
    [InlineData("02:30")]
    [InlineData("23:59")]
    [InlineData("00:00")]
    public void TimeHHmm_AcceptsValidPartialAndFinalValues(string text) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.TimeHHmm));

    [Theory]
    [InlineData("24:00")]
    [InlineData("23:60")]
    [InlineData("12:345")]
    [InlineData("123")]
    [InlineData("ab:cd")]
    [InlineData("23:5a")]
    [InlineData(" 23:30")]
    public void TimeHHmm_RejectsOutOfRangeAndMalformed(string text) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.TimeHHmm));

    [Fact]
    public void TimeHHmm_EnforcesMaxLengthFive() =>
        Assert.False(NumericInputBehavior.IsValidCandidate("23:59", InputKind.TimeHHmm, maxLength: 4));

    // --------------------------------------------------------------- CedulaRif
    [Theory]
    [InlineData("V12345678")]
    [InlineData("J-1234567")]
    [InlineData("v12345678")]
    [InlineData("E123")]
    [InlineData("")]
    public void CedulaRif_AcceptsVeJgpLettersDigitsAndDash(string text) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.CedulaRif, maxLength: 20));

    [Theory]
    [InlineData("X1234567")]
    [InlineData("V 123")]
    [InlineData("V123_456")]
    [InlineData("V12.345.678")]
    public void CedulaRif_RejectsForeignLettersSpacesUnderscoreAndDots(string text) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.CedulaRif, maxLength: 20));

    // ------------------------------------------------------------------- Phone
    [Theory]
    [InlineData("+58 412-5551234")]
    [InlineData("(0212) 555-1234")]
    [InlineData("04145551234")]
    [InlineData("")]
    public void Phone_AcceptsDigitsPlusDashSpacesAndParentheses(string text) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.Phone, maxLength: 20));

    [Theory]
    [InlineData("abc")]
    [InlineData("412#123")]
    [InlineData("58+412")]
    public void Phone_RejectsLettersAndMisplacedPlus(string text) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.Phone, maxLength: 20));

    // ------------------------------------------------------------ CurrencyCode
    [Theory]
    [InlineData("USD")]
    [InlineData("VES")]
    [InlineData("B")]
    [InlineData("")]
    public void CurrencyCode_AcceptsUppercaseLettersOnly(string text) =>
        Assert.True(NumericInputBehavior.IsValidCandidate(text, InputKind.CurrencyCode, maxLength: 10));

    [Theory]
    [InlineData("usd")]
    [InlineData("US1")]
    [InlineData("U D")]
    public void CurrencyCode_RejectsLowercaseDigitsAndSpaces(string text) =>
        Assert.False(NumericInputBehavior.IsValidCandidate(text, InputKind.CurrencyCode, maxLength: 10));

    // ------------------------------------------------------------- XAML guards
    [Fact]
    public void Xaml_RegisterReturnKeepsQuantityBehaviorStringsExactly()
    {
        var xaml = ReadView("RegisterReturnDialog.xaml");

        Assert.Equal(2, CountOccurrences(xaml, "QuantityInputBehavior.IsEnabled=\"True\""));
        Assert.Equal(2, CountOccurrences(xaml, "QuantityInputBehavior.AllowDecimals=\"{Binding IsFractional}\""));
        Assert.Equal(2, CountOccurrences(xaml, "QuantityInputBehavior.MaxDecimalPlaces=\"3\""));
    }

    [Fact]
    public void Xaml_PartialDeliveryQuantityUsesQuantityBehaviorAndNotesCap()
    {
        var xaml = ReadView("PartialDeliveryDialog.xaml");

        Assert.Contains("QuantityInputBehavior.IsEnabled=\"True\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxLength=\"300\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Xaml_StockCountContadoCellUsesQuantityBehavior()
    {
        var xaml = ReadView("StockCountView.xaml");

        Assert.Contains("QuantityInputBehavior.IsEnabled", xaml, StringComparison.Ordinal);
        Assert.Contains("QuantityInputBehavior.MaxDecimalPlaces", xaml, StringComparison.Ordinal);
        Assert.Contains("Header=\"CONTADO\"", xaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("InventoryView.xaml")]
    [InlineData("SalesHistoryView.xaml")]
    [InlineData("CreditReceivablesView.xaml")]
    [InlineData("CreditReceivablesPaidView.xaml")]
    [InlineData("CreditReceivablesAdvancesView.xaml")]
    [InlineData("ExchangeRateView.xaml")]
    [InlineData("SettingsView.xaml")]
    [InlineData("CashDrawerView.xaml")]
    [InlineData("ProductPickerDialog.xaml")]
    [InlineData("PendingOrdersView.xaml")]
    [InlineData("PendingPickupsView.xaml")]
    [InlineData("UsersManagementView.xaml")]
    public void Xaml_TargetPageInputsUseIntegerBehaviorWithMaxLengthSix(string view)
    {
        var xaml = ReadView(view);

        Assert.Contains("NumericInputBehavior.Kind=\"Integer\"", xaml, StringComparison.Ordinal);
        Assert.Contains("MaxLength=\"6\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Xaml_PosCartQuantityUsesFractionalBoundQuantityBehavior()
    {
        var xaml = ReadView("PosView.xaml");

        Assert.Contains("QuantityInputBehavior.AllowDecimals=\"{Binding IsFractional}\"", xaml, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string ReadView(string fileName)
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
