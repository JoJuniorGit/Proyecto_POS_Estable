using System.Collections.Generic;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public interface IUserService
{
    Task<LoginResultDto?> LoginAsync(string cedula, string password);
    /// <summary>
    /// Validates the session against /api/auth/me. When <paramref name="sessionToRefresh"/> is
    /// supplied, the returned profile is applied to it (Model A S3: restored close-permission
    /// flags survive restart). Parameterless callers keep the legacy validity check.
    /// </summary>
    Task<bool> CheckSessionStatusAsync(UserSession? sessionToRefresh = null);
    Task<bool> ChangePasswordAsync(string cedula, string currentPassword, string newPassword);
    Task<List<UserDto>> GetUsersAsync();
    Task<UserDto?> CreateUserAsync(CreateUserDto dto);
    Task<UserDto?> UpdateUserAsync(int id, UpdateUserDto dto);
    Task<bool> SoftDeleteUserAsync(int id);
    Task<bool> ReactivateUserAsync(int id);
}
