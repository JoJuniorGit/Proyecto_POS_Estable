using System;
using System.Linq;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Data;
using Sales.Module.Entities;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S4 (#5): el barrido de mora solo evalúa clientes con obligación abierta vencida (cota conservadora:
/// DueDateUtc anterior al inicio del día siguiente local) o en SuspendedByMora. Un cliente habilitado
/// sin deuda ya no se cuenta como evaluado (era un no-op).
/// </summary>
public class CreditMoraSweepCandidateTests
{
    private static readonly DateTime FixedUtc = new(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task EvaluateOverdueAndMoraAsync_CreditEnabledCustomerWithoutReceivables_IsNotEvaluated()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = BuildCustomer(graceDays: 0);
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        var result = await new CreditService(context).EvaluateOverdueAndMoraAsync();

        Assert.Equal(0, result.EvaluatedCustomersCount);
        Assert.Equal(0, result.OverdueMaterializedCount);
        Assert.Equal(0, result.SuspendedCount);
        Assert.Equal(0, result.ReactivatedCount);
        Assert.Equal(CreditStatus.Active, await GetCustomerStatusAsync(context, customer.Id));
    }

    [Fact]
    public async Task EvaluateOverdueAndMoraAsync_PastDueOpenReceivableBeyondGrace_MaterializesAndSuspends()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = BuildCustomer(graceDays: 0);
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var receivable = await AddReceivableAsync(context, customer.Id, 100m, ReceivableStatus.Vigente, VenezuelaToday(-1));

        var result = await new CreditService(context).EvaluateOverdueAndMoraAsync();

        Assert.Equal(1, result.EvaluatedCustomersCount);
        Assert.Equal(1, result.OverdueMaterializedCount);
        Assert.Equal(1, result.SuspendedCount);
        Assert.Equal(0, result.ReactivatedCount);
        Assert.Equal(ReceivableStatus.Vencida, await GetReceivableStatusAsync(context, receivable.Id));
        Assert.Equal(CreditStatus.SuspendedByMora, await GetCustomerStatusAsync(context, customer.Id));
    }

    [Fact]
    public async Task EvaluateOverdueAndMoraAsync_SuspendedByMoraWithOpenNotOverdueReceivable_Reactivates()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = BuildCustomer(graceDays: 0, creditStatus: CreditStatus.SuspendedByMora);
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        // Vence hoy (borde exacto): abierta pero NO vencida-beyond-grace.
        var receivable = await AddReceivableAsync(context, customer.Id, 100m, ReceivableStatus.Vigente, VenezuelaToday(0));

        var result = await new CreditService(context).EvaluateOverdueAndMoraAsync();

        Assert.Equal(1, result.EvaluatedCustomersCount);
        Assert.Equal(0, result.OverdueMaterializedCount);
        Assert.Equal(0, result.SuspendedCount);
        Assert.Equal(1, result.ReactivatedCount);
        Assert.Equal(ReceivableStatus.Vigente, await GetReceivableStatusAsync(context, receivable.Id));
        Assert.Equal(CreditStatus.Active, await GetCustomerStatusAsync(context, customer.Id));
    }

    [Fact]
    public async Task EvaluateOverdueAndMoraAsync_OpenReceivableDueInFuture_IsUntouched()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = BuildCustomer(graceDays: 0);
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var receivable = await AddReceivableAsync(context, customer.Id, 100m, ReceivableStatus.Vigente, VenezuelaToday(5));

        var result = await new CreditService(context).EvaluateOverdueAndMoraAsync();

        Assert.Equal(0, result.EvaluatedCustomersCount);
        Assert.Equal(0, result.OverdueMaterializedCount);
        Assert.Equal(0, result.SuspendedCount);
        Assert.Equal(0, result.ReactivatedCount);
        Assert.Equal(ReceivableStatus.Vigente, await GetReceivableStatusAsync(context, receivable.Id));
        Assert.Equal(CreditStatus.Active, await GetCustomerStatusAsync(context, customer.Id));
    }

    [Fact]
    // Probe durable del verifier Ola 2 (#5): aísla el brazo CreditStatus — la única obligación
    // vence en el futuro (fuera de boundUtc), así que solo SuspendedByMora lo vuelve candidato.
    public async Task EvaluateOverdueAndMoraAsync_SuspendedByMoraWithOnlyFutureReceivable_Reactivates()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = BuildCustomer(graceDays: 0, creditStatus: CreditStatus.SuspendedByMora);
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        await AddReceivableAsync(context, customer.Id, 100m, ReceivableStatus.Vigente, VenezuelaToday(5));

        var result = await new CreditService(context).EvaluateOverdueAndMoraAsync();

        Assert.Equal(1, result.EvaluatedCustomersCount);
        Assert.Equal(1, result.ReactivatedCount);
        Assert.Equal(CreditStatus.Active, await GetCustomerStatusAsync(context, customer.Id));
    }

    [Fact]
    // Probe durable del verifier Ola 2 (#5): vencida ayer 20:00 hora local = hoy 00:00 UTC;
    // una cota ingenua por fecha UTC la omitiría, la cota local correcta la incluye.
    public async Task EvaluateOverdueAndMoraAsync_DueYesterdayLateLocalEvening_MaterializesAndSuspends()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = BuildCustomer(graceDays: 0);
        context.Customers.Add(customer);
        await context.SaveChangesAsync();
        var receivable = await AddReceivableAsync(context, customer.Id, 100m, ReceivableStatus.Vigente, VenezuelaToday(-1).AddHours(20));

        var result = await new CreditService(context).EvaluateOverdueAndMoraAsync();

        Assert.Equal(1, result.OverdueMaterializedCount);
        Assert.Equal(1, result.SuspendedCount);
        Assert.Equal(ReceivableStatus.Vencida, await GetReceivableStatusAsync(context, receivable.Id));
        Assert.Equal(CreditStatus.SuspendedByMora, await GetCustomerStatusAsync(context, customer.Id));
    }

    private static Customer BuildCustomer(
        int graceDays = 0,
        bool isCreditEnabled = true,
        CreditStatus creditStatus = CreditStatus.Active)
    {
        return new Customer
        {
            CedulaOrRif = "V-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = "Cliente Mora Candidate Test",
            IsCreditEnabled = isCreditEnabled,
            CreditLimitUSD = 1000m,
            PaymentTermDays = 30,
            CreditGraceDays = graceDays,
            CreditStatus = creditStatus,
            IsActive = true
        };
    }

    private static DateTime VenezuelaToday(int offsetDays)
    {
        var today = TimeZoneHelper.GetVenezuelaDate();
        return TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(today.AddDays(offsetDays).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified),
            TimeZoneHelper.GetVenezuelaTimeZone());
    }

    private static async Task<Receivable> AddReceivableAsync(
        SalesDbContext context,
        int customerId,
        decimal balanceUsd,
        ReceivableStatus status,
        DateTime dueDateUtc)
    {
        var sale = new Sale
        {
            Status = SaleStatus.Completed,
            Date = FixedUtc,
            AppliedRate = 50m,
            TotalUSD = balanceUsd,
            TotalBsS = Math.Round(balanceUsd * 50m, 2, MidpointRounding.AwayFromZero)
        };
        context.Sales.Add(sale);
        await context.SaveChangesAsync();

        var receivable = new Receivable
        {
            SaleId = sale.Id,
            CustomerId = customerId,
            OriginalUSD = balanceUsd,
            BalanceUSD = balanceUsd,
            OriginalBsS = Math.Round(balanceUsd * 50m, 2, MidpointRounding.AwayFromZero),
            HistoricalRate = 50m,
            IssuedAtUtc = FixedUtc,
            DueDateUtc = dueDateUtc,
            Status = status
        };
        context.Receivables.Add(receivable);
        await context.SaveChangesAsync();
        return receivable;
    }

    private static async Task<ReceivableStatus> GetReceivableStatusAsync(SalesDbContext context, int receivableId)
    {
        return await context.Receivables
            .AsNoTracking()
            .Where(candidate => candidate.Id == receivableId)
            .Select(candidate => candidate.Status)
            .FirstAsync();
    }

    private static async Task<CreditStatus> GetCustomerStatusAsync(SalesDbContext context, int customerId)
    {
        return await context.Customers
            .AsNoTracking()
            .Where(candidate => candidate.Id == customerId)
            .Select(candidate => candidate.CreditStatus)
            .FirstAsync();
    }
}
