using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S1-S5: catalog-style pagination for the operational lists. Covers the client query contract
/// (search/status/sort/page/pageSize and count headers) plus the ViewModel page window, page reset
/// on search/filter changes, navigation offsets and out-of-range clamping.
/// </summary>
public class OperationalListsPaginationTests
{
    // ── Client services ────────────────────────────────────────────────────

    [Fact]
    public async Task GetPendingSalesPagedAsync_AppendsEncodedSearchAndReadsTotalHeader()
    {
        var handler = new HeaderCapturingHandler("[]");
        handler.ResponseHeaders["X-Total-Count"] = "57";
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        var (items, totalCount) = await service.GetPendingSalesPagedAsync(25, 50, "Ana Pérez");

        Assert.Empty(items);
        Assert.Equal(57, totalCount);
        var uri = Assert.Single(handler.Requests).RequestUri!;
        Assert.Contains("limit=25", uri.Query);
        Assert.Contains("offset=50", uri.Query);
        Assert.Contains("search=Ana%20P%C3%A9rez", uri.Query);
    }

    [Fact]
    public async Task GetPendingSalesPagedAsync_OmitsEmptySearch()
    {
        var handler = new HeaderCapturingHandler("[]");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        await service.GetPendingSalesPagedAsync(25, 0);

        var uri = Assert.Single(handler.Requests).RequestUri!;
        Assert.DoesNotContain("search=", uri.Query);
    }

    [Fact]
    public async Task GetPendingPickupsPagedAsync_SendsFiltersAndReadsChipHeaders()
    {
        var handler = new HeaderCapturingHandler("[]");
        handler.ResponseHeaders["X-Total-Count"] = "12";
        handler.ResponseHeaders["X-Not-Picked-Count"] = "7";
        handler.ResponseHeaders["X-Partial-Count"] = "5";
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        var (items, totalCount, notPickedUpCount, partialCount) =
            await service.GetPendingPickupsPagedAsync(25, 25, "carlos", "Partial", "OldestFirst");

        Assert.Empty(items);
        Assert.Equal(12, totalCount);
        Assert.Equal(7, notPickedUpCount);
        Assert.Equal(5, partialCount);
        var uri = Assert.Single(handler.Requests).RequestUri!;
        Assert.Contains("limit=25", uri.Query);
        Assert.Contains("offset=25", uri.Query);
        Assert.Contains("search=carlos", uri.Query);
        Assert.Contains("status=Partial", uri.Query);
        Assert.Contains("sort=OldestFirst", uri.Query);
    }

    [Fact]
    public async Task GetPendingPickupsPagedAsync_OmitsEmptyFilters()
    {
        var handler = new HeaderCapturingHandler("[]");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        await service.GetPendingPickupsPagedAsync(25, 0);

        var uri = Assert.Single(handler.Requests).RequestUri!;
        Assert.DoesNotContain("search=", uri.Query);
        Assert.DoesNotContain("status=", uri.Query);
        Assert.DoesNotContain("sort=", uri.Query);
    }

    [Fact]
    public async Task GetCreditReceivablesAsync_SendsPageAndPageSize()
    {
        var handler = new HeaderCapturingHandler("""
            { "items": [], "totalOpenUSD": 0, "totalOverdueUSD": 0, "openCount": 0,
              "todayRate": 40, "totalCount": 0, "page": 3, "pageSize": 25, "hasMore": false }
            """);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var service = new SalesService(client);

        var result = await service.GetCreditReceivablesAsync(new CreditReceivablesFilterClientDto
        {
            CustomerId = 7,
            Search = "Ana",
            Page = 3,
            PageSize = 25
        });

        Assert.Equal(3, result.Page);
        Assert.Equal(25, result.PageSize);
        var uri = Assert.Single(handler.Requests).RequestUri!;
        Assert.Contains("page=3", uri.Query);
        Assert.Contains("pageSize=25", uri.Query);
    }

    // ── Pending orders ViewModel ──────────────────────────────────────────

