using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Exceptions;
using Sales.Module.Interfaces;

namespace Sales.Module.Services;

public sealed class ShiftOperationalLockGuard : IShiftOperationalLockGuard
{
    private readonly SalesDbContext _context;

    public ShiftOperationalLockGuard(SalesDbContext context)
    {
        _context = context;
    }

    public async Task EnsureSalesOperationsAllowedAsync(CancellationToken cancellationToken = default)
    {
        bool locked = await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(session => session.Status == CashDrawerStatus.Open)
            .AnyAsync(session => session.IsSalesLocked, cancellationToken);

        if (locked)
        {
            throw ShiftOperationalLockedException.SalesLocked();
        }
    }

    public async Task EnsureCashOperationsAllowedAsync(CancellationToken cancellationToken = default)
    {
        bool locked = await _context.CashDrawerSessions
            .AsNoTracking()
            .Where(session => session.Status == CashDrawerStatus.Open)
            .AnyAsync(session => session.IsCashOperationsLocked, cancellationToken);

        if (locked)
        {
            throw ShiftOperationalLockedException.CashLocked();
        }
    }

    public Task EnsureCashOperationsAllowedForPaymentMethodAsync(
        int? paymentMethodId,
        CancellationToken cancellationToken = default)
        => EnsureCashOperationsAllowedForPaymentMethodsAsync(
            paymentMethodId.HasValue ? new[] { paymentMethodId } : System.Array.Empty<int?>(),
            cancellationToken);

    public async Task EnsureCashOperationsAllowedForPaymentMethodsAsync(
        IEnumerable<int?> paymentMethodIds,
        CancellationToken cancellationToken = default)
    {
        if (paymentMethodIds is null)
        {
            return;
        }

        var ids = paymentMethodIds
            .Where(id => id.HasValue && id.Value > 0)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        // Credit-pocket / missing ids (<= 0) are never physical cash; an empty list is safe.
        if (ids.Count == 0)
        {
            return;
        }

        bool hasPhysicalCash = await _context.PaymentMethods
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(method => ids.Contains(method.Id) && method.IsCash)
            .AnyAsync(cancellationToken);

        if (hasPhysicalCash)
        {
            await EnsureCashOperationsAllowedAsync(cancellationToken);
        }
    }
}
