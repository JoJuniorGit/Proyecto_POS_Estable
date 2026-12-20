using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using ISalesService = Desktop.Client.Services.ISalesService;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// T2 (S8/S10/S17): the change-distribution modal offers only active methods enabled to hand out
/// change, preserves its currency rule, shows the empty notice and blocks add/confirm when none
/// applies, and keeps composing with the upstream cash-operations lock.
/// </summary>
public class WpfChangeDistributionAllowForChangeTests
{
    private static PaymentMethodDto Method(
        int id,
        string name,
        bool isCash,
        string currency,
        bool allowForChange = true,
        bool isActive = true) => new()
    {
        Id = id,
        Name = name,
        IsCash = isCash,
        Currency = currency,
        AllowForChange = allowForChange,
        IsActive = isActive,
        DisplayOrder = id
    };

    [Fact]
    public void ChangeDistribution_ExcludesMethodsNotAllowedForChange_AndKeepsCurrencyRule()
    {
        var methods = new[]
        {
            Method(1, "Efectivo", isCash: true, currency: "VES"),
            Method(2, "Divisas (USD)", isCash: true, currency: "USD"),
            Method(3, "Pago Móvil", isCash: false, currency: "VES"),
            Method(4, "BioPago", isCash: false, currency: "VES", allowForChange: false),
            Method(5, "Tarjeta", isCash: false, currency: "VES", allowForChange: false),
            Method(6, "Inactivo", isCash: false, currency: "VES", isActive: false)
        };

        var dual = new ChangeDistributionViewModel(methods, 100m, 2m, 50m, paymentsAreBsSOnly: false);

        Assert.Equal(new[] { 1, 2, 3 }, dual.Methods.Select(m => m.Id).ToArray());
        Assert.DoesNotContain(dual.Methods, m => m.Name is "BioPago" or "Tarjeta");
        Assert.DoesNotContain(dual.Methods, m => m.Name == "Inactivo");

        // Existing currency rule is preserved: Bs.S-only payments drop the USD method.
        var localOnly = new ChangeDistributionViewModel(methods, 100m, 2m, 50m, paymentsAreBsSOnly: true);
        Assert.Equal(new[] { 1, 3 }, localOnly.Methods.Select(m => m.Id).ToArray());
    }

    [Fact]
    public void ChangeDistribution_MissingFlagInPayload_DefaultsToTrue_AndExplicitFalseExcludes()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.Deserialize<PaymentMethodDto>(
            "{\"id\":1,\"name\":\"Efectivo\",\"isCash\":true,\"isActive\":true,\"currency\":\"VES\"}", options)!;
        var disabled = JsonSerializer.Deserialize<PaymentMethodDto>(
            "{\"id\":2,\"name\":\"Tarjeta\",\"isActive\":true,\"currency\":\"VES\",\"allowForChange\":false}", options)!;

        var vm = new ChangeDistributionViewModel(new[] { legacy, disabled }, 100m, 2m, 50m, paymentsAreBsSOnly: false);

        Assert.True(legacy.AllowForChange);
        Assert.Single(vm.Methods);
        Assert.Equal(1, vm.Methods[0].Id);
    }

    [Fact]
    public void ChangeDistribution_NoMethodsAllowedForChange_ShowsNoticeAndBlocksAddAndConfirm()
    {
        var vm = new ChangeDistributionViewModel(
            new[] { Method(1, "Tarjeta", isCash: false, currency: "VES", allowForChange: false) },
            100m,
            2m,
            50m,
            paymentsAreBsSOnly: true);

        Assert.True(vm.HasNoAvailableMethods);
        Assert.Null(vm.SelectedMethod);
        Assert.False(vm.AddLegCommand.CanExecute(null));
        Assert.False(vm.ConfirmCommand.CanExecute(null));

        // Even a USD-only change (zero Bs.S total) cannot be confirmed without an enabled method.
        var usdOnly = new ChangeDistributionViewModel(
            new[] { Method(1, "Tarjeta", isCash: false, currency: "VES", allowForChange: false) },
            0m,
            5m,
            50m,
            paymentsAreBsSOnly: false);
        Assert.True(usdOnly.HasNoAvailableMethods);
        Assert.False(usdOnly.ConfirmCommand.CanExecute(null));
    }

    [Fact]
    public async Task ChangeDistribution_ComposesWithCashLock_FromSelectablePaymentMethods()
    {
        var salesService = new Mock<ISalesService>();
        salesService.Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = 20m,
                TotalBsS = 1000m,
                RemainingBalanceUSD = 20m,
                RemainingBalanceBsS = 1000m,
                IsFullyPaid = false
            });

        var cash = Method(11, "Efectivo", isCash: true, currency: "VES");
        var blockedElectronic = Method(12, "Tarjeta", isCash: false, currency: "VES", allowForChange: false);
        var allowedElectronic = Method(13, "Pago Móvil", isCash: false, currency: "VES");

        using var checkout = new CheckoutViewModel(
            new SaleDto
            {
                Id = 1,
                Status = "Draft",
                TotalUSD = 20m,
                TotalBsS = 1000m,
                AppliedRate = 50m,
                CustomerId = 1,
                CustomerName = "Cliente Prueba"
            },
            new ObservableCollection<PaymentMethodDto> { cash, blockedElectronic, allowedElectronic },
            salesService.Object,
            50m,
            new UserSession(),
            overrideSale: null,
            dialogService: new Mock<IDialogService>().Object,
            lockService: null,
            isSalesLocked: false,
            isCashOperationsLocked: true);
        WeakReferenceMessenger.Default.UnregisterAll(checkout);

        if (checkout.PendingPreview is { } pending)
        {
            await pending;
        }

        // Cash lock keeps hiding physical cash upstream (unchanged); the new flag filters the rest.
        Assert.DoesNotContain(checkout.SelectablePaymentMethods, m => m.IsCash);

        var vm = new ChangeDistributionViewModel(
            checkout.SelectablePaymentMethods, 100m, 2m, 50m, paymentsAreBsSOnly: false);

        Assert.Equal(new[] { 13 }, vm.Methods.Select(m => m.Id).ToArray());
    }
}
