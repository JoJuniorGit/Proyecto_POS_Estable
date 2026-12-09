using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Messages;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;

namespace CommandCenter.Tests.Unit;

public class ViewModelDisposalTests
{
    [Theory]
    [InlineData(typeof(CashDrawerViewModel))]
    [InlineData(typeof(PendingOrdersViewModel))]
    [InlineData(typeof(ExchangeRateViewModel))]
    [InlineData(typeof(CustomerManagementViewModel))]
    [InlineData(typeof(CustomerPickerViewModel))]
    [InlineData(typeof(MainViewModel))]
    public void TargetViewModels_ImplementIDisposable(Type viewModelType)
        => Assert.True(typeof(IDisposable).IsAssignableFrom(viewModelType), $"{viewModelType.Name} debe implementar IDisposable (H-06).");

    [Fact]
    public void MessengerViewModels_Dispose_UnregistersHandlers_AndIsIdempotent()
    {
        var cashDrawer = new CashDrawerViewModel(new Mock<ICashDrawerService>().Object, new Mock<IExchangeRateService>().Object);
        var pendingOrders = CreatePendingOrdersViewModel();
        var exchangeRate = new ExchangeRateViewModel(new Mock<IExchangeRateService>().Object);

        Assert.True(WeakReferenceMessenger.Default.IsRegistered<ShiftClosedMessage>(cashDrawer));
        Assert.True(WeakReferenceMessenger.Default.IsRegistered<OnHoldSalesRefreshMessage>(pendingOrders));
        Assert.True(WeakReferenceMessenger.Default.IsRegistered<TimeZoneChangedMessage>(exchangeRate));

        cashDrawer.Dispose();
        pendingOrders.Dispose();
        exchangeRate.Dispose();

        Assert.False(WeakReferenceMessenger.Default.IsRegistered<ShiftClosedMessage>(cashDrawer));
        Assert.False(WeakReferenceMessenger.Default.IsRegistered<OnHoldSalesRefreshMessage>(pendingOrders));
        Assert.False(WeakReferenceMessenger.Default.IsRegistered<TimeZoneChangedMessage>(exchangeRate));

        cashDrawer.Dispose();
        pendingOrders.Dispose();
        exchangeRate.Dispose();
    }

    [Fact]
    public void MainViewModel_Dispose_IsIdempotent_AndDisposesDisposableChildren()
    {
        var health = new Mock<IHealthPollingService>();
        var cashDrawer = new CashDrawerViewModel(new Mock<ICashDrawerService>().Object, new Mock<IExchangeRateService>().Object);
        var pendingOrders = CreatePendingOrdersViewModel();
        var exchangeRate = new ExchangeRateViewModel(new Mock<IExchangeRateService>().Object);

        var mainVm = new MainViewModel(
            null, null, null, null, null,
            pendingOrders, null, null, exchangeRate, cashDrawer,
            null, null, null,
            health.Object);

        mainVm.Dispose();
        mainVm.Dispose();

        health.Verify(h => h.StopPolling(), Times.Once);
        Assert.False(WeakReferenceMessenger.Default.IsRegistered<ShiftClosedMessage>(cashDrawer));
        Assert.False(WeakReferenceMessenger.Default.IsRegistered<OnHoldSalesRefreshMessage>(pendingOrders));
        Assert.False(WeakReferenceMessenger.Default.IsRegistered<TimeZoneChangedMessage>(exchangeRate));
    }

    [Fact]
    public async Task CustomerPickerViewModel_Dispose_CancelsPendingDebounce_AndClearsSearchCts()
    {
        var sales = new Mock<ISalesService>();
        var vm = new CustomerPickerViewModel(sales.Object);

        vm.SearchQuery = "ana";
        vm.Dispose();

        await Task.Delay(700);

        Assert.Empty(sales.Invocations);
        AssertNullSearchCts(vm);
        vm.Dispose();
    }

    [Fact]
    public async Task CustomerManagementViewModel_Dispose_CancelsPendingDebounce_AndClearsSearchCts()
    {
        var sales = new Mock<ISalesService>();
        var session = new UserSession();
        var vm = new CustomerManagementViewModel(sales.Object, session, new Mock<IDialogService>().Object);

        vm.SearchQuery = "ana";
        vm.Dispose();

        await Task.Delay(700);

        Assert.Empty(sales.Invocations);
        AssertNullSearchCts(vm);
        vm.Dispose();
    }

