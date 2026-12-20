using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T2 (S6/S7/S9/S10/S17): AllowForChange/AllowForRefund on the WPF client DTO, the settings
/// persist-or-revert commands and list pills, and the refund-method filters that compose the new
/// flag with the pre-existing AllowsRefundPayout guard (AND, never replacing it).
/// </summary>
public class WpfPaymentMethodChangeRefundFlagsTests
{
    [Fact]
    public void PaymentMethodDto_AllowFlags_DefaultTrue_AndExplicitFalseFromPayloadWins()
    {
        var defaults = new PaymentMethodDto { Id = 1, Name = "Efectivo" };
        Assert.True(defaults.AllowForChange);
        Assert.True(defaults.AllowForRefund);

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        // Payload without the new fields (older backend / pilot contract): entity default applies.
        var missing = JsonSerializer.Deserialize<PaymentMethodDto>(
            "{\"id\":2,\"name\":\"Efectivo\",\"isActive\":true}", options);
        Assert.NotNull(missing);
        var missingMethod = missing!;
        Assert.True(missingMethod.AllowForChange);
        Assert.True(missingMethod.AllowForRefund);

        // Explicit false always excludes.
        var explicitFalse = JsonSerializer.Deserialize<PaymentMethodDto>(
            "{\"id\":3,\"name\":\"Tarjeta\",\"allowForChange\":false,\"allowForRefund\":false}", options);
        Assert.NotNull(explicitFalse);
        var disabledMethod = explicitFalse!;
        Assert.False(disabledMethod.AllowForChange);
        Assert.False(disabledMethod.AllowForRefund);

        string json = JsonSerializer.Serialize(disabledMethod, options);
        Assert.Contains("\"allowForChange\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"allowForRefund\":false", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsViewModel_UpdateAllowForChangeCommand_PersistsFlag()
    {
        var payments = new Mock<IPaymentService>();
        var method = new PaymentMethodDto { Id = 4, Name = "Punto de Venta", IsActive = true, AllowForChange = false };
        PaymentMethodDto? captured = null;
        payments.Setup(p => p.UpdateAsync(It.IsAny<PaymentMethodDto>()))
            .Callback<PaymentMethodDto>(dto => captured = dto)
            .ReturnsAsync((PaymentMethodDto dto) => dto);

        using var vm = new SettingsViewModel(payments.Object, new Mock<ISettingsService>().Object, AdminSession());

        await vm.UpdateAllowForChangeCommand.ExecuteAsync(method);

        Assert.NotNull(captured);
        var persisted = captured!;
        Assert.False(persisted.AllowForChange);
        Assert.True(persisted.AllowForRefund);
        payments.Verify(p => p.UpdateAsync(method), Times.Once);
    }

    [Fact]
    public async Task SettingsViewModel_UpdateAllowForRefundCommand_PersistsFlag()
    {
        var payments = new Mock<IPaymentService>();
        var method = new PaymentMethodDto { Id = 5, Name = "Pago Móvil", IsActive = true, AllowForRefund = false };
        PaymentMethodDto? captured = null;
        payments.Setup(p => p.UpdateAsync(It.IsAny<PaymentMethodDto>()))
            .Callback<PaymentMethodDto>(dto => captured = dto)
            .ReturnsAsync((PaymentMethodDto dto) => dto);

        using var vm = new SettingsViewModel(payments.Object, new Mock<ISettingsService>().Object, AdminSession());

        await vm.UpdateAllowForRefundCommand.ExecuteAsync(method);

        Assert.NotNull(captured);
        var persisted = captured!;
        Assert.False(persisted.AllowForRefund);
        Assert.True(persisted.AllowForChange);
        payments.Verify(p => p.UpdateAsync(method), Times.Once);
    }

    [Fact]
    public async Task SettingsViewModel_AllowFlagCommands_RevertOnPersistError()
    {
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.UpdateAsync(It.IsAny<PaymentMethodDto>()))
            .ThrowsAsync(new HttpRequestException("network"));

        var change = new PaymentMethodDto { Id = 4, Name = "Tarjeta", IsActive = true, AllowForChange = false };
        var refund = new PaymentMethodDto { Id = 5, Name = "Tarjeta", IsActive = true, AllowForRefund = false };

        using var vm = new SettingsViewModel(payments.Object, new Mock<ISettingsService>().Object, AdminSession());

        await vm.UpdateAllowForChangeCommand.ExecuteAsync(change);
        await vm.UpdateAllowForRefundCommand.ExecuteAsync(refund);

        Assert.True(change.AllowForChange);
        Assert.True(refund.AllowForRefund);
    }

    [Fact]
    public void RegisterReturn_RefundPayoutMethods_RequireAllowsRefundPayoutAndAllowForRefund()
    {
        using var vm = new RegisterReturnViewModel(
            11,
            new Mock<ISalesReturnClientService>().Object,
            new Mock<IDialogService>().Object);

        vm.ApplyRefundPayoutMethods(new[]
        {
            new PaymentMethodDto { Id = 1, Name = "Efectivo", IsCash = true, IsActive = true, AllowsRefundPayout = true, AllowForRefund = true },
            new PaymentMethodDto { Id = 2, Name = "Pago Móvil", IsCash = false, IsActive = true, AllowsRefundPayout = true, AllowForRefund = false },
            new PaymentMethodDto { Id = 3, Name = "Transferencia", IsCash = false, IsActive = true, AllowsRefundPayout = false, AllowForRefund = true },
            new PaymentMethodDto { Id = 4, Name = "Divisas", IsCash = true, IsActive = false, AllowsRefundPayout = true, AllowForRefund = true }
        });

        // S17: both guards are ANDed; the inactive method stays excluded by the existing rule.
        Assert.Equal(new[] { 1 }, vm.RefundPayoutMethods.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task CashRefundAdvance_OnlyOffersCashMethodsAllowedForRefund()
    {
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto>
        {
            new() { Id = 1, Name = "Efectivo", IsCash = true, IsActive = true, Currency = "VES", AllowForRefund = true },
            new() { Id = 2, Name = "Efectivo Bloqueado", IsCash = true, IsActive = true, Currency = "VES", AllowForRefund = false },
            new() { Id = 3, Name = "Punto de Venta", IsCash = false, IsActive = true, Currency = "VES", AllowForRefund = true }
        });

        var vm = new CashRefundAdvanceViewModel(
            new Mock<ICustomerCreditClientService>().Object,
            payments.Object,
            new Mock<IDialogService>().Object,
            new UserSession(),
            RefundDetail());

        await vm.InitializeAsync();

        Assert.Equal(new[] { 1 }, vm.FilteredCashMethods.Select(m => m.Id).ToArray());
        Assert.Equal(1, vm.SelectedCashMethod?.Id ?? 0);
    }

    [Fact]
    public void PaymentMethodCreationDialog_ExposesBothIndependentToggles()
    {
        string xaml = ReadView("PaymentMethodCreationDialog.xaml");

        Assert.Contains("Content=\"Permitir para vueltos\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Permitir para devoluciones\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AllowForChangeCheckBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AllowForRefundCheckBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("PaymentMethod_AllowForChangeCheckBox", xaml, StringComparison.Ordinal);
        Assert.Contains("PaymentMethod_AllowForRefundCheckBox", xaml, StringComparison.Ordinal);
        // S17: the pre-existing money-refund toggle stays in the dialog.
        Assert.Contains("PaymentMethod_AllowsRefundPayoutCheckBox", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsView_PaymentMethodList_ShowsCompactPillsForBothFlags()
    {
        string xaml = ReadView("SettingsView.xaml");

        Assert.Contains("Settings_AllowForChangePill", xaml, StringComparison.Ordinal);
        Assert.Contains("Settings_AllowForRefundPill", xaml, StringComparison.Ordinal);
        Assert.Contains("UpdateAllowForChangeCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("UpdateAllowForRefundCommand", xaml, StringComparison.Ordinal);
        // S17: the pre-existing refund-payout control is not removed.
        Assert.Contains("Settings_AllowRefundPayoutCheckBox", xaml, StringComparison.Ordinal);
    }

    private static UserSession AdminSession()
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Admin", Role = UserRole.Admin });
        return session;
    }

    private static CustomerCreditDetailDto RefundDetail() => new()
    {
        CustomerId = 8,
        CustomerName = "Ana Pérez",
        CedulaOrRif = "V-12345678",
        IsDual = true,
        LocalCurrencyCode = "VES",
        LocalCurrencySymbol = "Bs.S",
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        BalanceLocal = 1000m,
        BalanceUsd = 10m
    };

    private static string ReadView(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
