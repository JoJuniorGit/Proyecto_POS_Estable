using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class ServerConnectionViewModelTests
{
    private readonly Mock<IConnectionManager> _mockConnectionManager = new();
    private readonly Mock<ISubnetScannerService> _mockScannerService = new();

    public ServerConnectionViewModelTests()
    {
        _mockConnectionManager.SetupGet(c => c.CurrentServerAddress)
            .Returns("https://localhost:5001/");
    }

    [Fact]
    public void Constructor_WhenConnectionManagerNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ServerConnectionViewModel(null!, _mockScannerService.Object));
    }

    [Fact]
    public void Constructor_WhenScannerServiceNull_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ServerConnectionViewModel(_mockConnectionManager.Object, null!));
    }

    [Fact]
    public void Constructor_WhenCurrentAddressIsLocalhost_InitializesLocalModeTrue()
    {
        _mockConnectionManager.SetupGet(c => c.CurrentServerAddress)
            .Returns("https://localhost:5001/");

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);

        Assert.True(vm.IsLocalServerMode);
        Assert.False(vm.IsRemoteServerMode);
        Assert.Equal("https://localhost:5001/", vm.ServerAddress);
    }

    [Fact]
    public void Constructor_WhenCurrentAddressIsRemote_InitializesRemoteModeTrue()
    {
        _mockConnectionManager.SetupGet(c => c.CurrentServerAddress)
            .Returns("https://192.168.1.150:5001/");

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);

        Assert.False(vm.IsLocalServerMode);
        Assert.True(vm.IsRemoteServerMode);
        Assert.Equal("https://192.168.1.150:5001/", vm.ServerAddress);
    }

    [Fact]
    public void OnIsLocalServerModeChanged_WhenSetToTrue_SetsLocalhostAddress()
    {
        _mockConnectionManager.SetupGet(c => c.CurrentServerAddress)
            .Returns("https://192.168.1.150:5001/");

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.IsLocalServerMode = true;

        Assert.Equal("https://localhost:5001/", vm.ServerAddress);
        Assert.False(vm.IsRemoteServerMode);
    }

    [Fact]
    public async Task ScanNetworkAsync_WhenSingleServerFound_SetsSingularStatusMessage()
    {
        var singleServer = new DiscoveredServer
        {
            IpAddress = "192.168.1.50",
            MachineName = "CAJA-01",
            BaseUrl = "https://192.168.1.50:5001/",
            ResponseTimeMs = 8,
            IsHealthy = true
        };

        _mockScannerService.Setup(s => s.ScanSubnetAsync(
                It.IsAny<IProgress<int>>(),
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DiscoveredServer> { singleServer });

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);

        await vm.ScanNetworkCommand.ExecuteAsync(null);

        Assert.Single(vm.DiscoveredServers);
        Assert.Equal("Se encontró 1 servidor POS en la red.", vm.StatusMessage);
        Assert.Equal(singleServer, vm.SelectedServer);
        Assert.Equal(singleServer.BaseUrl, vm.ServerAddress);
    }

    [Fact]
    public async Task ScanNetworkAsync_WhenMultipleServersFound_SetsPluralStatusMessage()
    {
        var server1 = new DiscoveredServer
        {
            IpAddress = "192.168.1.50",
            MachineName = "CAJA-01",
            BaseUrl = "https://192.168.1.50:5001/",
            ResponseTimeMs = 5,
            IsHealthy = true
        };
        var server2 = new DiscoveredServer
        {
            IpAddress = "192.168.1.60",
            MachineName = "CAJA-02",
            BaseUrl = "https://192.168.1.60:5001/",
            ResponseTimeMs = 12,
            IsHealthy = true
        };

        _mockScannerService.Setup(s => s.ScanSubnetAsync(
                It.IsAny<IProgress<int>>(),
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DiscoveredServer> { server1, server2 });

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);

        await vm.ScanNetworkCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.DiscoveredServers.Count);
        Assert.Equal("Se encontraron 2 servidores POS en la red.", vm.StatusMessage);
        Assert.Equal(server1, vm.SelectedServer);
    }

    [Fact]
    public async Task ScanNetworkAsync_WhenNoServersFound_SetsNoServersDetectedStatusMessage()
    {
        _mockScannerService.Setup(s => s.ScanSubnetAsync(
                It.IsAny<IProgress<int>>(),
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DiscoveredServer>());

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);

        await vm.ScanNetworkCommand.ExecuteAsync(null);

        Assert.Empty(vm.DiscoveredServers);
        Assert.Equal("No se detectaron servidores POS activos en la subred local.", vm.StatusMessage);
    }

    [Fact]
    public async Task TestConnectionAsync_WhenConnectionManagerSucceeds_SetsSuccessAndStatus()
    {
        _mockConnectionManager.SetupGet(c => c.CurrentMachineName).Returns("CAJA-SERVER");
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                "https://192.168.1.100:5001/", false, null))
            .ReturnsAsync(true);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = "http://192.168.1.100:5000/";

        await vm.TestConnectionCommand.ExecuteAsync(null);

        Assert.True(vm.TestSuccess);
        Assert.Contains("Conexión exitosa", vm.TestResultMessage);
        Assert.Contains("Conexión exitosa", vm.StatusMessage);
        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", false, null), Times.Once);
    }

    [Fact]
    public async Task TestConnectionAsync_WhenHttpsAddressWithoutExplicitPort_UsesHttpsPort5001()
    {
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                "https://192.168.1.100:5001/", false, null))
            .ReturnsAsync(true);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = "https://192.168.1.100/";

        await vm.TestConnectionCommand.ExecuteAsync(null);

        Assert.True(vm.TestSuccess);
        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", false, null), Times.Once);
    }

    [Fact]
    public async Task TestThenSave_WithPairingUrl_PassesExpectedThumbprintToBothConnectionManagerCalls()
    {
        const string thumbprint = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = $"https://192.168.1.100:5001/?paired=true&pair=TOKEN&thumbprint={thumbprint}";

        await vm.TestConnectionCommand.ExecuteAsync(null);
        await vm.SaveAndConnectCommand.ExecuteAsync(null);

        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", false, thumbprint), Times.Once);
        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", true, thumbprint), Times.Once);
    }

    [Fact]
    public async Task Save_WithPairingUrl_PassesExpectedThumbprint()
    {
        const string thumbprint = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = $"https://192.168.1.100:5001/?paired=true&pair=TOKEN&thumbprint={thumbprint}";

        await vm.SaveAndConnectCommand.ExecuteAsync(null);

        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", true, thumbprint), Times.Once);
    }

    [Fact]
    public async Task TestAndSave_WithMalformedEscape_ReportsFailureWithoutCallingConnectionManager()
    {
        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = "https://192.168.1.100:5001/?paired=true&pair=TOKEN&thumbprint=%ZZ";

        await vm.TestConnectionCommand.ExecuteAsync(null);

        Assert.False(vm.TestSuccess);
        Assert.Contains("emparejamiento", vm.ErrorMessage);

        await vm.SaveAndConnectCommand.ExecuteAsync(null);

        Assert.Contains("emparejamiento", vm.ErrorMessage);
        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public void OnServerAddressChanged_WhenAddressChanged_ResetsTestResult()
    {
        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.TestResultMessage = "Conexión exitosa";
        vm.TestSuccess = true;

        vm.ServerAddress = "http://192.168.1.200:5000/";

        Assert.Empty(vm.TestResultMessage);
        Assert.Null(vm.TestSuccess);
    }

    [Fact]
    public async Task ScanNetworkAsync_WhenServersFound_SetsHasDiscoveredServersTrue()
    {
        var server = new DiscoveredServer
        {
            IpAddress = "192.168.1.50",
            MachineName = "CAJA-01",
            BaseUrl = "https://192.168.1.50:5001/",
            ResponseTimeMs = 8,
            IsHealthy = true
        };

        _mockScannerService.Setup(s => s.ScanSubnetAsync(
                It.IsAny<IProgress<int>>(),
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DiscoveredServer> { server });

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        Assert.False(vm.HasDiscoveredServers);

        await vm.ScanNetworkCommand.ExecuteAsync(null);

        Assert.True(vm.HasDiscoveredServers);
    }

    [Fact]
    public async Task OnServerAddressChanged_WhenHostChanges_ClearsPendingThumbprint()
    {
        const string thumbprint = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = $"https://192.168.1.100:5001/?paired=true&pair=TOKEN&thumbprint={thumbprint}";

        await vm.TestConnectionCommand.ExecuteAsync(null);
        vm.ServerAddress = "https://192.168.1.200:5001/";
        await vm.SaveAndConnectCommand.ExecuteAsync(null);

        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.200:5001/", true, null), Times.Once);
    }

    [Fact]
    public async Task SaveAndConnectAsync_WhenSuccessful_ClearsPendingThumbprint()
    {
        const string thumbprint = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = $"https://192.168.1.100:5001/?paired=true&pair=TOKEN&thumbprint={thumbprint}";

        await vm.TestConnectionCommand.ExecuteAsync(null);
        await vm.SaveAndConnectCommand.ExecuteAsync(null);

        // Tras guardar con éxito, un nuevo test sin parámetro thumbprint no debe reutilizar el pendiente.
        await vm.TestConnectionCommand.ExecuteAsync(null);

        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", false, thumbprint), Times.Once);
        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", false, null), Times.Once);
    }

    [Fact]
    public async Task TestAndSave_WithInvalidNonHexThumbprint_ForwardsNonNullSentinelInsteadOfFallingBackToNull()
    {
        _mockConnectionManager.Setup(c => c.TestAndSetServerAddressAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(false);

        using var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);
        vm.ServerAddress = "https://192.168.1.100:5001/?paired=true&pair=TOKEN&thumbprint=INVALID_NOT_64_HEX";

        await vm.TestConnectionCommand.ExecuteAsync(null);

        _mockConnectionManager.Verify(c => c.TestAndSetServerAddressAsync(
            "https://192.168.1.100:5001/", false, "INVALID_NOT_64_HEX"), Times.Once);
    }

    [Fact]
    public void Dispose_WhenCalledMultipleTimes_ExecutesWithoutException()
    {
        var vm = new ServerConnectionViewModel(_mockConnectionManager.Object, _mockScannerService.Object);

        vm.Dispose();
        var ex = Record.Exception(() => vm.Dispose());
        Assert.Null(ex);
    }
}
