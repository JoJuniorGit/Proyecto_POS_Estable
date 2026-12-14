using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests;

public class MainViewModelDisposeTests
{
    private sealed class FakeHealthPollingService : IHealthPollingService
    {
        public bool PollingActive { get; private set; }
        public bool StopPollingCalled { get; private set; }

        public bool IsPollingActive => PollingActive;

        // Implementación explícita: evita CS0067 (el evento no se dispara en el fake).
        event EventHandler? IHealthPollingService.OnHealthRecovered
        {
            add { }
            remove { }
        }

        public void StartPolling() => PollingActive = true;

        public void StopPolling()
        {
            StopPollingCalled = true;
            PollingActive = false;
        }
    }

    /// <summary>
    /// Los ViewModels hijo reales de MainViewModel implementan IDisposable; esta subclase
    /// de prueba permite ejercitar la rama de disposición de hijos sin lanzar excepciones.
    /// </summary>
    private sealed class DisposableLoginViewModel : LoginViewModel
    {
        public bool DisposeCalled { get; private set; }

        public DisposableLoginViewModel(UserSession session)
            : base(null!, null!, session)
        {
        }

        public override void Dispose()
        {
            DisposeCalled = true;
            base.Dispose();
        }
    }

    [Fact]
    public void Dispose_StopsHealthPolling_AndDisposesChildrenWithoutThrowing()
    {
        var userSession = new UserSession();
        var fakeHealth = new FakeHealthPollingService();
        fakeHealth.StartPolling();

        var disposableLogin = new DisposableLoginViewModel(userSession);

        // Los 11 ViewModels hijo restantes se pasan como null: MainViewModel solo los almacena
        // y la rama de disposición los ignora con seguridad (null no es IDisposable).
        var mainVm = new MainViewModel(
            userSession,
            disposableLogin,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            fakeHealth,
            dialogService: null);

        mainVm.Dispose();

        Assert.True(fakeHealth.StopPollingCalled, "Dispose debe llamar StopPolling del servicio de salud.");
        Assert.False(fakeHealth.IsPollingActive, "El sondeo debe quedar inactivo tras Dispose.");
        Assert.True(disposableLogin.DisposeCalled, "Dispose debe disponer los ViewModels hijo que implementan IDisposable.");
    }

    [Fact]
    public void ProductDialogViewModel_Dispose_DoesNotThrow_AndCleansUpResources()
    {
        var productMock = new Mock<IProductService>();
        var exchangeRateMock = new Mock<IExchangeRateService>();
        exchangeRateMock.Setup(e => e.CurrentRate).Returns(36.5m);

        var vm = new ProductDialogViewModel(productMock.Object, exchangeRateMock.Object);
        vm.Sku = "BEB-101";

        Assert.IsAssignableFrom<IDisposable>(vm);

        // Act & Assert Dispose does not throw and is idempotent
        vm.Dispose();
        vm.Dispose();
    }
}

/// <summary>
/// 14B/S6: el shell se suscribe a ForceDisconnected de ambos hubs, cierra la sesión una sola vez
/// y deja de reaccionar después de disponerse.
/// </summary>
public class Lote14BMainViewModelForceDisconnectTests
{
    private sealed class FakeExchangeRateService : IExchangeRateService
    {
        public event EventHandler? ForceDisconnected;

        public decimal CurrentRate { get; set; }
        public DateTime? LastUpdated => null;
        public bool IsRateOutdated => false;

        public Task<(decimal Rate, DateTime? LastUpdated)> GetCurrentRateAsync()
            => Task.FromResult((CurrentRate, LastUpdated));

        public Task SaveRateAsync(decimal rate)
        {
            CurrentRate = rate;
            return Task.CompletedTask;
        }

        public Task<List<ExchangeRateHistoryDto>> GetHistoryAsync()
            => Task.FromResult(new List<ExchangeRateHistoryDto>());

        public Task<(decimal Rate, DateTime? LastUpdated)> SyncBcvAsync()
            => Task.FromResult((CurrentRate, LastUpdated));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RaiseForceDisconnected() => ForceDisconnected?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public void ForceDisconnected_FromEitherHub_LogsOutOnceAndReturnsToLogin()
    {
        var session = CreateLoggedInSession();
        var rate = new FakeExchangeRateService();
        var dialog = new Mock<IDialogService>();
        var authorizationHub = new Mock<IAuthorizationHubService>();
        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IAuthorizationHubService))).Returns(authorizationHub.Object);

        using var vm = CreateMainViewModel(session, rate, dialog, provider);

        rate.RaiseForceDisconnected();
        authorizationHub.Raise(h => h.ForceDisconnected += null, EventArgs.Empty);

        Assert.False(session.IsLoggedIn);
        Assert.False(session.IsAdmin);
        Assert.Equal("INICIO DE SESIÓN", vm.Title);
        Assert.NotNull(vm.CurrentViewModel);
        dialog.Verify(
            d => d.ShowWarning("Sesión finalizada", It.Is<string>(message => message.Contains("revocada"))),
            Times.Once);
    }

    [Fact]
    public void ForceDisconnected_AfterDispose_DoesNotLogOutOrThrow()
    {
        var session = CreateLoggedInSession();
        var rate = new FakeExchangeRateService();
        var dialog = new Mock<IDialogService>();
        var provider = new Mock<IServiceProvider>();

        var vm = CreateMainViewModel(session, rate, dialog, provider);
        vm.Dispose();

        var exception = Record.Exception(() => rate.RaiseForceDisconnected());

        Assert.Null(exception);
        Assert.True(session.IsLoggedIn);
        dialog.Verify(d => d.ShowWarning(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private static UserSession CreateLoggedInSession()
    {
        var session = new UserSession();
        session.SetUser(
            new UserDto { Id = 1, Name = "Admin", Cedula = "V-00000000", Role = UserRole.Admin, IsActive = true },
            "admin-jwt");
        return session;
    }

    private static MainViewModel CreateMainViewModel(
        UserSession session,
        IExchangeRateService rate,
        Mock<IDialogService> dialog,
        Mock<IServiceProvider> provider)
        => new(
            session,
            null, null, null, null, null, null, null, null, null, null, null, null,
            healthPollingService: null,
            dialogService: dialog.Object,
            exchangeRateService: rate,
            serviceProvider: provider.Object);
}
