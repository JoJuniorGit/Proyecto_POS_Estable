using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;

namespace Sales.Module.Services;

/// <summary>
/// Single source of truth for the internal, non-fiscal invoice consecutive. PostgreSQL uses the
/// <c>factura_number_seq</c> sequence (atomic across instances, but subject to gaps on transaction
/// rollbacks because PostgreSQL sequences are non-transactional); other providers use the max
/// persisted invoice as a test/fallback path. Sales, cash advances and exchange invoices share
/// this helper so numbering cannot diverge. Gapless fiscal numbering belongs to
/// <c>FiscalNumberSequences</c> (see <c>docs/architecture/rfc-fiscal-snat-2026-00093.md</c> §3.1).
/// </summary>
internal static class InvoiceNumberGenerator
{
    internal static async Task<int> GenerateNextAsync(
        SalesDbContext context,
        CancellationToken cancellationToken = default)
    {
        if (context.Database.IsNpgsql())
        {
            var nextVal = await context.Database
                .SqlQueryRaw<long>("SELECT nextval('factura_number_seq') AS \"Value\"")
                .FirstOrDefaultAsync(cancellationToken);
            return (int)nextVal;
        }

        var lastInvoice = await context.Sales
            .Where(s => s.InvoiceNumber.HasValue)
            .MaxAsync(s => (int?)s.InvoiceNumber, cancellationToken);
        return (lastInvoice ?? 0) + 1;
    }
}
