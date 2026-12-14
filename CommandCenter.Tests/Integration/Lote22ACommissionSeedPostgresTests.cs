using System;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Startup;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CommandCenter.Tests.Integration;

/// <summary>
/// Lote 22A (S4): contra el esquema real (indice unico PaymentMethodId + EffectiveFromUtc, cadena de
/// migraciones aplicada), un reinicio posterior a la desactivacion de una regla por defecto no debe
/// insertar una regla activa nueva ni tocar la fila inactiva. Requiere el carril PostgreSQL real.
/// </summary>
[Trait("Category", "RequiresDocker")]
[Collection(PostgresRealCollection.Name)]
public class Lote22ACommissionSeedPostgresTests
{
    private const string DebitCardName = "Tarjeta de Débito (TDD)";

    [Fact]
    public async Task SeedAfterDeactivation_DoesNotInsertNewRuleAndKeepsInactiveRow()
    {
        await using var database = await IsolatedPostgresDatabase.CreateAsync(applyMigrations: true);

        int debitMethodId;
        DateTime deactivatedOnUtc;
        await using (var seedContext = database.CreateSalesDbContext())
        {
            DatabaseInitializer.EnsureP0CommissionAndOperatingExpenseDefaults(seedContext);

            var debit = seedContext.PaymentMethods.Single(method => method.Name == DebitCardName);
            debitMethodId = debit.Id;

            var seededRule = Assert.Single(
                seedContext.PaymentMethodFeeRules.Where(rule => rule.PaymentMethodId == debitMethodId));
            Assert.True(seededRule.IsActive);

            // The admin deactivated the default on an earlier day; a later restart used to consider
            // the row "not current" and insert a fresh active rule for the new date.
            deactivatedOnUtc = DateTime.UtcNow.Date.AddDays(-1);
            seededRule.IsActive = false;
            seededRule.EffectiveFromUtc = deactivatedOnUtc;
            await seedContext.SaveChangesAsync();
        }

        await using (var restartContext = database.CreateSalesDbContext())
        {
            DatabaseInitializer.EnsureP0CommissionAndOperatingExpenseDefaults(restartContext);
        }

        await using var verifyContext = database.CreateSalesDbContext();
        var persistedRules = await verifyContext.PaymentMethodFeeRules
            .AsNoTracking()
            .Where(rule => rule.PaymentMethodId == debitMethodId)
            .ToListAsync();

        var inactiveRule = Assert.Single(persistedRules);
        Assert.False(inactiveRule.IsActive);
        Assert.Equal(deactivatedOnUtc, inactiveRule.EffectiveFromUtc);
    }
}
