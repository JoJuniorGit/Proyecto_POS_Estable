using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Desktop.Client.Helpers;
using System;
using System.Threading.Tasks;

namespace Desktop.Client.ViewModels;

public partial class CustomerManagementViewModel
{
    [RelayCommand]
    public void NewCustomer()
    {
        SelectedCustomer = null;
        ResetForm();
    }

    private void ResetForm()
    {
        CedulaOrRif = string.Empty;
        Name = string.Empty;
        Phone = string.Empty;
        Address = string.Empty;
        CreditLimitText = "0.00";
        IsActive = true;
        ClearCreditProfileFields();
    }

    private string? BuildContactAddressPayload()
    {
        if (!string.IsNullOrWhiteSpace(Address))
        {
            return Address.Trim();
        }

        // Vacío explícito limpia una dirección existente; null cuando no hay nada que preservar.
        return IsEditing && !string.IsNullOrWhiteSpace(SelectedCustomer?.Address)
            ? string.Empty
            : null;
    }

    [RelayCommand]
    public async Task SaveCustomerAsync()
    {
        CustomerModalError = null;

        if (!CanManageCustomerContact)
        {
            CustomerModalError = "Su rol no tiene permisos para crear o modificar clientes.";
            return;
        }

        if (string.IsNullOrWhiteSpace(CedulaOrRif))
        {
            CustomerModalError = "La Cédula o RIF es obligatoria.";
            return;
        }

        if (!IsCedulaValid)
        {
            CustomerModalError = "La Cédula o RIF debe tener el formato oficial (ej. V-12345678 o J-12345678-9).";
            return;
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            CustomerModalError = "El Nombre o Razón Social es obligatorio.";
            return;
        }

        string trimmedName = Name.Trim();
        if (trimmedName.Length < 2)
        {
            CustomerModalError = "El Nombre o Razón Social debe tener entre 2 y 50 caracteres.";
            return;
        }

        if (trimmedName.Length > 50)
        {
            CustomerModalError = "El Nombre o Razón Social no puede exceder los 50 caracteres.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(Phone) && !IsPhoneValid)
        {
            CustomerModalError = "El teléfono debe tener 11 dígitos y una operadora válida (ej. 0412-1234567).";
            return;
        }

        if (Address?.Trim().Length > 300)
        {
            CustomerModalError = "La dirección no puede exceder 300 caracteres.";
            return;
        }

        decimal creditLimit = DesktopMoneyParser.ParseOrZero(CreditLimitText);

        IsSavingCustomer = true;
        IsLoading = true;
        try
        {
            string savedName;
            string? addressPayload = BuildContactAddressPayload();
            if (IsEditing && SelectedCustomer != null)
            {
                var updated = await _salesService.UpdateCustomerAsync(SelectedCustomer.Id, new UpdateCustomerDto
                {
                    CedulaOrRif = CedulaOrRif.Trim().ToUpperInvariant(),
                    Name = trimmedName,
                    Phone = Phone.Trim(),
                    Address = addressPayload,
                    CreditLimitUSD = creditLimit,
                    IsActive = IsActive
                });
                savedName = updated.Name;
            }
            else
            {
                var created = await _salesService.CreateCustomerAsync(new CreateCustomerDto
                {
                    CedulaOrRif = CedulaOrRif.Trim().ToUpperInvariant(),
                    Name = trimmedName,
                    Phone = Phone.Trim(),
                    Address = addressPayload,
                    CreditLimitUSD = creditLimit
                });
                savedName = created.Name;
            }

            IsCustomerModalOpen = false;
            CustomerModalError = null;
            await LoadCustomersAsync();
            NewCustomer();
            ToastRequested?.Invoke($"Cliente '{savedName}' guardado correctamente.");
        }
        catch (Exception ex)
        {
            CustomerModalError = $"Error al guardar el cliente: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            IsSavingCustomer = false;
        }
    }

    [RelayCommand]
    public async Task ToggleActiveCustomerAsync()
    {
        if (!CanMutate)
        {
            _dialogService.ShowWarning("Acceso Denegado", "Los cajeros no tienen permisos para modificar clientes.");
            return;
        }

        if (SelectedCustomer == null) return;

        if (IsDefaultCustomer)
        {
            _dialogService.ShowWarning("Operación No Permitida", "No se permite desactivar el cliente Consumidor Final predeterminado.");
            return;
        }

        bool newStatus = !IsActive;
        string actionName = newStatus ? "activar" : "desactivar";

        bool confirm = _dialogService.ShowConfirm(
            $"Confirmar {actionName.ToUpper()}",
            $"¿Desea {actionName} al cliente '{Name}' ({CedulaOrRif})?");

        if (!confirm) return;

        IsLoading = true;
        try
        {
            var updated = await _salesService.UpdateCustomerAsync(SelectedCustomer.Id, new UpdateCustomerDto
            {
                CedulaOrRif = CedulaOrRif.Trim().ToUpperInvariant(),
                Name = Name.Trim(),
                Phone = Phone.Trim(),
                Address = BuildContactAddressPayload(),
                CreditLimitUSD = DesktopMoneyParser.ParseOrZero(CreditLimitText),
                IsActive = newStatus
            });

            IsActive = updated.IsActive;
            _dialogService.ShowSuccessDialog($"Cliente '{updated.Name}' {(newStatus ? "activado" : "desactivado")} correctamente.");
            IsCustomerModalOpen = false;
            await LoadCustomersAsync();
        }
        catch (Exception ex)
        {
            _dialogService.ShowError("Error al Modificar Estado", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    public async Task DeleteCustomerAsync()
    {
        if (!CanMutate)
        {
            _dialogService.ShowWarning("Acceso Denegado", "Los cajeros no tienen permisos para eliminar clientes.");
            return;
        }

        if (SelectedCustomer == null) return;

        if (IsDefaultCustomer)
        {
            _dialogService.ShowWarning("Operación No Permitida", "No se permite eliminar el cliente Consumidor Final predeterminado.");
            return;
        }

        // 8.188: con cartera abierta conocida ni siquiera se ofrece la eliminación; el servidor
        // bloquea además cualquier rastro de cartera (incluido el historial pagado y los abonos).
        if (HasOpenPortfolio)
        {
            _dialogService.ShowWarning("Operación No Permitida", "No se puede eliminar un cliente con cartera pendiente. Regularice la deuda o conserve su historial crediticio.");
            return;
        }

        bool confirm = _dialogService.ShowConfirm(
            "Eliminar Cliente",
            $"¿Desea eliminar definitivamente al cliente '{Name}' ({CedulaOrRif})?\n\nEsta acción eliminará el cliente solo si no posee ventas, cuentas por cobrar ni abonos asociados.");

        if (!confirm) return;

        IsLoading = true;
        try
        {
            await _salesService.DeleteCustomerAsync(SelectedCustomer.Id);
            _dialogService.ShowSuccessDialog($"Cliente '{Name}' eliminado correctamente.");
            IsCustomerModalOpen = false;
            await LoadCustomersAsync();
            NewCustomer();
        }
        catch (Exception ex)
        {
            _dialogService.ShowWarning("Advertencia de Eliminación", ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }
}
