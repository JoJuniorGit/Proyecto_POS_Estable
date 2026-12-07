using System.Threading.Tasks;
using CommandCenter.Tests.TestHelpers;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// WPF Settings permissions and validation for the cash advance commission card. Admin can save;
/// Manager can read but never writes; out-of-range values never reach the API.
/// </summary>
[Xunit.Collection(CommandCenter.Tests.CurrencyDisplayStateCollection.Name)]
public sealed class SettingsCashAdvanceCommissionViewModelTests
{
    private readonly Mock<IPaymentService> _paymentService = new();
    private readonly Mock<ISettingsService> _settingsService = new();
    private readonly Mock<IDialogService> _dialogService = new();

    private SettingsViewModel CreateViewModel(UserRole role)
    {
        var session = new UserSession
        {
            CurrentUser = new UserDto { Id = 1, Name = "Usuario Test", Role = role }
        };

        return new SettingsViewModel(
            _paymentService.Object,
            _settingsService.Object,
            session,
            _dialogService.Object);
    }

    [Fact]
    public async Task Load_MapsBothChannelsAndEnablesAdminEditing()
    {
        _settingsService
            .Setup(service => service.GetCashAdvanceCommissionAsync())
            .ReturnsAsync(new CashAdvanceCommissionSettingsDto
            {
                TransferCommissionPct = 7m,
                CashCommissionPct = 5m
            });
        using var vm = CreateViewModel(UserRole.Admin);

        await vm.LoadCashAdvanceCommissionAsync();

        Assert.Equal("7", vm.TransferCommissionText);
        Assert.Equal("5", vm.CashCommissionText);
        Assert.True(vm.CanEditCashAdvanceCommission);
        Assert.False(vm.HasCashAdvanceCommissionStatus);
    }

    [Fact]
    public async Task Load_DecimalCommission_UsesTheActiveNumericFormat()
    {
        var previous = CurrencyDisplay.Current;
        try
        {
            _settingsService
                .Setup(service => service.GetCashAdvanceCommissionAsync())
                .ReturnsAsync(new CashAdvanceCommissionSettingsDto
                {
                    TransferCommissionPct = 7.5m,
                    CashCommissionPct = 5.25m
                });
            using var vm = CreateViewModel(UserRole.Admin);

            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            await vm.LoadCashAdvanceCommissionAsync();

            Assert.Equal("7,5", vm.TransferCommissionText);
            Assert.Equal("5,25", vm.CashCommissionText);

            CurrencyDisplay.Current = MoneyDisplayFormat.International;
            await vm.LoadCashAdvanceCommissionAsync();

            Assert.Equal("7.5", vm.TransferCommissionText);
            Assert.Equal("5.25", vm.CashCommissionText);
        }
        finally
        {
            CurrencyDisplay.Current = previous;
        }
    }

