using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>Wave 2 Money Refund (WPF): AllowsRefundPayout on the client DTO and settings toggle.</summary>
public class PaymentMethodRefundPayoutTests
{
    [Fact]
    public void PaymentMethodDto_AllowsRefundPayout_DefaultsFalseAndSerializes()
    {
        var method = new PaymentMethodDto { Id = 1, Name = "Efectivo" };

        Assert.False(method.AllowsRefundPayout);

        method.AllowsRefundPayout = true;
        string json = JsonSerializer.Serialize(method, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"allowsRefundPayout\":true", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsViewModel_UpdateRefundPayoutRequirement_PersistsAllowsRefundPayout()
    {
        var payments = new Mock<IPaymentService>();
        var method = new PaymentMethodDto { Id = 3, Name = "Transferencia / Pago Móvil", IsActive = true, AllowsRefundPayout = true };
        PaymentMethodDto? captured = null;
        payments.Setup(p => p.UpdateAsync(It.IsAny<PaymentMethodDto>()))
            .Callback<PaymentMethodDto>(dto => captured = dto)
            .ReturnsAsync((PaymentMethodDto dto) => dto);

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Name = "Admin", Role = UserRole.Admin });

        using var vm = new SettingsViewModel(payments.Object, new Mock<ISettingsService>().Object, session);

        await vm.UpdateRefundPayoutRequirementCommand.ExecuteAsync(method);

        Assert.NotNull(captured);
        Assert.True(captured!.AllowsRefundPayout);
    }
}
