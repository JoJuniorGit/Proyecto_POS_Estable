using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Core.Common;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class SalesHistoryViewModel
{
    private readonly HashSet<string> _knownCashiers = new(StringComparer.OrdinalIgnoreCase);
    public const string TestCashierName = "BOT_STRESS_TEST";

    private List<SaleHistoryDto> _pageBuffer = new();

    private ObservableCollection<string> _cashiers = new();
    public ObservableCollection<string> Cashiers
    {
        get => _cashiers;
        private set => SetProperty(ref _cashiers, value);
    }

    private string _cashierFilterText = string.Empty;
    public string CashierFilterText
    {
        get => _cashierFilterText;
        set
        {
            if (SetProperty(ref _cashierFilterText, value ?? string.Empty))
            {
                ApplyCurrentPageFilter();
            }
        }
    }

    private bool _hideTestTransactions;
    public bool HideTestTransactions
    {
        get => _hideTestTransactions;
        set
        {
            if (SetProperty(ref _hideTestTransactions, value))
            {
                ApplyCurrentPageFilter();
            }
        }
    }

    private string _draftCashierFilterText = string.Empty;
    public string DraftCashierFilterText
    {
        get => _draftCashierFilterText;
        set => SetProperty(ref _draftCashierFilterText, value ?? string.Empty);
    }

    private bool _draftHideTestTransactions;
    public bool DraftHideTestTransactions
    {
        get => _draftHideTestTransactions;
        set => SetProperty(ref _draftHideTestTransactions, value);
    }

    private bool _isFilterFlyoutOpen;
    public bool IsFilterFlyoutOpen
    {
        get => _isFilterFlyoutOpen;
        set => SetProperty(ref _isFilterFlyoutOpen, value);
    }

    public bool HasActiveSecondaryFilters
    {
        get => _hideTestTransactions || !string.IsNullOrWhiteSpace(_cashierFilterText);
    }

    /// <summary>Condiciones de venta homologadas con Web/Backend (valores de contrato).</summary>
    public IReadOnlyList<SaleConditionOption> SaleConditionOptions { get; } = new[]
    {
        new SaleConditionOption("all", "Todas"),
        new SaleConditionOption("cash", "Contado"),
        new SaleConditionOption("credit", "Crédito"),
    };

    private string _saleConditionValue = "all";
    /// <summary>Condición de venta del filtro principal; se resuelve en servidor.</summary>
    public string SaleConditionValue
    {
        get => _saleConditionValue;
        set
        {
            if (SetProperty(ref _saleConditionValue, string.IsNullOrWhiteSpace(value) ? "all" : value))
            {
                CurrentPage = 1;
                LoadHistoryAsync().SafeFireAndForget("SalesHistoryViewModel.SaleConditionChanged");
            }
        }
    }

    [RelayCommand]
    private void OpenFilterFlyout()
    {
        DraftCashierFilterText = CashierFilterText;
        DraftHideTestTransactions = HideTestTransactions;
        IsFilterFlyoutOpen = true;
    }

    [RelayCommand]
    private void CloseFilterFlyout()
    {
        IsFilterFlyoutOpen = false;
    }

    [RelayCommand]
    private void ApplySecondaryFilters()
    {
        CashierFilterText = DraftCashierFilterText;
        HideTestTransactions = DraftHideTestTransactions;
        IsFilterFlyoutOpen = false;
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    [RelayCommand]
    private void ClearSecondaryFilterDrafts()
    {
        DraftCashierFilterText = string.Empty;
        DraftHideTestTransactions = false;
    }

    /// <summary>Resets the visible filters and returns to today's Venezuela business day.</summary>
    [RelayCommand]
    private async System.Threading.Tasks.Task ClearFiltersAsync()
    {
        _searchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
        CashierFilterText = string.Empty;
        HideTestTransactions = false;
        DraftCashierFilterText = string.Empty;
        DraftHideTestTransactions = false;
        IsFilterFlyoutOpen = false;
        _saleConditionValue = "all";
        OnPropertyChanged(nameof(SaleConditionValue));

        var today = Core.Helpers.TimeZoneHelper.GetVenezuelaDate().ToDateTime(TimeOnly.MinValue);
        _startDate = today;
        _endDate = today;
        OnPropertyChanged(nameof(StartDate));
        OnPropertyChanged(nameof(EndDate));

        CurrentPage = 1;
        await LoadHistoryAsync();
    }

    private int _hiddenByFilterCount;
    public int HiddenByFilterCount
    {
        get => _hiddenByFilterCount;
        private set
        {
            if (SetProperty(ref _hiddenByFilterCount, value))
            {
                OnPropertyChanged(nameof(HiddenByFilterSummary));
            }
        }
    }

    public string HiddenByFilterSummary
    {
        get
        {
            return HiddenByFilterCount > 0
                ? $"Ocultas por el filtro: {HiddenByFilterCount}"
                : "Todas las ventas de la página se muestran";
        }
    }

    private bool IsSaleVisible(SaleHistoryDto sale)
    {
        if (_hideTestTransactions && string.Equals(sale.CashierName, TestCashierName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string term = _cashierFilterText.Trim();
        if (term.Length > 0 && sale.CashierName.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0)
        {
            return false;
        }

        return true;
    }

    private void ApplyCurrentPageFilter()
    {
        OnPropertyChanged(nameof(HasActiveSecondaryFilters));
        var visible = _pageBuffer.Where(IsSaleVisible).ToList();
        ReplaceCollection(Sales, visible);
        TotalBsSForThePeriod = visible.Sum(s => s.FinalPaidAmountBsS);
        TotalUsdForThePeriod = visible.Sum(s => s.EffectiveTotalUSD);
        HiddenByFilterCount = _pageBuffer.Count - visible.Count;
        NotifyInvoiceNavigationCanExecute();
    }
}

/// <summary>Opción del filtro Condición del historial (valor de contrato + etiqueta es-VE).</summary>
public sealed record SaleConditionOption(string Value, string Label);