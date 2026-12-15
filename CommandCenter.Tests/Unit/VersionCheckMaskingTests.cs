using System.Security.Claims;
using Backend.API.Controllers;
using Backend.API.DTOs;
using Core.Common;
using Core.Configuration;
using Desktop.Client.ViewModels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class VersionCheckMaskingTests
{
    private static readonly SystemSettingsOptions SampleSettings = new()
    {
        ServerVersion = "1.4.2",
        MinimumClientVersion = "1.2.0",
        UpdateServerUrl = "https://updates.example.com/pos/release"
    };

    [Fact]
    public void CheckVersion_MissingPlatformHeader_MasksDetailsAndReturnsCompatible()
    {
        var controller = CreateController(isAuthenticated: false);

        var result = Assert.IsType<OkObjectResult>(controller.CheckVersion(clientPlatform: null, clientVersion: "0.9.0"));
        var dto = Assert.IsType<VersionCheckResponseDto>(result.Value);

        Assert.Equal("*", dto.ServerVersion);
        Assert.Equal("*", dto.MinimumClientVersion);
        Assert.Null(dto.UpdateServerUrl);
        Assert.Equal("0.9.0", dto.ClientVersionReceived);
        Assert.True(dto.IsClientCompatible);
    }

    [Fact]
    public void CheckVersion_UnauthenticatedCompatibleClient_MasksDetailsAndMarksCompatible()
    {
        var controller = CreateController(isAuthenticated: false);

        var result = Assert.IsType<OkObjectResult>(controller.CheckVersion("Desktop", "1.2.0"));
        var dto = Assert.IsType<VersionCheckResponseDto>(result.Value);

        Assert.Equal("*", dto.ServerVersion);
        Assert.Equal("*", dto.MinimumClientVersion);
        Assert.Null(dto.UpdateServerUrl);
        Assert.Equal("1.2.0", dto.ClientVersionReceived);
        Assert.True(dto.IsClientCompatible);
    }

    [Fact]
    public void CheckVersion_UnauthenticatedIncompatibleClient_MasksDetailsAndMarksIncompatible()
    {
        var controller = CreateController(isAuthenticated: false);

        var result = Assert.IsType<OkObjectResult>(controller.CheckVersion("Desktop", "1.0.0"));
        var dto = Assert.IsType<VersionCheckResponseDto>(result.Value);

        Assert.Equal("*", dto.ServerVersion);
        Assert.Equal("*", dto.MinimumClientVersion);
        Assert.Null(dto.UpdateServerUrl);
        Assert.Equal("1.0.0", dto.ClientVersionReceived);
        Assert.False(dto.IsClientCompatible);
    }

    [Fact]
    public void CheckVersion_AuthenticatedClient_ReturnsExactVersionsAndUpdateUrl()
    {
        var controller = CreateController(isAuthenticated: true);

        var result = Assert.IsType<OkObjectResult>(controller.CheckVersion("Desktop", "1.0.0"));
        var dto = Assert.IsType<VersionCheckResponseDto>(result.Value);

        Assert.Equal("1.4.2", dto.ServerVersion);
        Assert.Equal("1.2.0", dto.MinimumClientVersion);
        Assert.Equal("https://updates.example.com/pos/release", dto.UpdateServerUrl);
        Assert.Equal("1.0.0", dto.ClientVersionReceived);
        Assert.False(dto.IsClientCompatible);
    }

    [Theory]
    [InlineData("*", null)]
    [InlineData("*", "")]
    [InlineData("   ", null)]
    public void VersionLockoutViewModel_MaskedMinimumAndMissingUrl_HidesWildcardAndDisablesDirectDownload(
        string maskedMinimum,
        string? updateUrl)
    {
        var vm = new VersionLockoutViewModel("1.0.0", maskedMinimum, updateUrl);

        Assert.Equal("Última versión disponible", vm.MinimumClientVersion);
        Assert.DoesNotContain("*", vm.MinimumClientVersion, StringComparison.Ordinal);
        Assert.DoesNotContain("*", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("1.0.0", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("administrador", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("instalador", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.HasUpdateUrl);
        Assert.False(vm.StartUpdateCommand.CanExecute(null));
        Assert.Equal(string.Empty, vm.UpdateServerUrl);
    }

    [Fact]
    public void VersionLockoutViewModel_ExplicitMinimumWithNullUrl_PreservesVersionAndDisablesDownload()
    {
        var vm = new VersionLockoutViewModel("1.0.0", "1.2.0", null);

        Assert.Equal("1.2.0", vm.MinimumClientVersion);
        Assert.Contains("1.0.0", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("1.2.0", vm.StatusMessage, StringComparison.Ordinal);
        Assert.Contains("administrador", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(vm.HasUpdateUrl);
        Assert.False(vm.StartUpdateCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("1.2.3-rc.1", "1.2.3-rc.1", true)]
    [InlineData("1.2.3-rc.1", "1.2.2", true)]
    [InlineData("1.2.3-rc.1", "1.2.3", false)]
    [InlineData("1.2.3.0", "1.2.3", true)]
    [InlineData("not-a-version", "1.2.3", false)]
    public void CheckVersion_SemVerAndLegacyClientVersions_EvaluatesCompatibilityCorrectly(
        string clientVersion,
        string minimumClientVersion,
        bool expectedCompatible)
    {
        var controller = CreateController(
            isAuthenticated: false,
            new SystemSettingsOptions
            {
                ServerVersion = SampleSettings.ServerVersion,
                MinimumClientVersion = minimumClientVersion,
                UpdateServerUrl = SampleSettings.UpdateServerUrl
            });

        var result = Assert.IsType<OkObjectResult>(controller.CheckVersion("Desktop", clientVersion));
        var dto = Assert.IsType<VersionCheckResponseDto>(result.Value);

        Assert.Equal(expectedCompatible, dto.IsClientCompatible);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("AUTO")]
    public void CheckVersion_AuthenticatedClientWithAutoOrBlankServerVersion_ResolvesFromAssemblyVersion(
        string configuredServerVersion)
    {
        var controller = CreateController(
            isAuthenticated: true,
            new SystemSettingsOptions
            {
                ServerVersion = configuredServerVersion,
                MinimumClientVersion = "1.0.0",
                UpdateServerUrl = SampleSettings.UpdateServerUrl
            });

        var result = Assert.IsType<OkObjectResult>(controller.CheckVersion("Desktop", "1.0.0"));
        var dto = Assert.IsType<VersionCheckResponseDto>(result.Value);

        Assert.Equal(AppVersionHelper.CurrentVersion, dto.ServerVersion);
    }

    private static VersionCheckController CreateController(
        bool isAuthenticated,
        SystemSettingsOptions? settings = null)
    {
        var controller = new VersionCheckController(new MockOptionsMonitor<SystemSettingsOptions>(settings ?? SampleSettings));
        var httpContext = new DefaultHttpContext();
        if (isAuthenticated)
        {
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "1") },
                "TestAuth"));
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }
}