    [Fact]
    public async Task Load_UnconfiguredChannels_ShowsWarning()
    {
        _settingsService
            .Setup(service => service.GetCashAdvanceCommissionAsync())
            .ReturnsAsync(new CashAdvanceCommissionSettingsDto());
        using var vm = CreateViewModel(UserRole.Admin);

        await vm.LoadCashAdvanceCommissionAsync();

        Assert.True(vm.HasCashAdvanceCommissionStatus);
        Assert.Contains("no configuradas", vm.CashAdvanceCommissionStatus, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Save_AsAdmin_SendsBothPercentages()
    {
        _settingsService
            .Setup(service => service.SetCashAdvanceCommissionAsync(It.IsAny<CashAdvanceCommissionSettingsDto>()))
            .Returns(Task.CompletedTask);
        using var vm = CreateViewModel(UserRole.Admin);
        vm.TransferCommissionText = "7";
        vm.CashCommissionText = "5";

        await vm.SaveCashAdvanceCommissionCommand.ExecuteAsync(null);

        _settingsService.Verify(
            service => service.SetCashAdvanceCommissionAsync(
                It.Is<CashAdvanceCommissionSettingsDto>(settings =>
                    settings.TransferCommissionPct == 7m &&
                    settings.CashCommissionPct == 5m)),
            Times.Once);
        Assert.True(vm.IsCashAdvanceCommissionSaved);
        Assert.False(vm.HasCashAdvanceCommissionStatus);
    }

    [Fact]
    public async Task Save_AsManager_IsBlocked()
    {
        using var vm = CreateViewModel(UserRole.Manager);
        vm.TransferCommissionText = "7";
        vm.CashCommissionText = "5";

        await vm.SaveCashAdvanceCommissionCommand.ExecuteAsync(null);

        Assert.False(vm.CanEditCashAdvanceCommission);
        _settingsService.Verify(
            service => service.SetCashAdvanceCommissionAsync(It.IsAny<CashAdvanceCommissionSettingsDto>()),
            Times.Never);
    }

    [Theory]
    [InlineData("xxsdanbasd7")]
    [InlineData("-1")]
    [InlineData("105")]
    [InlineData("")]
    public async Task Save_WithInvalidTransferText_KeepsTheCommandDisabledAndDoesNotCallTheApi(string value)
    {
        using var vm = CreateViewModel(UserRole.Admin);
        vm.TransferCommissionText = value;
        vm.CashCommissionText = "5";

        Assert.False(vm.IsTransferCommissionValid);
        Assert.True(vm.HasTransferCommissionError);
        Assert.Equal("Ingrese un porcentaje entre 0 y 100.", vm.TransferCommissionError);
        Assert.False(vm.CanSaveCashAdvanceCommission);
        Assert.False(vm.SaveCashAdvanceCommissionCommand.CanExecute(null));

        await vm.SaveCashAdvanceCommissionCommand.ExecuteAsync(null);

        Assert.Contains("0 y 100", vm.TransferCommissionError);
        _settingsService.Verify(
            service => service.SetCashAdvanceCommissionAsync(It.IsAny<CashAdvanceCommissionSettingsDto>()),
            Times.Never);
    }

    [Theory]
    [InlineData("0", 0d)]
    [InlineData("10", 10d)]
    [InlineData("3.5", 3.5d)]
    [InlineData("3,75", 3.75d)]
    public async Task Save_AcceptsIntegersAndBothDecimalSeparatorsWithinRange(
        string transferText,
        double expectedTransfer)
    {
        CashAdvanceCommissionSettingsDto? captured = null;
        _settingsService
            .Setup(service => service.SetCashAdvanceCommissionAsync(It.IsAny<CashAdvanceCommissionSettingsDto>()))
            .Callback<CashAdvanceCommissionSettingsDto>(settings => captured = settings)
            .Returns(Task.CompletedTask);
        using var vm = CreateViewModel(UserRole.Admin);
        vm.TransferCommissionText = transferText;
        vm.CashCommissionText = "5";

        Assert.False(vm.HasTransferCommissionError);
        Assert.True(vm.CanSaveCashAdvanceCommission);
        Assert.True(vm.SaveCashAdvanceCommissionCommand.CanExecute(null));

        await vm.SaveCashAdvanceCommissionCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal((decimal)expectedTransfer, captured!.TransferCommissionPct);
        Assert.Equal(5m, captured.CashCommissionPct);
        Assert.True(vm.IsCashAdvanceCommissionSaved);
    }

    [Fact]
    public async Task Save_WithCommaCashCommission_SendsTheDecimalValue()
    {
        CashAdvanceCommissionSettingsDto? captured = null;
        _settingsService
            .Setup(service => service.SetCashAdvanceCommissionAsync(It.IsAny<CashAdvanceCommissionSettingsDto>()))
            .Callback<CashAdvanceCommissionSettingsDto>(settings => captured = settings)
            .Returns(Task.CompletedTask);
        using var vm = CreateViewModel(UserRole.Admin);
        vm.TransferCommissionText = "7";
        vm.CashCommissionText = "3,75";

        await vm.SaveCashAdvanceCommissionCommand.ExecuteAsync(null);

        Assert.NotNull(captured);
        Assert.Equal(3.75m, captured!.CashCommissionPct);
    }

    [Fact]
    public async Task Save_OutOfRange_DoesNotCallTheApi()
    {
        using var vm = CreateViewModel(UserRole.Admin);
        vm.TransferCommissionText = "101";
        vm.CashCommissionText = "5";

        await vm.SaveCashAdvanceCommissionCommand.ExecuteAsync(null);

        Assert.True(vm.HasTransferCommissionError);
        _settingsService.Verify(
            service => service.SetCashAdvanceCommissionAsync(It.IsAny<CashAdvanceCommissionSettingsDto>()),
            Times.Never);
    }

    [Fact]
    public void Normalize_OnLostFocus_RemovesLeadingZerosAndTrailingSeparator()
    {
        using var culture = new CultureScope("es-VE");
        using var vm = CreateViewModel(UserRole.Admin);
        vm.TransferCommissionText = "003,50";
        vm.CashCommissionText = "5.";

        vm.NormalizeTransferCommissionText();
        vm.NormalizeCashCommissionText();

        Assert.Equal("3,5", vm.TransferCommissionText);
        Assert.Equal("5", vm.CashCommissionText);
    }
}
