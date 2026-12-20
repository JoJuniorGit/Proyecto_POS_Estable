using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El modal "Distribuir vuelto" cobra ANTES de cerrarse: ante un rechazo (400/409/423/red) sigue
/// abierto con los tramos intactos y el error inline; y la tasa de 4 decimales cuadra sin brecha.
/// </summary>
public class WpfChangeDistributionSubmitTests
{
    private const decimal Rate = 947.3788m;

    private static PaymentMethodDto Method(int id, string name, string currency) => new()
    {
        Id = id,
        Name = name,
        IsCash = true,
        Currency = currency,
        AllowForChange = true,
        IsActive = true,
        DisplayOrder = id
    };

    private static ChangeDistributionViewModel BuildSplitVm(out bool[] closed)
    {
        var methods = new[] { Method(1, "Efectivo Bs", "VES"), Method(2, "Divisas (USD)", "USD") };
        decimal totalBsS = Core.Helpers.PricingCalculator.ToBsS(85m, Rate);
        var vm = new ChangeDistributionViewModel(methods, totalBsS, 85m, Rate, paymentsAreBsSOnly: false);
        var flag = new bool[1];
        vm.RequestClose += (_, ok) => flag[0] = ok;
        closed = flag;

        vm.SelectedMethod = methods[1];
        vm.AmountText = "50";
        vm.AddLegCommand.Execute(null);
        vm.SelectedMethod = methods[0]; // prefill = Restante exacto en Bs.S
        vm.AddLegCommand.Execute(null);
        return vm;
    }

    [Fact]
    public void FourDecimalRate_Usd50PlusRestante_MatchesTotalWithoutGap()
    {
        var vm = BuildSplitVm(out _);

        Assert.Equal(2, vm.Legs.Count);
        Assert.Equal(0m, vm.RemainingBsS);
        Assert.Equal(vm.TotalChangeBsS, vm.AssignedBsS);
        Assert.True(vm.CanConfirm);
    }

    [Theory]
    [InlineData("409: conflicto de sesión")]
    [InlineData("400: Asignado: Bs.S 80527.44; requerido: Bs.S 80529.00")]
    [InlineData("423: operaciones bloqueadas")]
    public async Task SubmitRejected_KeepsDialogOpen_LegsIntact_ShowsExactError_ThenRetrySucceeds(string error)
    {
        var vm = BuildSplitVm(out var closed);
        int calls = 0;
        vm.SubmitAsync = _ => Task.FromResult<string?>(++calls == 1 ? error : null);

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.False(closed[0]);
        Assert.Equal(2, vm.Legs.Count);
        Assert.Equal(error, vm.SubmitErrorMessage);
        Assert.True(vm.HasSubmitError);
        Assert.False(vm.IsSubmitting);

        // Editar el monto limpia el banner.
        vm.AmountText = "1";
        Assert.Null(vm.SubmitErrorMessage);

        // Quitar un tramo también lo limpia; se restaura el escenario y se reintenta.
        vm.SubmitAsync = _ => Task.FromResult<string?>(++calls == 2 ? error : null);
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.Equal(error, vm.SubmitErrorMessage);
        vm.RemoveLegCommand.Execute(vm.Legs.Last());
        Assert.Null(vm.SubmitErrorMessage);
    }

    [Fact]
    public async Task SubmitSucceeds_ClosesDialog_WithLegs()
    {
        var vm = BuildSplitVm(out var closed);
        IReadOnlyList<ChangeLegRequestDto>? sent = null;
        vm.SubmitAsync = legs => { sent = legs; return Task.FromResult<string?>(null); };

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.True(closed[0]);
        Assert.Equal(2, sent!.Count);
        Assert.Equal(sent, vm.Result);
        Assert.Null(vm.SubmitErrorMessage);
    }

    [Fact]
    public async Task SubmitThrows_KeepsDialogOpen_WithExceptionMessage()
    {
        var vm = BuildSplitVm(out var closed);
        vm.SubmitAsync = _ => throw new System.Net.Http.HttpRequestException("sin red");

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.False(closed[0]);
        Assert.Equal(2, vm.Legs.Count);
        Assert.Equal("sin red", vm.SubmitErrorMessage);
    }
}
