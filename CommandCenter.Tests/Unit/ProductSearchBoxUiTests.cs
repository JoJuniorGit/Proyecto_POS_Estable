using System;
using System.IO;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Structural pin for the shared WPF product search box: both the POS and the edit-order modal
/// consume the same UserControl, and the critical POS wiring (scanner tag, F2 focus, keyboard
/// and click selection) is still present.
/// </summary>
public class ProductSearchBoxUiTests
{
    [Fact]
    public void PosView_UsesTheSharedProductSearchBox()
    {
        var xaml = File.ReadAllText(ResolveFile("Desktop.Client/Views/PosView.xaml"));

        Assert.Contains("<controls:ProductSearchBox", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ProductSearch\"", xaml, StringComparison.Ordinal);
        Assert.Contains("EnterCommand=\"{Binding SubmitSearchOrScanCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ClearCommand=\"{Binding ClearSearchCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("InputTag=\"PosSearchBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationId=\"Pos_SearchInput\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SuggestionsAutomationId=\"Pos_SuggestionsList\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SearchKeyboardBehavior", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Popup IsOpen=\"{Binding HasSuggestions", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void EditSaleDialog_UsesTheSharedProductSearchBox()
    {
        var xaml = File.ReadAllText(ResolveFile("Desktop.Client/Views/EditSaleDialog.xaml"));

        Assert.Contains("<controls:ProductSearchBox", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"ProductSearch\"", xaml, StringComparison.Ordinal);
        Assert.Contains("EnterCommand=\"{Binding SubmitSearchOrScanCommand}\"", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationId=\"EditSale_SearchInput\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("EditSearchFrameStyle", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SearchTextBox_PreviewKeyDown", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("<Popup IsOpen=\"{Binding IsSuggestionsOpen", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedSearchBox_KeepsTheEnterpriseFlatContract()
    {
        var xaml = File.ReadAllText(ResolveFile("Desktop.Client/Controls/ProductSearchBox.xaml"));

        Assert.Contains("BorderBrush\" Value=\"#94A3B8\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderBrush\" Value=\"#6D28D9\"", xaml, StringComparison.Ordinal);
        Assert.Contains("BorderThickness\" Value=\"1.2\"", xaml, StringComparison.Ordinal);
        Assert.Contains("CornerRadius\" Value=\"10\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Height\" Value=\"44\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"×\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PopupAnimation=\"Fade\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Typography.NumeralAlignment=\"Tabular\"", xaml, StringComparison.Ordinal);
        Assert.Contains("SuggestionLocalPriceConverter", xaml, StringComparison.Ordinal);
        Assert.Contains("ItemContainerStyle=\"{StaticResource ProductSearchSuggestionItemStyle}\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("DropShadowEffect", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("{Binding PriceUSD", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedSearchBox_HandlesKeyboardAndClickSelection()
    {
        var xaml = File.ReadAllText(ResolveFile("Desktop.Client/Controls/ProductSearchBox.xaml"));
        var code = File.ReadAllText(ResolveFile("Desktop.Client/Controls/ProductSearchBox.xaml.cs"));

        Assert.Contains("PreviewMouseLeftButtonUp=\"SuggestionsList_PreviewMouseLeftButtonUp\"", xaml, StringComparison.Ordinal);
        Assert.Contains("ProductSearchKeyboard.Resolve", code, StringComparison.Ordinal);
        Assert.Contains("private void SuggestionsList_PreviewMouseLeftButtonUp", code, StringComparison.Ordinal);
        Assert.Contains("ExecuteEnter", code, StringComparison.Ordinal);
        Assert.Contains("FocusInput", code, StringComparison.Ordinal);
    }

    [Fact]
    public void PosView_KeepsF2AndTheScannerFocusContract()
    {
        var codeBehind = File.ReadAllText(ResolveFile("Desktop.Client/Views/PosView.xaml.cs"));
        var scanner = File.ReadAllText(ResolveFile("Desktop.Client/Helpers/KeyboardWedgeScannerListener.cs"));

        Assert.Contains("e.Key == Key.F2", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ProductSearch.FocusInput()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("ProductSearch.SelectAll()", codeBehind, StringComparison.Ordinal);
        Assert.Contains("AddProductByCodeAsync(code)", codeBehind, StringComparison.Ordinal);
        Assert.Contains("PosSearchBox", scanner, StringComparison.Ordinal);
    }

    private static string ResolveFile(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(
                current.FullName,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró {relativePath}.");
    }
}
