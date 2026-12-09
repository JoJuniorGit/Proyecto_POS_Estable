using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Desktop.Client.Sync;

namespace Desktop.Client.Services;

public class PaymentService : IPaymentService
{
    private readonly HttpClient _httpClient;
    private readonly ILocalStore? _localStore;
    private IEnumerable<PaymentMethodDto>? _activeMethodsCache;

    public PaymentService(HttpClient httpClient, ILocalStore? localStore = null)
    {
        _httpClient = httpClient;
        _localStore = localStore;
    }

    public async Task<IEnumerable<PaymentMethodDto>> GetActiveMethodsAsync()
    {
        // Use local cache to mitigate network latency as requested
        if (_activeMethodsCache != null)
        {
            return _activeMethodsCache;
        }

        try
        {
            var response = await _httpClient.GetAsync("api/PaymentMethods/active");
            response.EnsureSuccessStatusCode();
            var methods = await response.Content.ReadFromJsonAsync<IEnumerable<PaymentMethodDto>>();

            _activeMethodsCache = methods ?? new List<PaymentMethodDto>();
            await TryCacheAsync(_activeMethodsCache).ConfigureAwait(false);
            return _activeMethodsCache;
        }
        catch (System.Exception exception) when (_localStore is not null && OfflineFallback.IsTransportFailure(exception))
        {
            // 04-B: cobrar offline exige los métodos de pago de la última lectura online.
            var cached = await _localStore!.GetCachedPaymentMethodsAsync().ConfigureAwait(false);
            if (cached.Count == 0)
            {
                throw;
            }

            _activeMethodsCache = cached;
            Core.Logging.ClientStateLogger.LogWarning(
                "[OFFLINE] GetActiveMethods: el hub no responde; se usan los métodos de pago cacheados.",
                nameof(PaymentService));
            return cached;
        }
    }

    private async Task TryCacheAsync(IEnumerable<PaymentMethodDto> methods)
    {
        if (_localStore is null)
        {
            return;
        }

        try
        {
            await _localStore.SavePaymentMethodsAsync(methods.ToList()).ConfigureAwait(false);
        }
        catch (System.Exception exception)
        {
            // La caché es una ayuda offline; un fallo de disco no bloquea el cobro online.
            Core.Logging.ClientStateLogger.LogError(
                $"No se pudieron cachear los métodos de pago: {exception.Message}",
                nameof(PaymentService));
        }
    }

    public async Task<IEnumerable<PaymentMethodDto>> GetAllMethodsAsync()
    {
        var response = await _httpClient.GetAsync("api/PaymentMethods");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IEnumerable<PaymentMethodDto>>() ?? new List<PaymentMethodDto>();
    }

    public async Task<PaymentMethodDto> CreateAsync(PaymentMethodDto method)
    {
        var response = await _httpClient.PostAsJsonAsync("api/PaymentMethods", method);
        response.EnsureSuccessStatusCode();

        // Invalidate cache
        _activeMethodsCache = null;

        return await response.Content.ReadFromJsonAsync<PaymentMethodDto>() ?? method;
    }

    public async Task<PaymentMethodDto> UpdateAsync(PaymentMethodDto method)
    {
        var response = await _httpClient.PutAsJsonAsync($"api/PaymentMethods/{method.Id}", method);
        response.EnsureSuccessStatusCode();

        // Invalidate cache
        _activeMethodsCache = null;

        return await response.Content.ReadFromJsonAsync<PaymentMethodDto>() ?? method;
    }

    public async Task DeleteAsync(int id)
    {
        var response = await _httpClient.DeleteAsync($"api/PaymentMethods/{id}");
        response.EnsureSuccessStatusCode();

        // Invalidate cache
        _activeMethodsCache = null;
    }

    public void InvalidateCache()
    {
        _activeMethodsCache = null;
    }
}
