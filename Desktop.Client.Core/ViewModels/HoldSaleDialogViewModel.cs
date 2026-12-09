using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;

namespace Desktop.Client.ViewModels;

/// <summary>
/// Confirmación de "Guardar Pedido en Espera" en el POS WPF. El operador revisa el cliente y el
/// total antes de enviar la venta a espera; no se registra ningún abono desde este modal.
/// </summary>
public partial class HoldSaleDialogViewModel : ObservableObject
{
    private const string DefaultCustomerDocument = "V-00000000";

    private readonly Func<int?, Task<CustomerDto?>> _customerPicker;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CustomerName))]
    [NotifyPropertyChangedFor(nameof(CustomerDocument))]
    [NotifyPropertyChangedFor(nameof(HasSelectedCustomer))]
    [NotifyPropertyChangedFor(nameof(HasValidCustomer))]
    [NotifyPropertyChangedFor(nameof(CanConfirm))]
    [NotifyPropertyChangedFor(nameof(CustomerActionLabel))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private CustomerDto? _selectedCustomer;

    [ObservableProperty]
    private string? _errorMessage;

    public decimal TotalLocal { get; }

    public decimal TotalPrimary { get; }

    public bool HasSelectedCustomer => SelectedCustomer != null;

    /// <summary>El hold exige un cliente real: el Consumidor Final nunca es elegible.</summary>
    public bool HasValidCustomer => SelectedCustomer is { } customer
        && !customer.IsDefault
        && !string.Equals(customer.CedulaOrRif, DefaultCustomerDocument, StringComparison.Ordinal);

    public string CustomerName => SelectedCustomer?.Name?.Trim() is { Length: > 0 } name
        ? name
        : "Sin cliente asignado";

    public string CustomerDocument => SelectedCustomer?.CedulaOrRif?.Trim() is { Length: > 0 } document
        ? document
        : "Selecciona un cliente registrado";

    public string CustomerActionLabel => HasSelectedCustomer ? "Cambiar Cliente" : "Seleccionar Cliente";

    public bool CanConfirm => HasValidCustomer;

    /// <summary>Cliente confirmado; null mientras el operador no presione Guardar.</summary>
    public CustomerDto? Result { get; private set; }

    public HoldSaleDialogViewModel(
        CustomerDto? currentCustomer,
        decimal totalLocal,
        decimal totalPrimary,
        Func<int?, Task<CustomerDto?>> customerPicker)
    {
        _customerPicker = customerPicker ?? throw new ArgumentNullException(nameof(customerPicker));
        TotalLocal = totalLocal;
        TotalPrimary = totalPrimary;
        _selectedCustomer = currentCustomer;
    }

    [RelayCommand]
    private async Task ChangeCustomerAsync()
    {
        ErrorMessage = null;
        try
        {
            var selected = await _customerPicker(SelectedCustomer?.Id);
            if (selected == null)
            {
                return;
            }

            if (selected.IsDefault || string.Equals(selected.CedulaOrRif, DefaultCustomerDocument, StringComparison.Ordinal))
            {
                ErrorMessage = "No se puede guardar en espera a nombre del Consumidor Final.";
                return;
            }

            SelectedCustomer = selected;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"No se pudo seleccionar el cliente: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        if (!CanConfirm)
        {
            return;
        }

        Result = SelectedCustomer;
    }
}