    private static PendingOrdersViewModel CreatePendingOrdersViewModel()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        return new PendingOrdersViewModel(
            sales.Object,
            rate.Object,
            new Mock<IPaymentService>().Object,
            new Mock<IDialogService>().Object);
    }

    private static void AssertNullSearchCts(object viewModel)
    {
        var field = viewModel.GetType().GetField("_searchCts", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.Null(field!.GetValue(viewModel));
    }
}

/// <summary>
/// 14B/S7: los handlers async del WeakReferenceMessenger no deben tumbar el hilo de UI cuando el
/// ViewModel ya fue descartado, y una falla inesperada en vuelo debe quedar registrada.
/// </summary>
public class Lote14BAsyncMessengerDisposalTests
{
    [Fact]
    public void AsyncMessengerHandlers_AfterDispose_DoNotEscape()
    {
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        var payments = new Mock<IPaymentService>();
        var dialog = new Mock<IDialogService>();

        var cart = new CartViewModel(sales.Object, rate.Object);
        var pos = new PosViewModel(sales.Object, new Mock<IProductService>().Object, payments.Object, rate.Object, cart);
        var pendingOrders = new PendingOrdersViewModel(sales.Object, rate.Object, payments.Object, dialog.Object);
        var pendingPickups = new PendingPickupsViewModel(sales.Object, dialog.Object);
        var receivables = new CreditReceivablesViewModel(sales.Object, payments.Object, dialog.Object);
        var inventory = new InventoryViewModel(new Mock<IProductService>().Object, rate.Object);

        pos.Dispose();
        pendingOrders.Dispose();
        pendingPickups.Dispose();
        receivables.Dispose();
        inventory.Dispose();

        var exception = Record.Exception(() =>
        {
            WeakReferenceMessenger.Default.Send(new PaymentMethodsChangedMessage());
            WeakReferenceMessenger.Default.Send(new OnHoldSalesRefreshMessage());
            WeakReferenceMessenger.Default.Send(new ExchangeRateChangedMessage(36.5m));
            WeakReferenceMessenger.Default.Send(new PendingPickupsRefreshMessage());
            WeakReferenceMessenger.Default.Send(new CreditReceivablesRefreshMessage());
            WeakReferenceMessenger.Default.Send(new CatalogUpdatedMessage());
        });

        Assert.Null(exception);
    }

    [Fact]
    public async Task AsyncMessengerHandler_UnexpectedFailureAfterDispose_IsLoggedAndDoesNotEscape()
    {
        string marker = $"lote14b-messenger-boom-{Guid.NewGuid():N}";
        var sales = new Mock<ISalesService>();
        var rate = new Mock<IExchangeRateService>();
        var dialog = new Mock<IDialogService>();

        var salesGate = new TaskCompletionSource<(IEnumerable<SaleDto> Items, int TotalCount)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        sales.Setup(s => s.GetPendingSalesPagedAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string?>()))
             .Returns(salesGate.Task);
        rate.Setup(r => r.GetCurrentRateAsync())
            .ReturnsAsync((36.5m, (DateTime?)null));
        // La carga atrapa el fallo y delega en el diálogo; si el diálogo ya no es usable, la
        // excepción escapa al handler async, que debe registrarla en lugar de tumbar el proceso.
        dialog.Setup(d => d.ShowError(It.IsAny<string>(), It.IsAny<string>()))
              .Throws(new InvalidOperationException(marker));

        var vm = new PendingOrdersViewModel(sales.Object, rate.Object, new Mock<IPaymentService>().Object, dialog.Object);

        // El handler queda en vuelo esperando la carga; se descarta el VM y luego falla la carga.
        WeakReferenceMessenger.Default.Send(new OnHoldSalesRefreshMessage());
        vm.Dispose();
        salesGate.SetException(new InvalidOperationException("pedidos caídos"));

        var log = ReadResilienceLogUntil(marker);
        Assert.Contains(marker, log);
        Assert.Contains(nameof(PendingOrdersViewModel), log);
    }

    private static string ReadResilienceLogUntil(params string[] markers)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        string content = string.Empty;

        while (true)
        {
            try
            {
                if (File.Exists(Core.Logging.ClientStateLogger.ResilienceLogPath))
                {
                    using var stream = new FileStream(
                        Core.Logging.ClientStateLogger.ResilienceLogPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite);
                    using var reader = new StreamReader(stream);
                    content = reader.ReadToEnd();
                }
            }
            catch (IOException)
            {
                content = string.Empty;
            }

            if (markers.All(m => content.Contains(m, StringComparison.Ordinal)) || DateTime.UtcNow >= deadline)
            {
                return content;
            }

            Thread.Sleep(100);
        }
    }
}
