using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Core.DTOs;

namespace Desktop.Client.Services;

public class UserService : IUserService
{
    private readonly HttpClient _httpClient;

    public UserService(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<LoginResultDto?> LoginAsync(string cedula, string password)
    {
        if (_httpClient.BaseAddress != null && _httpClient.BaseAddress.Scheme == "http" && !_httpClient.BaseAddress.IsLoopback)
        {
            throw new System.Exception("Por seguridad, no se puede iniciar sesión sobre una conexión HTTP insegura. Configure el servidor para usar HTTPS.");
        }

        var response = await _httpClient.PostAsJsonAsync("api/auth/login", new LoginRequest { Cedula = cedula, Password = password });
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            try
            {
                var body = await response.Content.ReadAsStringAsync();
                var err = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(body);
                if (err != null && err.TryGetValue("requiresPasswordChange", out var requiresChange) &&
                    requiresChange.ValueKind == System.Text.Json.JsonValueKind.True)
                {
                    string msg = err.TryGetValue("message", out var messageValue)
                        ? messageValue.ToString() ?? string.Empty
                        : "Debe cambiar su contraseña antes de continuar.";
                    return new LoginResultDto { RequiresPasswordChange = true, Message = msg };
                }
            }
            catch { }
        }

        if (!response.IsSuccessStatusCode)
        {
            string msg = await ExtractErrorMessageAsync(response, "Error al iniciar sesión.");
            throw new System.Exception(msg);
        }

        return await response.Content.ReadFromJsonAsync<LoginResultDto>();
    }

    public async Task<bool> CheckSessionStatusAsync(UserSession? sessionToRefresh = null)
    {
        try
        {
            var response = await _httpClient.GetAsync("api/auth/me");
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            // Model A (S3): tras un restore JWT los flags de cierre por usuario no viajan en el
            // token; el perfil de /me los restaura en la sesión sin tocar la validez del chequeo.
            if (sessionToRefresh != null)
            {
                try
                {
                    var profile = await response.Content.ReadFromJsonAsync<UserDto>();
                    if (profile != null)
                    {
                        sessionToRefresh.ApplyProfile(profile);
                    }
                }
                catch
                {
                    // Cuerpo sin perfil legible: la sesión sigue siendo válida (comportamiento legacy).
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ChangePasswordAsync(string cedula, string currentPassword, string newPassword)
    {
        var response = await _httpClient.PostAsJsonAsync("api/auth/change-password", new ChangePasswordRequest
        {
            Cedula = cedula,
            CurrentPassword = currentPassword,
            NewPassword = newPassword
        });
        if (!response.IsSuccessStatusCode)
        {
            string msg = await ExtractErrorMessageAsync(response, "No se pudo cambiar la contraseña.");
            throw new System.Exception(msg);
        }
        return true;
    }

    private static async Task<string> ExtractErrorMessageAsync(
        HttpResponseMessage response,
        string fallback,
        bool treatUnauthorizedAsInvalidCredentials = true)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && treatUnauthorizedAsInvalidCredentials)
        {
            return "Cédula o contraseña incorrecta.";
        }
        if (response.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
        {
            return "El servidor backend no está disponible o la conexión fue interrumpida.";
        }

        try
        {
            if (response.Content != null)
            {
                var body = await response.Content.ReadAsStringAsync();
                if (!string.IsNullOrWhiteSpace(body) &&
                    !body.Contains("<html", StringComparison.OrdinalIgnoreCase))
                {
                    var parsed = ApiErrorParser.FromBody(body, fallback);
                    if (!string.Equals(parsed, body, StringComparison.Ordinal))
                    {
                        return parsed;
                    }

                    var trimmed = body.TrimStart();
                    if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[') && body.Length < 300)
                    {
                        return body;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Core.Logging.ClientStateLogger.LogError($"Error extracting error message in UserService: {ex.Message}", nameof(UserService));
        }

        return fallback;
    }

    public async Task<List<UserDto>> GetUsersAsync()
    {
        using var response = await _httpClient.GetAsync("api/users");
        if (!response.IsSuccessStatusCode)
        {
            string message = await ExtractErrorMessageAsync(
                response,
                "No se pudieron cargar los usuarios.",
                treatUnauthorizedAsInvalidCredentials: false);
            Core.Logging.ClientStateLogger.LogError(message, nameof(UserService));
            throw new InvalidOperationException(message);
        }

        return await response.Content.ReadFromJsonAsync<List<UserDto>>() ?? new List<UserDto>();
    }

    public async Task<UserDto?> CreateUserAsync(CreateUserDto dto)
    {
        var response = await _httpClient.PostAsJsonAsync("api/users", dto);
        if (!response.IsSuccessStatusCode)
        {
            string msg = await ExtractErrorMessageAsync(
                response,
                "Error al crear usuario.",
                treatUnauthorizedAsInvalidCredentials: false);
            throw new System.Exception(msg);
        }
        return await response.Content.ReadFromJsonAsync<UserDto>();
    }

    public async Task<UserDto?> UpdateUserAsync(int id, UpdateUserDto dto)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/users/{id}", dto);
        if (!response.IsSuccessStatusCode)
        {
            string msg = await ExtractErrorMessageAsync(
                response,
                "Error al actualizar usuario.",
                treatUnauthorizedAsInvalidCredentials: false);
            throw new System.Exception(msg);
        }
        return await response.Content.ReadFromJsonAsync<UserDto>();
    }

    public async Task<bool> SoftDeleteUserAsync(int id)
    {
        var response = await _httpClient.DeleteAsync($"api/users/{id}");
        if (!response.IsSuccessStatusCode)
        {
            string msg = await ExtractErrorMessageAsync(
                response,
                "Error al desactivar usuario.",
                treatUnauthorizedAsInvalidCredentials: false);
            throw new System.Exception(msg);
        }
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> ReactivateUserAsync(int id)
    {
        var response = await _httpClient.PostAsync($"api/users/{id}/reactivate", null);
        if (!response.IsSuccessStatusCode)
        {
            string msg = await ExtractErrorMessageAsync(
                response,
                "Error al reactivar usuario.",
                treatUnauthorizedAsInvalidCredentials: false);
            throw new System.Exception(msg);
        }
        return response.IsSuccessStatusCode;
    }
}
