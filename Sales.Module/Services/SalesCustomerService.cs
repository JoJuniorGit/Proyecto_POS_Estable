using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Sales.Module.Data;
using Sales.Module.Entities;

namespace Sales.Module.Services;

/// <summary>
/// 8.206 (split de SalesService): catálogo de clientes y cliente por defecto. Las mutaciones que
/// tocan una venta (UpdateSaleCustomerAsync) permanecen en SalesService.
/// </summary>
internal sealed class SalesCustomerService
{
    private const string DefaultCustomerCacheKey = "default_customer_cache";

    // Lote 20: bounded scan for the "recent customers" shortcut; the 3 most recent distinct
    // customers are always inside the latest sales block.
    private const int RecentCustomersScanLimit = 200;

    private readonly SalesDbContext _context;
    private readonly IMemoryCache? _cache;
    private readonly ILogger? _logger;

    public SalesCustomerService(SalesDbContext context, IMemoryCache? cache, ILogger? logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _cache = cache;
        _logger = logger;
    }

    // Dirección opcional (S3/S6): mismo invariante trim que el resto de campos de texto del
    // contacto; vacío/solo-espacios normaliza a null y el exceso sobre 300 se rechaza.
    private static string? NormalizeOptionalAddress(string? address)
    {
        if (address is null)
            return null;

        var trimmed = address.Trim();
        if (trimmed.Length > 300)
            throw new ArgumentException("La dirección no puede exceder 300 caracteres.");

        return trimmed.Length == 0 ? null : trimmed;
    }

    public async Task<CustomerDto> GetDefaultCustomerAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        try
        {
            if (_cache != null && _cache.TryGetValue(DefaultCustomerCacheKey, out CustomerDto? cachedCustomer) && cachedCustomer != null)
            {
                return cachedCustomer;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] Fallo al leer el cliente por defecto desde la caché; se consulta a la base de datos.");
        }

