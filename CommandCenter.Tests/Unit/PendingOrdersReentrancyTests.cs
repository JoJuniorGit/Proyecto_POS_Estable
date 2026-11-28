using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;

namespace CommandCenter.Tests.Unit;

public class PendingOrdersReentrancyTests
{
    [Fact]
    public async Task EnsureLoaded_WhenAlreadyLoading_DoesNotOverlap_AndDefersASingleReload()
    {
        var (sales, _, _, vm) = CreateViewModel();
        using var vmDisposer = vm;
        var firstTcs = new TaskCompletionSource<(IEnumerable<SaleDto> Items, int TotalCount)>(TaskCreationOptions.RunContinuationsAsynchronously);
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>())).Returns(firstTcs.Task);

        var first = vm.EnsureLoadedAsync();
        var second = vm.EnsureLoadedAsync();

        await second;
        sales.Verify(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()), Times.Once);

        firstTcs.SetResult((new[] { CreateSale(1) }, 1));
        await first;

        sales.Verify(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()), Times.Exactly(2));
        Assert.Single(vm.PendingSales);
        Assert.False(vm.IsLoading);
    }

    [Fact]
    public async Task PageNavigation_WhenRefreshIsDeferred_ReloadsTheCurrentPageAfterThePageCompletes()
    {
        var (sales, _, _, vm) = CreateViewModel();
        using var vmDisposer = vm;
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()))
            .ReturnsAsync((new[] { CreateSale(10), CreateSale(11) }, 60));

        await vm.EnsureLoadedAsync();
        Assert.Equal(1, vm.CurrentPage);

        var pageTwoTcs = new TaskCompletionSource<(IEnumerable<SaleDto> Items, int TotalCount)>(TaskCreationOptions.RunContinuationsAsynchronously);
        sales.Setup(s => s.GetPendingSalesPagedAsync(25, 25, It.IsAny<string?>())).Returns(pageTwoTcs.Task);

        var pageTwoTask = vm.NextPageCommand.ExecuteAsync(null);
        var refreshTask = vm.EnsureLoadedAsync();

        pageTwoTcs.SetResult((new[] { CreateSale(20) }, 60));
        await pageTwoTask;
        await refreshTask;

        sales.Verify(s => s.GetPendingSalesPagedAsync(25, 25, It.IsAny<string?>()), Times.Once);
        sales.Verify(s => s.GetPendingSalesPagedAsync(25, 0, It.IsAny<string?>()), Times.Exactly(2));
        Assert.Equal(1, vm.CurrentPage);
        Assert.Equal(new[] { 10, 11 }, vm.PendingSales.Select(s => s.Id).ToArray());
    }

    private static (Mock<ISalesService> Sales, Mock<IExchangeRateService> Rate, Mock<IDialogService> Dialogs, PendingOrdersViewModel Vm) CreateViewModel()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        rate.Setup(r => r.GetCurrentRateAsync()).ReturnsAsync((50m, (DateTime?)null));
        var dialogs = new Mock<IDialogService>();

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Admin Test", Cedula = "V-1", Role = UserRole.Admin });

        var vm = new PendingOrdersViewModel(
            sales.Object,
            rate.Object,
            new Mock<IPaymentService>().Object,
            dialogs.Object,
            session);

        // Aísla del bus global compartido entre pruebas: un mensaje externo dispararía un
        // EnsureLoadedAsync extra y rompería las aserciones de reentrancia (overlap/defers).
        WeakReferenceMessenger.Default.UnregisterAll(vm);

        return (sales, rate, dialogs, vm);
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
}
