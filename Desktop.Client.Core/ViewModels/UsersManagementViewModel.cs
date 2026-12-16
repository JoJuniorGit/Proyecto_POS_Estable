using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class UsersManagementViewModel : ObservableObject, IDisposable, ISessionResettable
{
    private readonly IUserService _userService;
    private readonly UserSession _userSession;
    private readonly IDialogService? _dialogService;
    private readonly List<UserDto> _allUsers = new();
    private bool _disposed;

    public CustomerManagementViewModel CustomerViewModel { get; }

    public void ResetForLogout()
    {
        var oldToastCts = _toastCts;
        _toastCts = null;
        try
        {
            oldToastCts?.Cancel();
            oldToastCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        _allUsers.Clear();
        _filteredUsers.Clear();
        Users.Clear();
        UserPageNumbers.Clear();

        UserSearchQuery = string.Empty;
        OnPropertyChanged(nameof(UserSearchQuery));
        SelectedUserRoleFilter = UserRoleFilters[0];
        OnPropertyChanged(nameof(SelectedUserRoleFilter));
        SelectedUserStatusFilter = UserStatusFilters[0];
        OnPropertyChanged(nameof(SelectedUserStatusFilter));

        UserCurrentPage = 1;
        UserTotalPages = 0;
        UserFilteredCount = 0;
        UserTargetPageInput = "1";
        OnPropertyChanged(nameof(UserCurrentPage));
        OnPropertyChanged(nameof(UserTotalPages));
        OnPropertyChanged(nameof(UserFilteredCount));
        OnPropertyChanged(nameof(UserTargetPageInput));
        OnPropertyChanged(nameof(UserPageSummary));
        OnPropertyChanged(nameof(CanGoFirstUser));
        OnPropertyChanged(nameof(CanGoPreviousUser));
        OnPropertyChanged(nameof(CanGoNextUser));
        OnPropertyChanged(nameof(CanGoLastUser));
        OnPropertyChanged(nameof(TotalUserCount));

        SelectedUser = null;
        ResetForm();
        IsUserModalOpen = false;
        UserModalError = null;
        IsUserSaving = false;
        ToastMessage = null;
        IsToastVisible = false;
        StatusMessage = string.Empty;
        SelectedTabIndex = 0;

        RefreshSessionPermissions();
    }

    public void RefreshSessionPermissions()
    {
        OnPropertyChanged(nameof(IsEditingSelf));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        (CustomerViewModel as IDisposable)?.Dispose();
    }

    [ObservableProperty]
    private int _selectedTabIndex = 0; // 0: Users, 1: Customers

    [ObservableProperty]
    private ObservableCollection<UserDto> _users = new();

    [ObservableProperty]
    private UserDto? _selectedUser;

    [ObservableProperty]
    private string _userSearchQuery = string.Empty;

    [ObservableProperty]
    private UserRoleFilterOption? _selectedUserRoleFilter;

    public IReadOnlyList<UserRoleFilterOption> UserRoleFilters { get; } = new[]
    {
        new UserRoleFilterOption("Todos los roles", null),
        new UserRoleFilterOption("Administrador", UserRole.Admin),
        new UserRoleFilterOption("Gerente", UserRole.Manager),
        new UserRoleFilterOption("Cajero", UserRole.Cashier)
    };

    public IReadOnlyList<UserStatusFilterOption> UserStatusFilters { get; } = new[]
    {
        new UserStatusFilterOption("Todos", null),
        new UserStatusFilterOption("Activos", true),
        new UserStatusFilterOption("Inactivos", false)
    };

    [ObservableProperty]
    private UserStatusFilterOption? _selectedUserStatusFilter;

    public IReadOnlyList<UserRoleOption> RoleOptions { get; } = new[]
    {
        new UserRoleOption(UserRole.Admin, "Administrador"),
        new UserRoleOption(UserRole.Manager, "Gerente"),
        new UserRoleOption(UserRole.Cashier, "Cajero"),
        new UserRoleOption(UserRole.Driver, "Conductor")
    };

    public int TotalUserCount => _allUsers.Count;

    [ObservableProperty]
    private string _cedula = string.Empty;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private UserRole _role = UserRole.Cashier;

    [ObservableProperty]
    private bool _isActive = true;

    private bool _canCloseCashDrawer;

    /// <summary>Model A (S3): Admin is locked checked, Driver locked unchecked; Manager/Cashier toggle freely.</summary>
    public bool CanCloseCashDrawer
    {
        get => _canCloseCashDrawer;
        set => SetProperty(ref _canCloseCashDrawer, CoerceClosePermission(value));
    }

    private bool _canCloseDailySales;

    /// <summary>Model A (S3): daily-close counterpart of <see cref="CanCloseCashDrawer"/>.</summary>
    public bool CanCloseDailySales
    {
        get => _canCloseDailySales;
        set => SetProperty(ref _canCloseDailySales, CoerceClosePermission(value));
    }

    private bool CoerceClosePermission(bool value)
    {
        if (Role == UserRole.Admin) return true;
        if (Role == UserRole.Driver) return false;
        return value;
    }

    /// <summary>Only Manager/Cashier may change the close permissions; Admin and Driver are locked.</summary>
    public bool CanEditClosePermissions => Role is UserRole.Manager or UserRole.Cashier;

    partial void OnRoleChanged(UserRole value)
    {
        // Locking transitions reset to the role-imposed value; Manager<->Cashier keeps the grant.
        if (value == UserRole.Admin)
        {
            CanCloseCashDrawer = true;
            CanCloseDailySales = true;
        }
        else if (value == UserRole.Driver)
        {
            CanCloseCashDrawer = false;
            CanCloseDailySales = false;
        }

        OnPropertyChanged(nameof(CanEditClosePermissions));
    }

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private bool _isPasswordVisible;

    /// <summary>
    /// S8: el rol propio no se edita desde la sesión actual (evita una auto-degradación accidental
    /// que deje al usuario sin sus permisos). Solo aplica cuando edita su propia cuenta.
    /// </summary>
    public bool IsEditingSelf => IsEditing
        && SelectedUser is { } selected
        && _userSession.CurrentUser?.Id == selected.Id;

    [RelayCommand]
    private void TogglePasswordVisibility()
    {
        IsPasswordVisible = !IsPasswordVisible;
    }

    public string PasswordHint => IsEditing 
        ? "Contraseña (Deje en blanco para conservar la actual)" 
        : "Contraseña (Opcional, por defecto Usuario)";

    public string PasswordPlaceholder => IsEditing
        ? "Deje vacío para conservar la actual"
        : "Deje vacío para valor por defecto";

    public string UserPasswordHelpText => IsEditing
        ? "Deje vacío para conservar la contraseña actual."
        : "Si se omite al crear, la contraseña inicial será el mismo nombre de usuario.";

    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(PasswordHint));
        OnPropertyChanged(nameof(PasswordPlaceholder));
        OnPropertyChanged(nameof(UserPasswordHelpText));
        OnPropertyChanged(nameof(UserModalTitle));
        OnPropertyChanged(nameof(UserModalSubtitle));
        OnPropertyChanged(nameof(IsEditingSelf));
    }

    partial void OnUserSearchQueryChanged(string value)
    {
        UserCurrentPage = 1;
        ApplyUserFilters();
    }

    partial void OnSelectedUserRoleFilterChanged(UserRoleFilterOption? value)
    {
        UserCurrentPage = 1;
        ApplyUserFilters();
    }

    partial void OnSelectedUserStatusFilterChanged(UserStatusFilterOption? value)
    {
        UserCurrentPage = 1;
        ApplyUserFilters();
    }

    public Array Roles => Enum.GetValues(typeof(UserRole));

    public UsersManagementViewModel(
        IUserService userService,
        UserSession userSession,
        CustomerManagementViewModel customerViewModel,
        IDialogService? dialogService = null)
    {
        _userService = userService;
        _userSession = userSession;
        CustomerViewModel = customerViewModel;
        _dialogService = dialogService;
        SelectedUserRoleFilter = UserRoleFilters[0];
        SelectedUserStatusFilter = UserStatusFilters[0];
    }

    public async Task EnsureLoadedAsync()
    {
        // Usuarios y clientes son lecturas independientes de la misma pantalla.
        await Task.WhenAll(LoadUsersAsync(), CustomerViewModel.InitializeAsync());
    }

    [RelayCommand]
    private async Task LoadUsersAsync()
    {
        try
        {
            StatusMessage = "Cargando usuarios...";
            var list = await _userService.GetUsersAsync();

            _allUsers.Clear();
            _allUsers.AddRange(list);
            OnPropertyChanged(nameof(TotalUserCount));
            ApplyUserFilters();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
    }

    private void ApplyUserFilters()
    {
        var query = UserSearchQuery?.Trim();
        IEnumerable<UserDto> filtered = _allUsers;

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(user =>
                user.Cedula.Contains(query, StringComparison.OrdinalIgnoreCase)
                || user.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        if (SelectedUserRoleFilter?.Role is UserRole role)
        {
            filtered = filtered.Where(user => user.Role == role);
        }

        if (SelectedUserStatusFilter?.IsActive is bool isActive)
        {
            filtered = filtered.Where(user => user.IsActive == isActive);
        }

        _filteredUsers.Clear();
        _filteredUsers.AddRange(filtered);
        UserFilteredCount = _filteredUsers.Count;
        UserTotalPages = _filteredUsers.Count == 0
            ? 0
            : (int)Math.Ceiling((double)_filteredUsers.Count / UserPageSize);

        Users.Clear();
        if (UserTotalPages == 0)
        {
            UserCurrentPage = 0;
            UpdateUserPageNumbers();
            StatusMessage = "No hay usuarios que coincidan con el filtro.";
            return;
        }

        if (UserCurrentPage <= 0) UserCurrentPage = 1;
        if (UserCurrentPage > UserTotalPages) UserCurrentPage = UserTotalPages;

        foreach (var user in _filteredUsers
                     .Skip((UserCurrentPage - 1) * UserPageSize)
                     .Take(UserPageSize))
        {
            Users.Add(user);
        }

        UpdateUserPageNumbers();
        StatusMessage = $"Mostrando {Users.Count} de {_filteredUsers.Count} usuarios";
    }

    partial void OnSelectedUserChanged(UserDto? value)
    {
        if (value != null)
        {
            IsEditing = true;
            Cedula = value.Cedula;
            Name = value.Name;
            Role = value.Role;
            // Model A (S3): effective values after the role lock — Admin true, Driver false, else the stored grant.
            CanCloseCashDrawer = value.Role == UserRole.Admin || (value.Role is UserRole.Manager or UserRole.Cashier && value.CanCloseCashDrawer);
            CanCloseDailySales = value.Role == UserRole.Admin || (value.Role is UserRole.Manager or UserRole.Cashier && value.CanCloseDailySales);
            IsActive = value.IsActive;
            Password = string.Empty;
            IsPasswordVisible = false;
        }
        else
        {
            ResetForm();
        }

        // IsEditing puede no cambiar (editar otro usuario tras uno mismo): se notifica explícito.
        OnPropertyChanged(nameof(IsEditingSelf));
    }

    [RelayCommand]
    private void NewUser()
    {
        SelectedUser = null;
        ResetForm();
        UserModalError = null;
        IsUserSaving = false;
        IsUserModalOpen = true;
    }

    private void ResetForm()
    {
        IsEditing = false;
        Cedula = string.Empty;
        Name = string.Empty;
        Password = string.Empty;
        IsPasswordVisible = false;
        Role = UserRole.Cashier;
        // Model A (S3): a brand-new Manager/Cashier starts without close permissions unless Admin grants them.
        CanCloseCashDrawer = false;
        CanCloseDailySales = false;
        IsActive = true;
    }

    [RelayCommand]
    private async Task SaveUserAsync()
    {
        UserModalError = null;

        if (string.IsNullOrWhiteSpace(Cedula) || string.IsNullOrWhiteSpace(Name))
        {
            UserModalError = "Usuario y Nombre son obligatorios.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(Password) && Password.Trim().Length < 8)
        {
            UserModalError = "La contraseña personalizada debe tener al menos 8 caracteres.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(Password) && !Password.Any(char.IsLetter))
        {
            UserModalError = "La contraseña personalizada debe incluir al menos una letra.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(Password) && !Password.Any(char.IsDigit))
        {
            UserModalError = "La contraseña personalizada debe incluir al menos un número.";
            return;
        }

        if (IsEditing && SelectedUser != null)
        {
            bool isMainAdmin = SelectedUser.Cedula == "V-00000000" || SelectedUser.Name == "Admin";
            if (isMainAdmin && !IsActive)
            {
                UserModalError = "El Administrador principal del sistema no se puede desactivar.";
                return;
            }

            if (_userSession.CurrentUser != null && SelectedUser.Id == _userSession.CurrentUser.Id && !IsActive)
            {
                UserModalError = "No puedes desactivar tu propia cuenta actualmente en sesión.";
                return;
            }
        }

        IsUserSaving = true;
        try
        {
            if (IsEditing && SelectedUser != null)
            {
                bool isMainAdmin = SelectedUser.Cedula == "V-00000000" || SelectedUser.Name == "Admin";
                var updateDto = new UpdateUserDto
                {
                    Cedula = Cedula.Trim(),
                    Name = Name.Trim(),
                    Password = string.IsNullOrWhiteSpace(Password) ? null : Password.Trim(),
                    Role = Role,
                    IsActive = isMainAdmin ? true : IsActive,
                    CanCloseCashDrawer = CanCloseCashDrawer,
                    CanCloseDailySales = CanCloseDailySales
                };
                await _userService.UpdateUserAsync(SelectedUser.Id, updateDto);
            }
            else
            {
                var createDto = new CreateUserDto
                {
                    Cedula = Cedula.Trim(),
                    Name = Name.Trim(),
                    Password = string.IsNullOrWhiteSpace(Password) ? null : Password.Trim(),
                    Role = Role,
                    CanCloseCashDrawer = CanCloseCashDrawer,
                    CanCloseDailySales = CanCloseDailySales
                };
                await _userService.CreateUserAsync(createDto);
            }

            IsUserModalOpen = false;
            ResetForm();
            SelectedUser = null;
            await LoadUsersAsync();
            ShowToast("Usuario guardado correctamente.");
        }
        catch (Exception ex)
        {
            UserModalError = $"Error: {ex.Message}";
        }
        finally
        {
            IsUserSaving = false;
        }
    }

    [RelayCommand]
    private async Task ToggleActiveUserAsync(UserDto? user)
    {
        var target = user ?? SelectedUser;
        if (target == null) return;

        try
        {
            if (target.IsActive)
            {
                if (target.Cedula == "V-00000000" || target.Name == "Admin")
                {
                    StatusMessage = "El Administrador principal del sistema no se puede desactivar.";
                    if (_dialogService != null) _dialogService.ShowWarning("Operación No Permitida", StatusMessage);
                    return;
                }

                if (_userSession.CurrentUser != null && target.Id == _userSession.CurrentUser.Id)
                {
                    StatusMessage = "No puedes desactivar tu propia cuenta actualmente en sesión.";
                    if (_dialogService != null) _dialogService.ShowWarning("Operación No Permitida", StatusMessage);
                    return;
                }

                await _userService.SoftDeleteUserAsync(target.Id);
                StatusMessage = $"Usuario '{target.Name}' desactivado correctamente.";
            }
            else
            {
                await _userService.ReactivateUserAsync(target.Id);
                StatusMessage = $"Usuario '{target.Name}' reactivado correctamente.";
            }

            IsUserModalOpen = false;
            ResetForm();
            await LoadUsersAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
        }
    }
}