        var defaultCustomer = await _context.Customers
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.IsDefault, cancellationToken)
            ?? await _context.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == 1, cancellationToken);

        if (defaultCustomer == null) throw new KeyNotFoundException("Cliente por defecto no encontrado.");

        var dto = new CustomerDto
        {
            Id = defaultCustomer.Id,
            CedulaOrRif = defaultCustomer.CedulaOrRif,
            Name = defaultCustomer.Name,
            Phone = defaultCustomer.Phone,
            Address = defaultCustomer.Address,
            CreditLimitUSD = defaultCustomer.CreditLimitUSD,
            IsActive = defaultCustomer.IsActive,
            IsDefault = defaultCustomer.IsDefault
        };

        try
        {
            _cache?.Set(DefaultCustomerCacheKey, dto, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1),
                Size = 1
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[SalesService] Fallo al escribir el cliente por defecto en la caché.");
        }

        return dto;
    }

    public async Task<(IEnumerable<CustomerDto> Items, int TotalCount)> GetCustomersAsync(
        string? query = null,
        int page = 1,
        int pageSize = 20,
        bool recentOnly = false,
        System.Threading.CancellationToken cancellationToken = default,
        bool? isActive = null)
    {
        if (recentOnly)
        {
            // Lote 20: acota el escaneo a las ventas más recientes en lugar de agrupar todo el
            // historial; los 3 clientes distintos más recientes siempre están en ese bloque.
            var recentSales = await _context.Sales
                .AsNoTracking()
                .Where(s => s.CustomerId.HasValue)
                .OrderByDescending(s => s.Date)
                .ThenByDescending(s => s.Id)
                .Take(RecentCustomersScanLimit)
                .Select(s => s.CustomerId!.Value)
                .ToListAsync(cancellationToken);

            var recentCustomerIds = recentSales
                .Distinct()
                .Take(3)
                .ToList();

            var recentCustomers = await _context.Customers
                .AsNoTracking()
                .Where(c => recentCustomerIds.Contains(c.Id))
                .ToListAsync(cancellationToken);

            if (recentCustomers.Count < 3)
            {
                var existingIds = recentCustomers.Select(c => c.Id).ToList();
                var additional = await _context.Customers
                    .AsNoTracking()
                    .Where(c => !existingIds.Contains(c.Id))
                    .OrderByDescending(c => c.Id)
                    .Take(3 - recentCustomers.Count)
                    .ToListAsync(cancellationToken);
                recentCustomers.AddRange(additional);
            }

            var ordered = recentCustomerIds
                .Select(id => recentCustomers.FirstOrDefault(c => c.Id == id))
                .Where(c => c != null)
                .Concat(recentCustomers.Where(c => !recentCustomerIds.Contains(c.Id)))
                .DistinctBy(c => c!.Id)
                .Take(3)
                .Select(c => new CustomerDto
                {
                    Id = c!.Id,
                    CedulaOrRif = c.CedulaOrRif,
                    Name = c.Name,
                    Phone = c.Phone,
                    Address = c.Address,
                    CreditLimitUSD = c.CreditLimitUSD,
                    IsActive = c.IsActive,
                    IsDefault = c.IsDefault
                })
                .ToList();

            return (ordered, ordered.Count);
        }

        var q = _context.Customers.AsNoTracking().AsQueryable();

        if (isActive.HasValue)
        {
            q = q.Where(c => c.IsActive == isActive.Value);
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var term = query.Trim();
            if (_context.Database.IsNpgsql())
            {
                var pattern = $"%{term}%";
                q = q.Where(c => EF.Functions.ILike(c.Name, pattern) || EF.Functions.ILike(c.CedulaOrRif, pattern) || EF.Functions.ILike(c.Phone, pattern) || (c.Address != null && EF.Functions.ILike(c.Address, pattern)));
            }
            else
            {
                var lower = term.ToLower();
                q = q.Where(c => c.Name.ToLower().Contains(lower) || c.CedulaOrRif.ToLower().Contains(lower) || c.Phone.ToLower().Contains(lower) || (c.Address != null && c.Address.ToLower().Contains(lower)));
            }
        }

        int totalCount = await q.CountAsync(cancellationToken);
        page = Math.Max(1, page);
        pageSize = Math.Max(1, pageSize);

        var customers = await q
            .OrderBy(c => c.Name)
            // Lote 20: desempate estable antes de Skip/Take para clientes homónimos.
            .ThenBy(c => c.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(c => new CustomerDto
            {
                Id = c.Id,
                CedulaOrRif = c.CedulaOrRif,
                Name = c.Name,
                Phone = c.Phone,
                Address = c.Address,
                CreditLimitUSD = c.CreditLimitUSD,
                IsActive = c.IsActive,
                IsDefault = c.IsDefault
            })
            .ToListAsync(cancellationToken);

        return (customers, totalCount);
    }

    public async Task<CustomerDto> CreateCustomerAsync(CreateCustomerDto request, System.Threading.CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.CedulaOrRif) || string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Cédula/RIF y Nombre son campos obligatorios.");

        var trimmedName = request.Name.Trim();
        if (trimmedName.Length < 2 || trimmedName.Length > 50)
            throw new ArgumentException("El nombre debe tener entre 2 y 50 caracteres.");

        var normalizedCedula = request.CedulaOrRif.Trim().ToUpperInvariant();
        var exists = _context.Database.IsNpgsql()
            ? await _context.Customers.AnyAsync(c => EF.Functions.ILike(c.CedulaOrRif, normalizedCedula), cancellationToken)
            : await _context.Customers.AnyAsync(c => c.CedulaOrRif.ToUpper() == normalizedCedula, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"Ya existe un cliente registrado con la Cédula/RIF '{request.CedulaOrRif}'.");

        var customer = new Customer
        {
            CedulaOrRif = normalizedCedula,
            Name = trimmedName,
            Phone = request.Phone?.Trim() ?? string.Empty,
            Address = NormalizeOptionalAddress(request.Address),
            // 8.188: el alta de contacto NO administra crédito. La línea (habilitación, cupo,
            // plazo, gracia, notas y bloqueo) se configura después por PUT credit-profile
            // (Admin/Manager); cualquier campo crediticio del payload se descarta para todos
            // los roles, incluso Admin/Manager.
            CreditLimitUSD = 0m,
            IsActive = true
        };

        _context.Customers.Add(customer);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            throw new InvalidOperationException($"Ya existe un cliente registrado con la Cédula/RIF '{request.CedulaOrRif}'.", ex);
        }

        return new CustomerDto
        {
            Id = customer.Id,
            CedulaOrRif = customer.CedulaOrRif,
            Name = customer.Name,
            Phone = customer.Phone,
            Address = customer.Address,
            CreditLimitUSD = customer.CreditLimitUSD,
            IsActive = customer.IsActive
        };
    }

    public async Task<CustomerDto> UpdateCustomerAsync(int id, UpdateCustomerDto request, System.Threading.CancellationToken cancellationToken = default)
    {
        var customer = await _context.Customers.FindAsync(new object[] { id }, cancellationToken);
        if (customer == null)
            throw new KeyNotFoundException($"No se encontró el cliente con ID {id}.");

        if (customer.IsDefault && customer.CedulaOrRif.Equals("V-00000000", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(customer.CedulaOrRif, request.CedulaOrRif?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("No se permite cambiar la Cédula/RIF del cliente Consumidor Final.");
            }
        }

        if (string.IsNullOrWhiteSpace(request.CedulaOrRif) || string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Cédula/RIF y Nombre son campos obligatorios.");

        var trimmedName = request.Name.Trim();
        if (trimmedName.Length < 2 || trimmedName.Length > 50)
            throw new ArgumentException("El nombre debe tener entre 2 y 50 caracteres.");

        var normalizedCedula = request.CedulaOrRif.Trim().ToUpperInvariant();
        var exists = _context.Database.IsNpgsql()
            ? await _context.Customers.AnyAsync(c => c.Id != id && EF.Functions.ILike(c.CedulaOrRif, normalizedCedula), cancellationToken)
            : await _context.Customers.AnyAsync(c => c.Id != id && c.CedulaOrRif.ToUpper() == normalizedCedula, cancellationToken);
        if (exists)
            throw new InvalidOperationException($"Ya existe otro cliente registrado con la Cédula/RIF '{request.CedulaOrRif}'.");

        customer.CedulaOrRif = normalizedCedula;
        customer.Name = trimmedName;
        customer.Phone = request.Phone?.Trim() ?? string.Empty;
        // Dirección opcional: null = omitida por el cliente (se conserva la actual para no
        // romper llamadores previos); ""/solo-espacios limpia el valor a null.
        if (request.Address is not null)
        {
            customer.Address = NormalizeOptionalAddress(request.Address);
        }
        // 8.188: el contacto nunca escribe crédito, ni siquiera para Admin/Manager. El cupo
        // solicitado en el payload se descarta y la entidad conserva su línea intacta: los
        // parámetros crediticios solo cambian por UpdateCustomerCreditProfileAsync.
        // LOTE 22B (S1): el estado activo solo se aplica cuando el DTO lo trae explícito; la
        // puerta RBAC (Admin/Manager) vive en el controlador.
        if (request.IsActive.HasValue)
        {
            customer.IsActive = request.IsActive.Value;
        }

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            throw new InvalidOperationException($"Ya existe otro cliente registrado con la Cédula/RIF '{request.CedulaOrRif}'.", ex);
        }

        if (customer.IsDefault || id == 1)
        {
            _cache?.Remove(DefaultCustomerCacheKey);
        }

        return new CustomerDto
        {
            Id = customer.Id,
            CedulaOrRif = customer.CedulaOrRif,
            Name = customer.Name,
            Phone = customer.Phone,
            Address = customer.Address,
            CreditLimitUSD = customer.CreditLimitUSD,
            IsActive = customer.IsActive,
            IsDefault = customer.IsDefault
        };
    }

    public async Task DeleteCustomerAsync(int id, System.Threading.CancellationToken cancellationToken = default)
    {
        var customer = await _context.Customers.FindAsync(new object[] { id }, cancellationToken);
        if (customer == null)
            throw new KeyNotFoundException($"No se encontró el cliente con ID {id}.");

        if (customer.IsDefault || customer.CedulaOrRif.Equals("V-00000000", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("No se permite eliminar el cliente Consumidor Final predeterminado del sistema.");
        }

        // 8.188: el perfil crediticio de un cliente con cartera no se destruye jamás. Cualquier
        // obligación —abierta o cerrada (historial)— o abono registrado bloquea la eliminación;
        // el FK Restrict de Receivables/ReceivablePayments es la defensa final de la base de datos.
        bool hasReceivables = await _context.Receivables.AnyAsync(receivable => receivable.CustomerId == id, cancellationToken);
        if (hasReceivables)
        {
            throw new InvalidOperationException(
                "No se puede eliminar el cliente porque posee cuentas por cobrar (saldo o historial de cartera). El perfil crediticio y su historial se conservan.");
        }

        bool hasPortfolioPayments = await _context.ReceivablePayments.AnyAsync(payment => payment.CustomerId == id, cancellationToken);
        if (hasPortfolioPayments)
        {
            throw new InvalidOperationException(
                "No se puede eliminar el cliente porque posee abonos de cartera registrados. El historial crediticio se conserva.");
        }

        bool hasSales = await _context.Sales.AnyAsync(s => s.CustomerId == id, cancellationToken);
        if (hasSales)
        {
            throw new InvalidOperationException("No se puede eliminar el cliente porque tiene ventas o transacciones asociadas.");
        }

        _context.Customers.Remove(customer);
        await _context.SaveChangesAsync(cancellationToken);
        _cache?.Remove(DefaultCustomerCacheKey);
    }
}
