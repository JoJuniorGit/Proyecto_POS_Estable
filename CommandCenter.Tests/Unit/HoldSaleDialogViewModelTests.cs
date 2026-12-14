using System.Collections.Generic;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Confirmación WPF de "Guardar Pedido en Espera": el operador debe revisar cliente y total, y
/// el CTA queda bloqueado hasta que exista un cliente real. El modal no registra abonos.
/// </summary>
public class HoldSaleDialogViewModelTests
{
    private static CustomerDto RealCustomer(int id = 7) => new()
    {
        Id = id,
        Name = "DIO ni",
        CedulaOrRif = "V-1213132",
        IsActive = true
    };

    private static CustomerDto DefaultCustomer() => new()
    {
        Id = 1,
        Name = "Consumidor Final",
        CedulaOrRif = "V-00000000",
        IsDefault = true,
        IsActive = true
    };

    private static HoldSaleDialogViewModel Create(
        CustomerDto? currentCustomer = null,
        System.Func<int?, Task<CustomerDto?>>? picker = null)
        => new(
            currentCustomer,
            500m,
            10m,
            picker ?? (_ => Task.FromResult<CustomerDto?>(null)));

    [Fact]
    public void WithoutCustomer_DisablesConfirmationAndAsksToSelectOne()
    {
        var vm = Create();

        Assert.False(vm.HasSelectedCustomer);
        Assert.False(vm.HasValidCustomer);
        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));
        Assert.Equal("Sin cliente asignado", vm.CustomerName);
        Assert.Equal("Seleccionar Cliente", vm.CustomerActionLabel);
    }

    [Fact]
    public void DefaultCustomer_IsNeverEligibleForHold()
    {
        var vm = Create(DefaultCustomer());

        Assert.True(vm.HasSelectedCustomer);
        Assert.False(vm.HasValidCustomer);
        Assert.False(vm.CanConfirm);
        Assert.Equal("V-00000000", vm.CustomerDocument);
    }

    [Fact]
    public void RealCustomer_EnablesConfirmationAndReturnsTheSelectedCustomer()
    {
        var customer = RealCustomer();
        var vm = Create(customer);

        Assert.True(vm.HasValidCustomer);
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));

        vm.ConfirmCommand.Execute(null);

        Assert.Same(customer, vm.Result);
    }

    [Fact]
    public async Task ChangeCustomer_UpdatesSelectionAndUnlocksConfirmation()
    {
        var current = RealCustomer(3);
        var selected = RealCustomer(9);
        int? requestedCurrentId = null;
        var vm = Create(current, id =>
        {
            requestedCurrentId = id;
            return Task.FromResult<CustomerDto?>(selected);
        });

        await vm.ChangeCustomerCommand.ExecuteAsync(null);

        Assert.Equal(current.Id, requestedCurrentId);
        Assert.Same(selected, vm.SelectedCustomer);
        Assert.True(vm.CanConfirm);
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public async Task ChangeCustomer_FromConsumidorFinal_UnlocksAndConfirmsTheCustomerPickedInsideTheModal()
    {
        var selected = RealCustomer(9);
        var vm = Create(DefaultCustomer(), _ => Task.FromResult<CustomerDto?>(selected));
        var changedProperties = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        Assert.False(vm.CanConfirm);
        Assert.False(vm.ConfirmCommand.CanExecute(null));

        await vm.ChangeCustomerCommand.ExecuteAsync(null);

        Assert.True(vm.HasValidCustomer);
        Assert.True(vm.CanConfirm);
        Assert.True(vm.ConfirmCommand.CanExecute(null));
        // WPF enlaza IsEnabled a CanConfirm: sin esta notificación el botón queda deshabilitado.
        Assert.Contains(nameof(HoldSaleDialogViewModel.CanConfirm), changedProperties);

        vm.ConfirmCommand.Execute(null);

        Assert.Same(selected, vm.Result);
        Assert.Equal(selected.Id, vm.Result!.Id);
    }

    [Fact]
    public async Task ChangeCustomer_RejectsConsumidorFinalWithoutReplacingSelection()
    {
        var current = RealCustomer();
        var vm = Create(current, _ => Task.FromResult<CustomerDto?>(DefaultCustomer()));

        await vm.ChangeCustomerCommand.ExecuteAsync(null);

        Assert.Same(current, vm.SelectedCustomer);
        Assert.True(vm.CanConfirm);
        Assert.Contains("Consumidor Final", vm.ErrorMessage);
    }

    [Fact]
    public async Task ChangeCustomer_WhenPickerIsCancelled_KeepsTheCurrentCustomer()
    {
        var current = RealCustomer();
        var vm = Create(current, _ => Task.FromResult<CustomerDto?>(null));

        await vm.ChangeCustomerCommand.ExecuteAsync(null);

        Assert.Same(current, vm.SelectedCustomer);
        Assert.True(vm.CanConfirm);
        Assert.Null(vm.Result);
    }
}
