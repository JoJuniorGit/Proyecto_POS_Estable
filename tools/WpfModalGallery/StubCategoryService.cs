using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;

namespace WpfModalGallery;

internal sealed class StubCategoryService : ICategoryService
{
    private readonly List<CategoryDto> _categories;
    private int _nextId;

    public StubCategoryService(List<CategoryDto> categories)
    {
        _categories = categories;
        _nextId = categories.Count == 0 ? 1 : categories.Max(category => category.Id) + 1;
    }

    public Task<List<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new List<CategoryDto>(_categories));

    public Task<CategoryDto> CreateAsync(CreateCategoryRequestDto request, CancellationToken cancellationToken = default)
    {
        var created = new CategoryDto(_nextId++, request.Name, request.ParentCategoryId, 0, request.Name);
        _categories.Add(created);
        return Task.FromResult(created);
    }

    public Task<CategoryDto> UpdateAsync(int id, UpdateCategoryRequestDto request, CancellationToken cancellationToken = default)
    {
        var existing = _categories.FirstOrDefault(category => category.Id == id)
            ?? throw new InvalidOperationException($"Categoría {id} no encontrada.");
        var updated = existing with { Name = request.Name, ParentCategoryId = request.ParentCategoryId };
        _categories.Remove(existing);
        _categories.Add(updated);
        return Task.FromResult(updated);
    }

    public Task DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        _categories.RemoveAll(category => category.Id == id);
        return Task.CompletedTask;
    }
}
