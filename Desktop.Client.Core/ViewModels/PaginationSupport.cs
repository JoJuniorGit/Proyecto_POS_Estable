using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Shared catalog-style pagination math (window of current ±2, clamping and summaries). The
/// per-list state stays in the owning ViewModel so its existing bindings keep working.
/// </summary>
public static class PaginationSupport
{
    public const int DefaultPageSize = 25;
    private const int PageWindowRadius = 2;

    public static int ComputeTotalPages(int totalCount, int pageSize)
    {
        if (totalCount <= 0 || pageSize <= 0) return 0;
        return (int)Math.Ceiling(totalCount / (double)pageSize);
    }

    public static int ClampPage(int page, int totalPages)
    {
        if (totalPages <= 0) return 1;
        return Math.Clamp(page, 1, totalPages);
    }

    public static string BuildPageSummary(
        int currentPage,
        int totalPages,
        int totalCount,
        string singularNoun,
        string pluralNoun)
    {
        if (totalCount <= 0 || totalPages <= 0)
        {
            return $"Página 0 de 0 (0 {pluralNoun})";
        }

        int safePage = ClampPage(currentPage, totalPages);
        string noun = totalCount == 1 ? singularNoun : pluralNoun;
        return $"Página {safePage} de {totalPages} ({totalCount} {noun})";
    }

    public static void UpdatePageNumbers(
        ObservableCollection<PageNumberItem> numbers,
        int currentPage,
        int totalPages)
    {
        numbers.Clear();
        if (totalPages <= 0) return;

        int safePage = ClampPage(currentPage, totalPages);
        int startPage = Math.Max(1, safePage - PageWindowRadius);
        int endPage = Math.Min(totalPages, safePage + PageWindowRadius);

        for (int page = startPage; page <= endPage; page++)
        {
            numbers.Add(new PageNumberItem
            {
                PageNumber = page,
                IsActive = page == safePage
            });
        }
    }
}

/// <summary>
/// Reusable pagination state for operational lists that mirror the catalog bar. Derived
/// ViewModels own the load path through <see cref="LoadPageAsync"/>; this base only publishes the
/// page window, summary and navigation commands.
/// </summary>
public abstract partial class PaginatedListViewModelBase : ObservableObject
{
    private readonly string _singularNoun;
    private readonly string _pluralNoun;

    protected PaginatedListViewModelBase(int pageSize, string singularNoun, string pluralNoun)
    {
        PageSize = pageSize > 0 ? pageSize : PaginationSupport.DefaultPageSize;
        _singularNoun = singularNoun;
        _pluralNoun = pluralNoun;
        _pageSummary = PaginationSupport.BuildPageSummary(1, 0, 0, singularNoun, pluralNoun);
    }

    public int PageSize { get; }

    [ObservableProperty]
    private int _currentPage = 1;

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _totalPages;

    [ObservableProperty]
    private string _pageSummary;

    [ObservableProperty]
    private string _targetPageInput = "1";

    public ObservableCollection<PageNumberItem> PageNumbers { get; } = new();

    /// <summary>True while a page request is in flight; navigation must stay disabled.</summary>
    protected abstract bool IsPaginationBusy { get; }

    /// <summary>Loads the requested page; the derived ViewModel owns service calls and state.</summary>
    protected abstract Task LoadPageAsync(int page);

    public bool CanGoFirst => !IsPaginationBusy && CurrentPage > 1 && TotalPages > 1;
    public bool CanGoPrevious => !IsPaginationBusy && CurrentPage > 1 && TotalPages > 1;
    public bool CanGoNext => !IsPaginationBusy && CurrentPage < TotalPages && TotalPages > 1;
    public bool CanGoLast => !IsPaginationBusy && CurrentPage < TotalPages && TotalPages > 1;

    partial void OnCurrentPageChanged(int value) => NotifyPaginationCanExecute();
    partial void OnTotalPagesChanged(int value) => NotifyPaginationCanExecute();

    protected void NotifyPaginationCanExecute()
    {
        OnPropertyChanged(nameof(CanGoFirst));
        OnPropertyChanged(nameof(CanGoPrevious));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(CanGoLast));
    }

    protected void NotifyPaginationBusyChanged() => NotifyPaginationCanExecute();

    /// <summary>Publishes a page after a successful load. Empty results mirror the catalog (page 0).</summary>
    protected void ApplyPagination(int page, int totalCount)
    {
        TotalCount = Math.Max(0, totalCount);
        TotalPages = PaginationSupport.ComputeTotalPages(TotalCount, PageSize);
        CurrentPage = TotalPages <= 0 ? 0 : PaginationSupport.ClampPage(page, TotalPages);
        PageSummary = PaginationSupport.BuildPageSummary(
            CurrentPage,
            TotalPages,
            TotalCount,
            _singularNoun,
            _pluralNoun);
        TargetPageInput = CurrentPage > 0
            ? CurrentPage.ToString(CultureInfo.InvariantCulture)
            : "0";
        PaginationSupport.UpdatePageNumbers(PageNumbers, CurrentPage, TotalPages);
        NotifyPaginationCanExecute();
    }

    [RelayCommand]
    private async Task FirstPageAsync()
    {
        if (!CanGoFirst) return;
        await LoadPageAsync(1);
    }

    [RelayCommand]
    private async Task PreviousPageAsync()
    {
        if (!CanGoPrevious) return;
        await LoadPageAsync(CurrentPage - 1);
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (!CanGoNext) return;
        await LoadPageAsync(CurrentPage + 1);
    }

    [RelayCommand]
    private async Task LastPageAsync()
    {
        if (!CanGoLast) return;
        await LoadPageAsync(TotalPages);
    }

    [RelayCommand]
    private async Task GoToPageAsync(int page)
    {
        if (page >= 1 && page <= TotalPages && page != CurrentPage)
        {
            await LoadPageAsync(page);
        }
    }

    [RelayCommand]
    private async Task SubmitGoToPageAsync()
    {
        if (int.TryParse(TargetPageInput, out int target) && TotalPages > 0)
        {
            int clamped = Math.Clamp(target, 1, TotalPages);
            if (clamped != CurrentPage)
            {
                await LoadPageAsync(clamped);
            }
            else
            {
                TargetPageInput = CurrentPage.ToString(CultureInfo.InvariantCulture);
            }
        }
        else
        {
            TargetPageInput = CurrentPage > 0
                ? CurrentPage.ToString(CultureInfo.InvariantCulture)
                : "1";
        }
    }
}
