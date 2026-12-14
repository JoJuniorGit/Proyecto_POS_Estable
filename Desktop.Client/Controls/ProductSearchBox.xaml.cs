using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Desktop.Client.Controls;

/// <summary>
/// Shared product search box: flat Enterprise field, clear button, suggestions popup and the
/// Up/Down/Enter/Escape contract. The viewmodel owns search, stock/pricing rules and what an
/// accepted suggestion does; this control only presents results and preserves focus.
/// </summary>
public partial class ProductSearchBox : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(
            nameof(Text),
            typeof(string),
            typeof(ProductSearchBox),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(
            nameof(ItemsSource),
            typeof(IEnumerable),
            typeof(ProductSearchBox),
            new PropertyMetadata(null));

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public static readonly DependencyProperty SelectedItemProperty =
        DependencyProperty.Register(
            nameof(SelectedItem),
            typeof(object),
            typeof(ProductSearchBox),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    public static readonly DependencyProperty IsOpenProperty =
        DependencyProperty.Register(
            nameof(IsOpen),
            typeof(bool),
            typeof(ProductSearchBox),
            new FrameworkPropertyMetadata(
                false,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public bool IsOpen
    {
        get => (bool)GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.Register(
            nameof(Placeholder),
            typeof(string),
            typeof(ProductSearchBox),
            new PropertyMetadata(string.Empty));

    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public static readonly DependencyProperty InputTagProperty =
        DependencyProperty.Register(
            nameof(InputTag),
            typeof(object),
            typeof(ProductSearchBox),
            new PropertyMetadata(null));

    /// <summary>Optional tag for the inner TextBox (the POS scanner uses "PosSearchBox").</summary>
    public object? InputTag
    {
        get => GetValue(InputTagProperty);
        set => SetValue(InputTagProperty, value);
    }

    public static readonly DependencyProperty AutomationIdProperty =
        DependencyProperty.Register(
            nameof(AutomationId),
            typeof(string),
            typeof(ProductSearchBox),
            new PropertyMetadata(string.Empty));

    public string AutomationId
    {
        get => (string)GetValue(AutomationIdProperty);
        set => SetValue(AutomationIdProperty, value);
    }

    public static readonly DependencyProperty SuggestionsAutomationIdProperty =
        DependencyProperty.Register(
            nameof(SuggestionsAutomationId),
            typeof(string),
            typeof(ProductSearchBox),
            new PropertyMetadata(string.Empty));

    public string SuggestionsAutomationId
    {
        get => (string)GetValue(SuggestionsAutomationIdProperty);
        set => SetValue(SuggestionsAutomationIdProperty, value);
    }

    public static readonly DependencyProperty ClearCommandProperty =
        DependencyProperty.Register(
            nameof(ClearCommand),
            typeof(ICommand),
            typeof(ProductSearchBox),
            new PropertyMetadata(null));

    public ICommand? ClearCommand
    {
        get => (ICommand?)GetValue(ClearCommandProperty);
        set => SetValue(ClearCommandProperty, value);
    }

    public static readonly DependencyProperty EnterCommandProperty =
        DependencyProperty.Register(
            nameof(EnterCommand),
            typeof(ICommand),
            typeof(ProductSearchBox),
            new PropertyMetadata(null));

    public ICommand? EnterCommand
    {
        get => (ICommand?)GetValue(EnterCommandProperty);
        set => SetValue(EnterCommandProperty, value);
    }

    public static readonly DependencyProperty FocusCommandProperty =
        DependencyProperty.Register(
            nameof(FocusCommand),
            typeof(ICommand),
            typeof(ProductSearchBox),
            new PropertyMetadata(null));

    public ICommand? FocusCommand
    {
        get => (ICommand?)GetValue(FocusCommandProperty);
        set => SetValue(FocusCommandProperty, value);
    }

    public static readonly DependencyProperty PopupFooterProperty =
        DependencyProperty.Register(
            nameof(PopupFooter),
            typeof(object),
            typeof(ProductSearchBox),
            new PropertyMetadata(null));

    public object? PopupFooter
    {
        get => GetValue(PopupFooterProperty);
        set => SetValue(PopupFooterProperty, value);
    }

    public static readonly DependencyProperty HasNoResultsProperty =
        DependencyProperty.Register(
            nameof(HasNoResults),
            typeof(bool),
            typeof(ProductSearchBox),
            new PropertyMetadata(false));

    public bool HasNoResults
    {
        get => (bool)GetValue(HasNoResultsProperty);
        set => SetValue(HasNoResultsProperty, value);
    }

    public static readonly DependencyProperty NoResultsTextProperty =
        DependencyProperty.Register(
            nameof(NoResultsText),
            typeof(string),
            typeof(ProductSearchBox),
            new PropertyMetadata(string.Empty));

    public string NoResultsText
    {
        get => (string)GetValue(NoResultsTextProperty);
        set => SetValue(NoResultsTextProperty, value);
    }

    public ProductSearchBox()
    {
        InitializeComponent();
    }

    public void FocusInput()
    {
        InputBox.Focus();
        Keyboard.Focus(InputBox);
    }

    public void SelectAll() => InputBox.SelectAll();

    private void InputBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (FocusCommand?.CanExecute(null) == true)
        {
            FocusCommand.Execute(null);
        }

        if (!HasNoResults && SuggestionsList.Items.Count > 0)
        {
            IsOpen = true;
        }
    }

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ctrl+Enter is the edit-order modal save gesture; let it bubble to the window binding.
        if ((e.Key == Key.Enter || e.Key == Key.Return)
            && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            return;
        }

        var action = ProductSearchKeyboard.Resolve(
            e.Key,
            IsOpen,
            SuggestionsList.Items.Count,
            SuggestionsList.SelectedIndex,
            Text);

        if (action.Type == ProductSearchKeyActionType.None)
        {
            return;
        }

        e.Handled = true;
        switch (action.Type)
        {
            case ProductSearchKeyActionType.Move:
                IsOpen = true;
                SuggestionsList.SelectedIndex = action.Index;
                if (SuggestionsList.SelectedItem != null)
                {
                    SuggestionsList.ScrollIntoView(SuggestionsList.SelectedItem);
                }
                break;

            case ProductSearchKeyActionType.Select:
                object? item = IsOpen
                    && action.Index >= 0
                    && action.Index < SuggestionsList.Items.Count
                    ? SuggestionsList.Items[action.Index]
                    : null;
                ExecuteEnter(item);
                break;

            case ProductSearchKeyActionType.Clear:
                ClearFromKeyboard();
                break;
        }
    }

    private void ExecuteEnter(object? item)
    {
        if (EnterCommand == null)
        {
            FocusInput();
            return;
        }

        object? parameter = item ?? SelectedItem;
        if (EnterCommand.CanExecute(parameter))
        {
            EnterCommand.Execute(parameter);
        }

        FocusInput();
    }

    private void ClearFromKeyboard()
    {
        IsOpen = false;
        SelectedItem = null;
        Text = string.Empty;
        if (ClearCommand?.CanExecute(null) == true)
        {
            ClearCommand.Execute(null);
        }

        FocusInput();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        SelectedItem = null;
        if (ClearCommand == null)
        {
            Text = string.Empty;
        }

        // Let the bound clear command update the viewmodel before focusing; focusing first would
        // reopen the popup with the results that are about to be cleared.
        Dispatcher.BeginInvoke(new Action(FocusInput), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void SuggestionsList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var container = FindAncestor<ListBoxItem>(source);
        if (container?.DataContext is null)
        {
            return;
        }

        SelectedItem = container.DataContext;
        ExecuteEnter(container.DataContext);
        e.Handled = true;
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
}
