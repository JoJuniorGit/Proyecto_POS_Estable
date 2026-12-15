using System.ComponentModel.DataAnnotations;
using Core.Entities;

namespace Core.DTOs;

public class LoginRequest
{
    [Required]
    public string Cedula { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Plataforma de origen ("Web" o "Desktop"). Permite diferenciar el canal de entrega del token (Cookies vs Bearer).
    /// </summary>
    public string? Platform { get; set; }
}

public class ChangePasswordRequest
{
    [Required]
    public string Cedula { get; set; } = string.Empty;

    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    public string NewPassword { get; set; } = string.Empty;
}

public class LoginResultDto
{
    public UserDto? User { get; set; }
    public bool RequiresPasswordChange { get; set; }
    public string? Message { get; set; }
    public string? Token { get; set; }
}

public class UserDto
{
    public int Id { get; set; }
    public string Cedula { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public UserRole Role { get; set; }
    public bool IsActive { get; set; }
    public bool CanDirectOverrideManualPrice { get; set; }

    // Model A (S3): always true for Admin, always false for Driver after normalization.
    public bool CanCloseCashDrawer { get; set; }
    public bool CanCloseDailySales { get; set; }

    public static UserDto FromEntity(User user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return new UserDto
        {
            Id = user.Id,
            Cedula = user.Cedula,
            Name = string.IsNullOrWhiteSpace(user.Name) ? user.FullName : user.Name,
            Role = user.Role,
            IsActive = user.IsActive,
            CanCloseCashDrawer = NormalizeClosePermission(user.Role, user.CanCloseCashDrawer),
            CanCloseDailySales = NormalizeClosePermission(user.Role, user.CanCloseDailySales)
        };
    }

    // Single normalization rule shared by every read path (Model A, S3): the persisted flag
    // is only authoritative for Manager/Cashier accounts.
    public static bool NormalizeClosePermission(UserRole role, bool persistedValue)
        => role switch
        {
            UserRole.Admin => true,
            UserRole.Driver => false,
            _ => persistedValue
        };
}

public class CreateUserDto
{
    [Required]
    public string Cedula { get; set; } = string.Empty;

    [Required]
    public string Name { get; set; } = string.Empty;

    public string? Password { get; set; }

    public UserRole Role { get; set; } = UserRole.Cashier;

    // Model A (S3): granted by Admin at creation; ignored (forced) for Admin/Driver roles.
    public bool CanCloseCashDrawer { get; set; }
    public bool CanCloseDailySales { get; set; }
}

public class UpdateUserDto
{
    [Required]
    public string Cedula { get; set; } = string.Empty;

    [Required]
    public string Name { get; set; } = string.Empty;

    public string? Password { get; set; }

    public UserRole? Role { get; set; }

    public bool? IsActive { get; set; }

    // Model A (S3): nullable so partial updates that omit a flag preserve the stored value.
    public bool? CanCloseCashDrawer { get; set; }
    public bool? CanCloseDailySales { get; set; }
}

public class UserCreatedDto : UserDto
{
    public string? TemporaryPassword { get; set; }
    public bool MustChangePassword { get; set; }
}

public class ResetTemporaryPasswordResponseDto
{
    public int UserId { get; set; }
    public string TemporaryPassword { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