    [Fact]
    public async Task PendingOrders_NextPage_RequestsTheExpectedOffsetAndClampsTheWindow()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        rate.Setup(s => s.GetCurrentRateAsync()).ReturnsAsync((50m, (DateTime?)null));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()))
            .ReturnsAsync((new[] { CreateSale(1) }, 60));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 25, It.IsAny<string?>()))
            .ReturnsAsync((new[] { CreateSale(2) }, 60));
        var vm = CreatePendingOrders(sales, rate);
        using var _ = vm;

        await vm.EnsureLoadedAsync();
        Assert.Equal(1, vm.CurrentPage);
        Assert.Equal(3, vm.TotalPages);
        Assert.Equal(new[] { 1, 2, 3 }, vm.PageNumbers.Select(p => p.PageNumber));
        Assert.True(vm.CanGoNext);

        await vm.NextPageCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.CurrentPage);
        sales.Verify(s => s.GetPendingSalesPagedAsync(25, 25, It.IsAny<string?>()), Times.Once);
        Assert.Equal(new[] { 2 }, vm.PendingSales.Select(s => s.Id));
    }

    [Fact]
    public async Task PendingOrders_SearchResetsToPageOne_AndReloadsTheServerPage()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        rate.Setup(s => s.GetCurrentRateAsync()).ReturnsAsync((50m, (DateTime?)null));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()))
            .ReturnsAsync((new[] { CreateSale(1) }, 60));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 25, It.IsAny<string?>()))
            .ReturnsAsync((new[] { CreateSale(2) }, 60));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 0, "ana"))
            .ReturnsAsync((new[] { CreateSale(9) }, 1));
        var vm = CreatePendingOrders(sales, rate);
        using var _ = vm;

        await vm.EnsureLoadedAsync();
        await vm.NextPageCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.CurrentPage);

        vm.SearchQuery = "ana";
        await vm.SearchRefreshTask;

        sales.Verify(s => s.GetPendingSalesPagedAsync(25, 0, "ana"), Times.Once);
        Assert.Equal(1, vm.CurrentPage);
        Assert.Equal(1, vm.TotalPages);
        Assert.Equal(new[] { 9 }, vm.PendingSales.Select(s => s.Id));
    }

    [Fact]
    public async Task PendingOrders_FailedPageLoad_KeepsTheCurrentPageState()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        rate.Setup(s => s.GetCurrentRateAsync()).ReturnsAsync((50m, (DateTime?)null));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()))
            .ReturnsAsync((new[] { CreateSale(1) }, 60));
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 25, It.IsAny<string?>()))
            .ThrowsAsync(new HttpRequestException("network down"));
        var dialogs = new Mock<IDialogService>();
        var vm = CreatePendingOrders(sales, rate, dialogs);
        using var _ = vm;

        await vm.EnsureLoadedAsync();
        await vm.NextPageCommand.ExecuteAsync(null);

        Assert.Equal(1, vm.CurrentPage);
        Assert.Equal(60, vm.TotalCount);
        Assert.Equal(new[] { 1 }, vm.PendingSales.Select(s => s.Id));
        dialogs.Verify(d => d.ShowError("Error", It.IsAny<string>()), Times.Once);
    }

    // ── Pending pickups ViewModel ─────────────────────────────────────────

    [Fact]
    public async Task PendingPickups_UsesServerChipCountsAndStatusSortMapping()
    {
        var sales = new Mock<ISalesService>();
        var notPickedUp = CreatePickup(1);
        var partial = CreatePickup(2, deliveredUnits: 1m, status: "PartiallyDelivered");
        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, null, null, null))
            .ReturnsAsync((new[] { notPickedUp, partial }, 30, 18, 12));
        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, null, "Partial", null))
            .ReturnsAsync((new[] { partial }, 12, 18, 12));
        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, null, "Partial", "OldestFirst"))
            .ReturnsAsync((new[] { partial }, 12, 18, 12));
        var vm = CreatePendingPickups(sales);
        using var _ = vm;

        await vm.EnsureLoadedAsync();

        Assert.Equal("Todas (30)", vm.AllFilterLabel);
        Assert.Equal("Sin retirar (18)", vm.NotPickedUpFilterLabel);
        Assert.Equal("Parciales (12)", vm.PartialFilterLabel);
        Assert.Equal(2, vm.TotalPages);

        vm.SelectedStatusFilter = PickupStatusFilter.Partial;
        await vm.FilterReloadTask;

        sales.Verify(s => s.GetPendingPickupsPagedAsync(25, 0, null, "Partial", null), Times.Once);
        Assert.Equal(1, vm.CurrentPage);
        Assert.Same(partial, Assert.Single(vm.FilteredPickups));

        vm.SelectedSortOption = vm.SortOptions.Single(o => o.Mode == PickupSortMode.OldestFirst);
        await vm.FilterReloadTask;

        sales.Verify(s => s.GetPendingPickupsPagedAsync(25, 0, null, "Partial", "OldestFirst"), Times.Once);
        Assert.Equal(1, vm.CurrentPage);
    }

    [Fact]
    public async Task PendingPickups_NextPage_RequestsOffsetAndSelectsFirstRowOfTheNewPage()
    {
        var sales = new Mock<ISalesService>();
        var first = CreatePickup(1);
        var second = CreatePickup(2);
        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, null, null, null))
            .ReturnsAsync((new[] { first }, 30, 20, 10));
        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 25, null, null, null))
            .ReturnsAsync((new[] { second }, 30, 20, 10));
        var vm = CreatePendingPickups(sales);
        using var _ = vm;

        await vm.EnsureLoadedAsync();
        Assert.Same(first, vm.SelectedCustody);

        await vm.NextPageCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.CurrentPage);
        Assert.Equal("2", vm.TargetPageInput);
        Assert.Same(second, vm.SelectedCustody);
    }

    [Fact]
    public async Task PendingPickups_SearchDebounceResetsToPageOneAndSendsTheTerm()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, "carlos", null, null))
            .ReturnsAsync((new[] { CreatePickup(1) }, 1, 1, 0));
        var vm = CreatePendingPickups(sales);
        using var _ = vm;

        vm.SearchQuery = "carlos";
        await vm.SearchRefreshTask;

        sales.Verify(s => s.GetPendingPickupsPagedAsync(25, 0, "carlos", null, null), Times.Once);
        Assert.Equal(1, vm.CurrentPage);
    }

    // ── Credit receivables pending ViewModel ──────────────────────────────

    [Fact]
    public async Task CreditReceivables_SendsPageAndPageSizeAndClampsWhenTheServerShrinks()
    {
        var sales = new Mock<ISalesService>();
        int datasetCount = 60;
        sales.Setup(s => s.GetCreditReceivablesAsync(It.IsAny<CreditReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreditReceivablesFilterClientDto filter, CancellationToken _) =>
            {
                // The server reports a smaller filtered set when the out-of-range page is requested.
                if (filter.Page >= 3)
                {
                    datasetCount = 30;
                }

                return new CreditReceivablesClientDto
                {
                    Items = new List<CreditReceivableClientItemDto>(),
                    TotalOpenUSD = 0m,
                    TotalOverdueUSD = 0m,
                    OpenCount = datasetCount,
                    TodayRate = 40m,
                    TotalCount = datasetCount,
                    Page = filter.Page,
                    PageSize = filter.PageSize,
                    HasMore = filter.Page * filter.PageSize < datasetCount
                };
            });
        var vm = CreateCreditReceivables(sales);
        using var _ = vm;

        await vm.EnsureLoadedAsync();

        Assert.Equal(1, vm.CurrentPage);
        Assert.Equal(3, vm.TotalPages);
        sales.Verify(s => s.GetCreditReceivablesAsync(
            It.Is<CreditReceivablesFilterClientDto>(f => f.Page == 1 && f.PageSize == 25),
            It.IsAny<CancellationToken>()), Times.Once);

        await vm.GoToPageCommand.ExecuteAsync(3);

        Assert.Equal(2, vm.CurrentPage);
        Assert.Equal(2, vm.TotalPages);
        sales.Verify(s => s.GetCreditReceivablesAsync(
            It.Is<CreditReceivablesFilterClientDto>(f => f.Page == 2 && f.PageSize == 25),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreditReceivables_FilterChangesResetThePageToFirst()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCreditReceivablesAsync(It.IsAny<CreditReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditReceivablesClientDto
            {
                TotalCount = 60,
                OpenCount = 60,
                Page = 1,
                PageSize = 25
            });
        var vm = CreateCreditReceivables(sales);
        using var _ = vm;

        await vm.EnsureLoadedAsync();
        vm.CurrentPage = 3;

        vm.SearchQuery = "ana";
        Assert.Equal(1, vm.CurrentPage);

        vm.CurrentPage = 2;
        vm.SelectedStatus = "Vencida";
        Assert.Equal(1, vm.CurrentPage);

        vm.CurrentPage = 2;
        vm.OverdueOnly = true;
        Assert.Equal(1, vm.CurrentPage);
    }

    // ── Paid receivables ──────────────────────────────────────────────────

    [Fact]
    public async Task PaidReceivables_ExposesAdvancedPageWindowAndNavigation()
    {
        var sales = new Mock<ISalesService>();
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(Array.Empty<PaymentMethodDto>());
        sales.Setup(s => s.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaidReceivablesFilterClientDto filter, CancellationToken _) => new PaidReceivablesClientDto
            {
                Items = new List<PaidReceivableClientItemDto>(),
                Summary = new PaidReceivablesSummaryClientDto(),
                TotalCount = 60,
                Page = filter.Page,
                PageSize = filter.PageSize,
                HasMore = filter.Page < 3
            });
        var vm = new CreditReceivablesViewModel(sales.Object, payments.Object, new Mock<IDialogService>().Object);
        using var _ = vm;

        await vm.SelectPaidCommand.ExecuteAsync(null);

        Assert.Equal(3, vm.PaidTotalPages);
        Assert.Equal(new[] { 1, 2, 3 }, vm.PaidPageNumbers.Select(p => p.PageNumber));
        Assert.Contains("1", vm.PaidPageSummary);
        Assert.Contains("3", vm.PaidPageSummary);

        await vm.PaidNextPageCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.PaidPage);
        Assert.Contains("2", vm.PaidPageSummary);

        await vm.PaidLastPageCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.PaidPage);
        Assert.False(vm.CanPaidNextPage);

        vm.PaidTargetPageInput = "2";
        await vm.SubmitPaidGoToPageCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.PaidPage);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static PendingOrdersViewModel CreatePendingOrders(
        Mock<ISalesService> sales,
        Mock<IExchangeRateService> rate,
        Mock<IDialogService>? dialogs = null)
    {
        var vm = new PendingOrdersViewModel(
            sales.Object,
            rate.Object,
            new Mock<IPaymentService>().Object,
            (dialogs ?? new Mock<IDialogService>()).Object);
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(vm);
        return vm;
    }

    private static PendingPickupsViewModel CreatePendingPickups(Mock<ISalesService> sales)
    {
        var vm = new PendingPickupsViewModel(sales.Object, new Mock<IDialogService>().Object);
        return vm;
    }

    private static CreditReceivablesViewModel CreateCreditReceivables(Mock<ISalesService> sales)
    {
        var vm = new CreditReceivablesViewModel(
            sales.Object,
            new Mock<IPaymentService>().Object,
            new Mock<IDialogService>().Object);
        vm.ReceiptOpener = (_, _) => Task.CompletedTask;
        return vm;
    }

    private static SaleDto CreateSale(int id) => new()
    {
        Id = id,
        Status = "OnHold",
        Date = DateTime.UtcNow.AddMinutes(-id),
        TotalUSD = 100m,
        TotalBsS = 5000m,
        RemainingBalanceUSD = 100m,
        CustomerId = 1,
        CustomerName = "Cliente Test"
    };

    private static PendingPickupClientDto CreatePickup(
        int saleId,
        decimal deliveredUnits = 0m,
        string status = "PendingPickup") => new()
    {
        SaleId = saleId,
        InvoiceNumber = 100 + saleId,
        Date = DateTime.UtcNow.AddMinutes(-saleId),
        CustomerName = $"Cliente {saleId}",
        CustomerCedula = $"V-{saleId}",
        TotalUnits = 2m,
        DeliveredUnits = deliveredUnits,
        DeliveryStatus = status
    };

    private sealed class HeaderCapturingHandler : HttpMessageHandler
    {
        private readonly string _payload;

        public HeaderCapturingHandler(string payload) => _payload = payload;

        public Dictionary<string, string> ResponseHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_payload, Encoding.UTF8, "application/json")
            };
            foreach (var header in ResponseHeaders)
            {
                response.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return Task.FromResult(response);
        }
    }
}
