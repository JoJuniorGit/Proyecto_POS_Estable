using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.Sync;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Sync;

public class DesktopOfflinePresentationTests
{
    private const string Sku = "SKU-1";

    [Fact]
    public async Task ViewModel_ConnectionStatus_DoesNotBlockUiThread()
    {
        var coordinator = new FakeCoordinator();
        var dispatcher = new QueueDispatcher();
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Tester", Role = Core.Entities.UserRole.Admin });

        using var viewModel = new SyncStatusViewModel(coordinator, dispatcher, session);
        dispatcher.Drain();
        Assert.Equal(SyncRunState.Idle, viewModel.State);
        Assert.True(viewModel.IsVisible);

        var offline = new SyncStatusSnapshot(
            SyncRunState.Offline,
            IsLinked: true,
            PendingChanges: 0,
            LastSyncedAtUtc: DateTime.UtcNow.AddMinutes(-5),
            LastError: "Hub apagado",
            HasSnapshot: true,
            DeviceName: "Caja secundaria");

        // Si el VM usara Invoke (sincrónico), el fake lanzaría y el test fallaría. BeginInvoke
        // solo encola: el handler del evento nunca bloquea al coordinador ni al hilo de UI.
        await Task.Run(() => coordinator.Raise(offline));

        Assert.Single(dispatcher.Actions);
        Assert.Equal(SyncRunState.Idle, viewModel.State); // aún no se aplicó en "UI"

        dispatcher.Drain();

        Assert.Equal(SyncRunState.Offline, viewModel.State);
        Assert.Equal("Offline", viewModel.StateLabel);
        Assert.Equal("offline", viewModel.StateKey);
        Assert.Contains("Hub apagado", viewModel.Detail);
    }

    [Fact]
    public async Task SyncStatusViewModel_ShowsQuarantine_WithoutBlocking()
    {
        var coordinator = new FakeCoordinator();
        var dispatcher = new QueueDispatcher();
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Tester", Role = Core.Entities.UserRole.Admin });

        using var viewModel = new SyncStatusViewModel(coordinator, dispatcher, session);
        dispatcher.Drain();

        var synced = new SyncStatusSnapshot(
            SyncRunState.Synced,
            IsLinked: true,
            PendingChanges: 0,
            LastSyncedAtUtc: DateTime.UtcNow,
            LastError: null,
            HasSnapshot: true,
            DeviceName: "Caja secundaria",
            QuarantinedChanges: 2);

        await Task.Run(() => coordinator.Raise(synced));
        dispatcher.Drain();

        Assert.Equal(2, viewModel.QuarantinedCount);
        Assert.Equal("Cuarentena: 2", viewModel.StateLabel);
        Assert.Contains("cuarentena", viewModel.Detail);
    }

    [Fact]
    public async Task OnlineMode_ExistingFlows_Unchanged()
    {
        await using var scope = await LocalStoreSnapshotScope.CreateAsync();

        var onlineInner = new Mock<IProductService>();
        onlineInner
            .Setup(service => service.GetQuickInfoAsync(Sku))
            .ReturnsAsync(new ProductQuickInfoDto { Id = 1, SKU = Sku, Name = "Online", PriceRetailUSD = 10m });

        var online = new LocalFirstProductService(onlineInner.Object, scope.Store);
        var onlineResult = await online.GetQuickInfoAsync(Sku);

        Assert.NotNull(onlineResult);
        Assert.Equal("Online", onlineResult!.Name);
        onlineInner.Verify(service => service.GetQuickInfoAsync(Sku), Times.Once);

        // Un 500 del hub no es "hub inalcanzable": no se oculta con el catálogo local.
        var failingInner = new Mock<IProductService>();
        failingInner
            .Setup(service => service.GetQuickInfoAsync(Sku))
            .ThrowsAsync(new HttpRequestException("boom", null, HttpStatusCode.InternalServerError));
        var failing = new LocalFirstProductService(failingInner.Object, scope.Store);

        await Assert.ThrowsAsync<HttpRequestException>(() => failing.GetQuickInfoAsync(Sku));

        // Una falla de transporte sí cae al snapshot local.
        var offlineInner = new Mock<IProductService>();
        offlineInner
            .Setup(service => service.GetQuickInfoAsync(Sku))
            .ThrowsAsync(new HttpRequestException("connection refused"));
        var offline = new LocalFirstProductService(offlineInner.Object, scope.Store);
        var offlineResult = await offline.GetQuickInfoAsync(Sku);

        Assert.NotNull(offlineResult);
        Assert.Equal("Local", offlineResult!.Name);
    }

