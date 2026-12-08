using Core.DTOs;
using Desktop.Client.Sync;

namespace Desktop.Client.Services;

/// <summary>
/// Lectura offline del árbol de categorías (handoff 04-A). Las mutaciones siguen yendo al hub:
/// crear/editar/borrar categorías es una operación de administración y requiere conexión.
/// </summary>
public sealed class LocalFirstCategoryService : ICategoryService
{
    private readonly ICategoryService _inner;
    private readonly ILocalStore _store;

    public LocalFirstCategoryService(ICategoryService inner, ILocalStore store)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(store);
        _inner = inner;
        _store = store;
    }

    public async Task<List<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.GetCategoriesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (OfflineFallback.ShouldFallback(exception, cancellationToken))
        {
            var state = await _store.GetSnapshotStateAsync(cancellationToken).ConfigureAwait(false);
            if (!state.HasSnapshot)
            {
                throw;
            }

            Core.Logging.ClientStateLogger.LogWarning(
                $"[OFFLINE] GetCategories: el hub no responde ({exception.Message}); se usa el catálogo local.",
                nameof(LocalFirstCategoryService));
            return await _store.GetCategoriesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<CategoryDto> CreateAsync(CreateCategoryRequestDto request, CancellationToken cancellationToken = default)
        => _inner.CreateAsync(request, cancellationToken);

    public Task<CategoryDto> UpdateAsync(int id, UpdateCategoryRequestDto request, CancellationToken cancellationToken = default)
        => _inner.UpdateAsync(id, request, cancellationToken);

    public Task DeleteAsync(int id, CancellationToken cancellationToken = default)
        => _inner.DeleteAsync(id, cancellationToken);
}
