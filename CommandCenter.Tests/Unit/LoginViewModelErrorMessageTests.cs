using System;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class LoginViewModelErrorMessageTests
{
    private static LoginViewModel CreateViewModel(Exception exceptionToThrow)
    {
        var userService = new Mock<IUserService>();
        userService.Setup(u => u.LoginAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ThrowsAsync(exceptionToThrow);

        return new LoginViewModel(
            userService.Object,
            new Mock<IDialogService>().Object,
            new UserSession())
        {
            Cedula = "admin",
            Password = "clave"
        };
    }

    [Fact]
    public async Task LoginAsync_WhenServiceFailsWithEmptyMessage_ShowsReadableErrorMessage()
    {
        var viewModel = CreateViewModel(new InvalidOperationException(string.Empty));

        await viewModel.LoginCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.Contains("iniciar sesión", viewModel.ErrorMessage);
    }

    [Fact]
    public async Task LoginAsync_WhenServiceFailsWithSpecificMessage_PreservesIt()
    {
        var viewModel = CreateViewModel(new InvalidOperationException("Servidor no disponible."));

        await viewModel.LoginCommand.ExecuteAsync(null);

        Assert.Equal("Servidor no disponible.", viewModel.ErrorMessage);
    }

    [Fact]
    public async Task LoginAsync_WhenConnectionTimesOut_ShowsReadableConnectionMessage()
    {
        var viewModel = CreateViewModel(new TaskCanceledException(string.Empty));

        await viewModel.LoginCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.Contains("tiempo de espera", viewModel.ErrorMessage);
    }
}