    [Fact]
    public async Task UserService_CheckSessionStatus_PreservesCachedSession_OnTransportFailure_ButNotOn401()
    {
        var unauthorized = CreateUserService(new FixedResponseHandler(HttpStatusCode.Unauthorized));
        Assert.False(await unauthorized.CheckSessionStatusAsync());

        var ok = CreateUserService(new FixedResponseHandler(HttpStatusCode.OK));
        Assert.True(await ok.CheckSessionStatusAsync());

        var unreachable = CreateUserService(new ThrowingHandler(new HttpRequestException("connection refused")));
        Assert.True(await unreachable.CheckSessionStatusAsync());

        var serverError = CreateUserService(new FixedResponseHandler(HttpStatusCode.InternalServerError));
        Assert.False(await serverError.CheckSessionStatusAsync());
    }

    private static UserService CreateUserService(HttpMessageHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://localhost:5001/") });

    private sealed class FixedResponseHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;

        public FixedResponseHandler(HttpStatusCode statusCode) => _statusCode = statusCode;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(_statusCode));
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw _exception;
    }

    private sealed class FakeCoordinator : ISyncCoordinator
    {
        public SyncStatusSnapshot Status { get; private set; } = new(
            SyncRunState.Idle,
            IsLinked: true,
            PendingChanges: 0,
            LastSyncedAtUtc: null,
            LastError: null,
            HasSnapshot: true,
            DeviceName: "Caja secundaria");

        public event EventHandler<SyncStatusSnapshot>? StatusChanged;

        public void Raise(SyncStatusSnapshot status)
        {
            Status = status;
            StatusChanged?.Invoke(this, status);
        }

        public Task RequestSyncAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SyncOnceAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class QueueDispatcher : IDispatcherInvoker
    {
        public Queue<Action> Actions { get; } = new();

        public bool CheckAccess() => false;

        public void Invoke(Action action)
            => throw new InvalidOperationException("El estado de sync no debe usar Invoke sincrónico desde el coordinador.");

        public void BeginInvoke(Action action) => Actions.Enqueue(action);

        public Task InvokeAsync(Action action)
            => throw new InvalidOperationException("El estado de sync no debe esperar al hilo de UI.");

        public void Drain()
        {
            while (Actions.Count > 0)
            {
                Actions.Dequeue()();
            }
        }
    }

    private sealed class LocalStoreSnapshotScope : IAsyncDisposable
    {
        private LocalStoreSnapshotScope(string directory, SqliteLocalStore store)
        {
            Directory = directory;
            Store = store;
        }

        public string Directory { get; }

        public SqliteLocalStore Store { get; }

        public static async Task<LocalStoreSnapshotScope> CreateAsync()
        {
            var directory = Path.Combine(Path.GetTempPath(), "cc-pos-presentation-tests", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));

            var product = new SyncSnapshotProductDto
            {
                SyncId = Guid.CreateVersion7(),
                SKU = Sku,
                Name = "Local",
                IsActive = true,
                UnitOfMeasure = "Und",
                PriceUsd = 8m,
                PriceRetailUsd = 8m,
                PriceWholesaleUsd = 8m
            };
            var checksum = Core.Common.SyncSnapshotChecksum.Compute(new[] { product }, Array.Empty<SyncSnapshotCategoryDto>());

            await store.ApplySnapshotAsync(new LocalSnapshotData(
                new[] { product },
                Array.Empty<SyncSnapshotCategoryDto>(),
                new Dictionary<string, string>(StringComparer.Ordinal),
                null,
                7,
                "7",
                checksum));

            return new LocalStoreSnapshotScope(directory, store);
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch
            {
            }

            return ValueTask.CompletedTask;
        }
    }
}
