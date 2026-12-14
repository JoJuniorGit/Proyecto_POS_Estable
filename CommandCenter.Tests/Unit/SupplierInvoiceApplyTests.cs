using CommandCenter.Tests.Builders;
using Core.Common;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class SupplierInvoiceApplyTests
{
    [Fact]
    public async Task ConfirmAsync_AppliesOnlyApprovedResolvedLines()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var approvedProduct = CreateProduct("APPLY-APPROVED", 4m, 5m, 20m);
        var rejectedProduct = CreateProduct("APPLY-REJECTED", 7m, 8m, 15m);
        var invoice = await AddInvoiceAsync(
            context,
            CreateLine(approvedProduct, 2m, 9m),
            CreateLine(rejectedProduct, 3m, 12m),
            CreateLine(null, 4m, 15m, SupplierInvoiceLineStatus.Conflict));
        var lines = invoice.Lines.OrderBy(line => line.Id).ToArray();

        var result = await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(lines[0].Id, true, null, null),
            new ConfirmLineDto(lines[1].Id, false, null, null),
            new ConfirmLineDto(lines[2].Id, true, null, null)
        }));

        var savedApproved = await context.Products.SingleAsync(product => product.Id == approvedProduct.Id);
        var savedRejected = await context.Products.SingleAsync(product => product.Id == rejectedProduct.Id);
        Assert.Equal(nameof(SupplierInvoiceStatus.Applied), result.Status);
        Assert.Equal(5.4286m, savedApproved.CostPriceUSD);
        Assert.Equal(7m, savedApproved.StockQuantity);
        Assert.Equal(7m, savedRejected.CostPriceUSD);
        Assert.Equal(8m, savedRejected.StockQuantity);
        Assert.Equal(1, await context.StockMovements.CountAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WithConversionFactor_DividesUnitCostAndMultipliesStock()
    {
        // 8.165: producto facturado por caja (P.U. 12 por caja de 2 unidades): el factor divide el
        // costo unitario aplicado al producto y multiplica la cantidad que entra a stock; el
        // documento conserva lo emitido por el proveedor (auditoría).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-FACTOR", 4m, 10m, 20m);
        var line = CreateLine(product, 5m, 12m);
        line.UnitCostDocument = 12m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, ConversionFactor: 2m)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        // WAC: (10 * 4 + 10 * 6) / 20 = 5.
        Assert.Equal(5m, savedProduct.CostPriceUSD);
        Assert.Equal(20m, savedProduct.StockQuantity);
        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal(10m, movement.QuantityChange);
        var persistedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        Assert.Equal(2m, persistedLine.ConversionFactor);
        Assert.Equal(12m, persistedLine.UnitCostDocument);
        Assert.Equal(5m, persistedLine.Quantity);
        Assert.Equal(6m, persistedLine.UnitCostUSD);
    }

    [Fact]
    public async Task ConfirmAsync_WithConversionFactorInBsS_NormalizesDividedCostWithSnapshotRate()
    {
        // 8.165: en Bs.S el costo dividido por el factor se renormaliza con el snapshot de la
        // factura (Currency/AppliedRate), nunca con una tasa vigente.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-FACTOR-BSS", 1m, 0m, 30m);
        var line = CreateLine(product, 3m, 1200m);
        line.UnitCostDocument = 1200m;
        line.UnitCostUSD = 3m;
        var invoice = await AddInvoiceAsync(context, CurrencyCodes.BsS, 400m, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, ConversionFactor: 3m)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        // 1200 / 3 = 400 Bs.S por unidad -> 1 USD con la tasa del documento (400).
        Assert.Equal(1m, savedProduct.CostPriceUSD);
        Assert.Equal(9m, savedProduct.StockQuantity);
    }

    [Fact]
    public async Task ConfirmAsync_RejectsZeroUnitCostWithoutApplyingChanges()
    {
        // Lote 7: una línea promocional/errónea en $0 no puede borrar costo y precios del producto.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-ZERO-COST", 4m, 6m, 20m);
        var line = CreateLine(product, 1m, 0m);
        line.UnitCostDocument = 0m;
        var invoice = await AddInvoiceAsync(context, line);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null)
            })));

        Assert.Contains("greater than zero", exception.Message, StringComparison.OrdinalIgnoreCase);
        var savedProduct = await context.Products.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == product.Id);
        var savedInvoice = await context.SupplierInvoices.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == invoice.Id);
        Assert.Equal(4m, savedProduct.CostPriceUSD);
        Assert.Equal(6m, savedProduct.StockQuantity);
        Assert.Equal(SupplierInvoiceStatus.Draft, savedInvoice.Status);
        Assert.Empty(await context.StockMovements.ToListAsync());
    }

    // S7 (#4+#17 backend): a staged $0 cost is not rejected up-front; the reviewer's positive
    // correction is applied first and only the post-correction cost must be positive.
    [Fact]
    public async Task ConfirmAsync_ZeroStagedCost_SucceedsWithPositiveCorrection()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-ZERO-CORRECTED", 4m, 6m, 20m);
        var line = CreateLine(product, 2m, 0m);
        line.UnitCostDocument = 0m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, UnitCostDocument: 15.00m)
        }));

        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        var savedProduct = await context.Products.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(15.00m, savedLine.UnitCostDocument);
        Assert.Equal(15.00m, savedLine.UnitCostUSD);
        // WAC: (6 * 4 + 2 * 15) / 8 = 6.75.
        Assert.Equal(6.75m, savedProduct.CostPriceUSD);
        Assert.Equal(8m, savedProduct.StockQuantity);
        var savedInvoice = await context.SupplierInvoices.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Applied, savedInvoice.Status);
    }

    [Fact]
    public async Task ConfirmAsync_ZeroStagedCost_WithoutCorrection_StillRejected()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-ZERO-UNCORRECTED", 4m, 6m, 20m);
        var line = CreateLine(product, 1m, 0m);
        line.UnitCostDocument = 0m;
        var invoice = await AddInvoiceAsync(context, line);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null)
            })));

        Assert.Contains("greater than zero", exception.Message, StringComparison.OrdinalIgnoreCase);
        var savedInvoice = await context.SupplierInvoices.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Draft, savedInvoice.Status);
        Assert.Empty(await context.StockMovements.ToListAsync());
    }

    [Fact]
    public async Task ConfirmAsync_UsesWeightedAverageCostForExistingStock()
    {
        // Lote 7: 100 @ $10 + 10 @ $20 = $10.9091 (4 decimales, AwayFromZero).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-WAC", 10m, 100m, 20m);
        var line = CreateLine(product, 10m, 20m);
        line.UnitCostDocument = 20m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(10.9091m, savedProduct.CostPriceUSD);
        Assert.Equal(110m, savedProduct.StockQuantity);
    }

    [Fact]
    public async Task ConfirmAsync_SharedStockVariant_AddsConvertedQuantityAndParentBaseCost()
    {
        // Lote 7: 5 packs x factor 6 = +30 unidades base del padre; el costo del movimiento y del
        // padre se divide por el factor de la variante (12 / 6 = 2).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var parent = CreateProduct("APPLY-SHARED-PARENT", 2m, 10m, 20m);
        parent.IsGroupHeader = true;
        parent.IsStockShared = true;
        parent.HasIndependentPricing = false;
        var variant = CreateProduct("APPLY-SHARED-VARIANT", 12m, 0m, 20m);
        variant.ParentProduct = parent;
        variant.ConversionFactor = 6m;
        context.Products.AddRange(parent, variant);
        await context.SaveChangesAsync();

        var line = CreateLine(variant, 5m, 12m);
        line.UnitCostDocument = 12m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedParent = await context.Products.SingleAsync(candidate => candidate.Id == parent.Id);
        var savedVariant = await context.Products.SingleAsync(candidate => candidate.Id == variant.Id);
        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal(40m, savedParent.StockQuantity);
        Assert.Equal(2m, savedParent.CostPriceUSD);
        Assert.Equal(2m, savedParent.Cost);
        Assert.Equal(2m, savedVariant.CostPriceUSD);
        Assert.Equal(2m, savedVariant.Cost);
        Assert.Equal(30m, movement.QuantityChange);
        Assert.Equal(2m, movement.UnitCostUSD);
        // El precio compartido y el costo base por unidad del padre se propagan a la variante.
        Assert.Equal(savedParent.PriceRetailUSD, savedVariant.PriceRetailUSD);
    }

    [Fact]
    public async Task ConfirmAsync_SharedStockVariantWithIndependentPricing_UpdatesParentWacAndVariantPackCost()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var parent = CreateProduct("APPLY-SHARED-IND-PARENT", 2m, 10m, 20m);
        parent.IsGroupHeader = true;
        parent.IsStockShared = true;
        parent.HasIndependentPricing = true;
        var variant = CreateProduct("APPLY-SHARED-IND-VARIANT", 10m, 0m, 25m);
        variant.ParentProduct = parent;
        variant.ConversionFactor = 6m;
        context.Products.AddRange(parent, variant);
        await context.SaveChangesAsync();

        var line = CreateLine(variant, 5m, 12m);
        line.UnitCostDocument = 12m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedParent = await context.Products.SingleAsync(candidate => candidate.Id == parent.Id);
        var savedVariant = await context.Products.SingleAsync(candidate => candidate.Id == variant.Id);
        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal(40m, savedParent.StockQuantity);
        Assert.Equal(2m, savedParent.CostPriceUSD);
        Assert.Equal(12m, savedVariant.CostPriceUSD);
        Assert.Equal(12m, savedVariant.Cost);
        Assert.Equal(15m, savedVariant.PriceRetailUSD);
        Assert.NotEqual(savedParent.PriceRetailUSD, savedVariant.PriceRetailUSD);
        Assert.Equal(30m, movement.QuantityChange);
        Assert.Equal(2m, movement.UnitCostUSD);
    }

    [Fact]
    public async Task ConfirmAsync_SharedStockParentDirectReceive_PropagatesPricesAndBaseCostToVariants()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var parent = CreateProduct("APPLY-SHARED-DIRECT-PARENT", 2m, 10m, 20m);
        parent.IsGroupHeader = true;
        parent.IsStockShared = true;
        parent.HasIndependentPricing = false;
        var variant = CreateProduct("APPLY-SHARED-DIRECT-VARIANT", 2m, 0m, 20m);
        variant.ParentProduct = parent;
        variant.ConversionFactor = 6m;
        context.Products.AddRange(parent, variant);
        await context.SaveChangesAsync();

        var line = CreateLine(parent, 10m, 4m);
        line.UnitCostDocument = 4m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedParent = await context.Products.SingleAsync(candidate => candidate.Id == parent.Id);
        var savedVariant = await context.Products.SingleAsync(candidate => candidate.Id == variant.Id);
        Assert.Equal(20m, savedParent.StockQuantity);
        Assert.Equal(3m, savedParent.CostPriceUSD);
        Assert.Equal(3m, savedParent.Cost);
        Assert.Equal(3m, savedVariant.CostPriceUSD);
        Assert.Equal(3m, savedVariant.Cost);
        Assert.Equal(savedParent.PriceRetailUSD, savedVariant.PriceRetailUSD);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    public async Task ConfirmAsync_RejectsNonInventoriableProducts(
        bool isCashAdvance,
        bool isGroupHeader,
        bool isStockShared,
        bool hasIndependentPricing)
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-NON-INVENTORIABLE", 4m, 0m, 20m);
        product.IsCashAdvance = isCashAdvance;
        product.IsGroupHeader = isGroupHeader;
        product.IsStockShared = isStockShared;
        product.HasIndependentPricing = hasIndependentPricing;
        var line = CreateLine(product, 1m, 5m);
        var invoice = await AddInvoiceAsync(context, line);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null)
            })));

        var savedInvoice = await context.SupplierInvoices.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Draft, savedInvoice.Status);
        Assert.Empty(await context.StockMovements.ToListAsync());
    }

    [Fact]
    public async Task ConfirmAsync_RejectsNonPositiveConversionFactorWithoutApplyingChanges()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-FACTOR-REJECT");
        using var contextScope = context;
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, ConversionFactor: 0m)
            })));

        Assert.Equal(
            "The conversion factor must be positive (0 < factor <= 10000). (Parameter 'confirmation')",
            exception.Message);
        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    [Fact]
    public async Task ConfirmAsync_RemembersConversionFactorBySupplierAndProduct()
    {
        // 8.166: el factor confirmado se recuerda por proveedor+producto para las próximas facturas.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-REMEMBER", 4m, 0m, 20m);
        var line = CreateLine(product, 5m, 12m);
        line.UnitCostDocument = 12m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, ConversionFactor: 12m)
        }));

        var remembered = await context.SupplierProductFactors.SingleAsync();
        Assert.Equal(invoice.SupplierId, remembered.SupplierId);
        Assert.Equal(product.Id, remembered.ProductId);
        Assert.Equal(12m, remembered.ConversionFactor);
    }

    [Fact]
    public async Task ConfirmAsync_UpdatesRememberedFactorWhenInvoicingChangesBackToOne()
    {
        // 8.166: volver a 1 (cambio de facturación) actualiza lo recordado sin crear una fila nueva.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-REMEMBER-RESET", 4m, 0m, 20m);
        context.Products.Add(product);
        await context.SaveChangesAsync();
        var line = CreateLine(product, 5m, 12m);
        line.UnitCostDocument = 12m;
        var invoice = await AddInvoiceAsync(context, line);
        context.SupplierProductFactors.Add(new SupplierProductFactor
        {
            SupplierId = invoice.SupplierId,
            ProductId = product.Id,
            ConversionFactor = 12m
        });
        await context.SaveChangesAsync();

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, ConversionFactor: 1m)
        }));

        var remembered = await context.SupplierProductFactors.SingleAsync();
        Assert.Equal(1m, remembered.ConversionFactor);
    }

    [Fact]
    public async Task ConfirmAsync_DoesNotRememberFactorOneWithoutPreviousRecord()
    {
        // 8.166: confirmar 1 sin registro previo no crea filas de ruido.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-NO-NOISE", 4m, 0m, 20m);
        var line = CreateLine(product, 5m, 12m);
        line.UnitCostDocument = 12m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, ConversionFactor: 1m)
        }));

        Assert.Empty(await context.SupplierProductFactors.ToListAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WithNullConversionFactor_KeepsLineFactorAndRemembersIt()
    {
        // 8.166: null significa "sin cambio": clientes que no envían el campo no pisan el factor
        // prefijado (recordado).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-KEEP", 4m, 0m, 20m);
        var line = CreateLine(product, 4m, 12m);
        line.UnitCostDocument = 12m;
        line.ConversionFactor = 4m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(3m, savedProduct.CostPriceUSD);
        Assert.Equal(16m, savedProduct.StockQuantity);
        var remembered = await context.SupplierProductFactors.SingleAsync();
        Assert.Equal(4m, remembered.ConversionFactor);
    }

    [Fact]
    public async Task ConfirmAsync_RemembersSupplierInvoiceCurrency()
    {
        // 8.167: al confirmar, el proveedor recuerda la moneda facturada para prefijarla después.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var supplier = new Supplier
        {
            CommercialName = "Currency Supplier",
            NormalizedCommercialName = "CURRENCY SUPPLIER"
        };
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();
        var product = CreateProduct("APPLY-CURRENCY", 4m, 0m, 20m);
        context.Products.Add(product);
        await context.SaveChangesAsync();
        var line = CreateLine(product, 1m, 400m);
        line.UnitCostDocument = 400m;
        var invoice = new SupplierInvoice
        {
            Supplier = supplier,
            Status = SupplierInvoiceStatus.Draft,
            Currency = CurrencyCodes.BsS,
            AppliedRate = 400m,
            Lines = new List<SupplierInvoiceLine> { line }
        };
        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedSupplier = await context.Suppliers.SingleAsync(candidate => candidate.Id == supplier.Id);
        Assert.Equal(CurrencyCodes.BsS, savedSupplier.InvoiceCurrency);
    }

    [Fact]
    public async Task ConfirmAsync_DescendingProductOrder_AppliesIdenticalEffectsInAscendingLockOrder()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var lowerProduct = CreateProduct("APPLY-ORDER-LOW", 2m, 10m, 15m);
        var higherProduct = CreateProduct("APPLY-ORDER-HIGH", 5m, 20m, 25m);
        // Productos persistidos primero para fijar sus Ids; la primera línea apunta al de Id mayor
        // (inserción descendente por ResolvedProductId: el orden AB-BA que origina el hallazgo).
        context.Products.AddRange(lowerProduct, higherProduct);
        await context.SaveChangesAsync();
        var invoice = await AddInvoiceAsync(
            context,
            CreateLine(higherProduct, 3m, 11m),
            CreateLine(lowerProduct, 7m, 6m));
        var lines = invoice.Lines.OrderBy(line => line.Id).ToArray();
        Assert.True(lines[0].ResolvedProductId > lines[1].ResolvedProductId);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(lines[0].Id, true, null, null),
            new ConfirmLineDto(lines[1].Id, true, null, null)
        }));

        var savedLower = await context.Products.SingleAsync(product => product.Id == lowerProduct.Id);
        var savedHigher = await context.Products.SingleAsync(product => product.Id == higherProduct.Id);
        Assert.Equal(3.6471m, savedLower.CostPriceUSD);
        Assert.Equal(17m, savedLower.StockQuantity);
        Assert.Equal(5.7826m, savedHigher.CostPriceUSD);
        Assert.Equal(23m, savedHigher.StockQuantity);

        var movements = await context.StockMovements.OrderBy(movement => movement.Id).ToListAsync();
        Assert.Equal(2, movements.Count);
        Assert.Contains(movements, movement => movement.ProductId == lowerProduct.Id && movement.QuantityChange == 7m);
        Assert.Contains(movements, movement => movement.ProductId == higherProduct.Id && movement.QuantityChange == 3m);
        // Solo cambia el orden de locks: el primer movimiento es el del producto de Id menor.
        Assert.Equal(lowerProduct.Id, movements[0].ProductId);
        Assert.Equal(higherProduct.Id, movements[1].ProductId);

        var savedInvoice = await context.SupplierInvoices.SingleAsync(candidate => candidate.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Applied, savedInvoice.Status);
    }

    [Fact]
    public async Task ConfirmAsync_UsesRetailMarginUnlessIndependentWholesaleIsEnabled()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var retailOnlyProduct = CreateProduct("APPLY-RETAIL", 2m, 1m, 10m);
        retailOnlyProduct.ProfitMarginWholesale = 5m;
        var independentWholesaleProduct = CreateProduct("APPLY-WHOLESALE", 2m, 1m, 12m);
        independentWholesaleProduct.HasWholesale = true;
        independentWholesaleProduct.ProfitMarginWholesale = 45m;
        var invoice = await AddInvoiceAsync(
            context,
            CreateLine(retailOnlyProduct, 1m, 4m),
            CreateLine(independentWholesaleProduct, 1m, 3m));
        var lines = invoice.Lines.OrderBy(line => line.Id).ToArray();

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(lines[0].Id, true, 33m, null),
            new ConfirmLineDto(lines[1].Id, true, 20m, null)
        }));

        var savedRetailOnly = await context.Products.SingleAsync(product => product.Id == retailOnlyProduct.Id);
        var savedWholesale = await context.Products.SingleAsync(product => product.Id == independentWholesaleProduct.Id);
        Assert.Equal(33m, savedRetailOnly.ProfitMarginRetail);
        Assert.Equal(33m, savedRetailOnly.ProfitMarginWholesale);
        Assert.Equal(savedRetailOnly.PriceRetailUSD, savedRetailOnly.PriceWholesaleUSD);
        Assert.Equal(20m, savedWholesale.ProfitMarginRetail);
        Assert.Equal(45m, savedWholesale.ProfitMarginWholesale);
    }

    [Fact]
    public async Task ConfirmAsync_RecordsMarginOverridesAndUsesRoundPriceUp()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-ROUND", 2m, 3m, 10m);
        product.HasWholesale = true;
        product.ProfitMarginWholesale = 5m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1.5m, 1.01m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, 20.1m, 10.2m)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        Assert.Equal(20.1m, savedLine.MarginRetailOverride);
        Assert.Equal(10.2m, savedLine.MarginWholesaleOverride);
        Assert.Equal(20.1m, savedProduct.ProfitMarginRetail);
        Assert.Equal(10.2m, savedProduct.ProfitMarginWholesale);
        Assert.Equal(PricingCalculator.RoundPriceUp(1.01m * (1m + 20.1m / 100m)), savedProduct.PriceRetailUSD);
        Assert.Equal(PricingCalculator.RoundPriceUp(1.01m * (1m + 10.2m / 100m)), savedProduct.PriceWholesaleUSD);
        Assert.Equal(savedProduct.PriceRetailUSD, savedProduct.PriceUSD);
    }

    [Fact]
    public async Task ConfirmAsync_IncrementsStockAndWritesMovementForActingUser()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var user = new Mock<ICurrentUserService>();
        user.Setup(currentUser => currentUser.UserId).Returns("supplier-invoice-user");
        var service = CreateService(context, user.Object);
        var product = CreateProduct("APPLY-STOCK", 3m, 4m, 25m);
        product.Cost = 91m;
        product.PriceBsS = 123.45m;
        product.LastConversionRate = 36.5m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 2.5m, 3.5m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal(6.5m, savedProduct.StockQuantity);
        Assert.Equal(3.1923m, savedProduct.Cost);
        Assert.Equal(123.45m, savedProduct.PriceBsS);
        Assert.Equal(36.5m, savedProduct.LastConversionRate);
        Assert.Equal(product.Id, movement.ProductId);
        Assert.Equal(2.5m, movement.QuantityChange);
        Assert.Equal(6.5m, movement.NewStockLevel);
        Assert.Equal($"Supplier invoice {invoice.Id} applied", movement.Reason);
        Assert.Equal("supplier-invoice-user", movement.UserId);
    }

    [Fact]
    public async Task ConfirmAsync_EvictsProductCacheKeysAndSyncsLegacyCostProperty()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        using var memoryCache = new Microsoft.Extensions.Caching.Memory.MemoryCache(
            new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var service = CreateService(context, memoryCache: memoryCache);
        var product = CreateProduct("Abc-123", 4m, 2m, 25m);
        product.Cost = 99m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 3m, 7.25m));
        var line = Assert.Single(invoice.Lines);

        memoryCache.Set("product_quick_Abc-123", new object());
        memoryCache.Set("product_quick_ABC-123", new object());

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(5.95m, savedProduct.CostPriceUSD);
        Assert.Equal(5.95m, savedProduct.Cost);
        Assert.False(memoryCache.TryGetValue("product_quick_Abc-123", out _));
        Assert.False(memoryCache.TryGetValue("product_quick_ABC-123", out _));
    }

    [Fact]
    public async Task ConfirmAsync_RejectsNumericValuesExceedingUpperBound()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-OVERFLOW-GUARD");
        using var contextScope = context;
        var service = CreateService(context);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, 100_001m, null)
            })));

        await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, Quantity: 1_000_000_001m)
            })));

        await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, UnitCostDocument: 1_000_000_001m)
            })));

        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    [Fact]
    public async Task ConfirmAsync_UpsertsSupplierCodeAliasForApprovedLine()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-ALIAS", 4m, 5m, 20m);
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 2m, 9m, supplierCode: "XYZ-9"));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var alias = await context.SupplierProductCodes.SingleAsync();
        Assert.Equal(invoice.SupplierId, alias.SupplierId);
        Assert.Equal("XYZ-9", alias.Code);
        Assert.Equal(product.Id, alias.ProductId);
    }

    [Fact]
    public async Task ConfirmAsync_UpdatesExistingAliasToConfirmedProduct()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var confirmedProduct = CreateProduct("APPLY-ALIAS-NEW", 4m, 5m, 20m);
        var previousProduct = CreateProduct("APPLY-ALIAS-OLD", 3m, 4m, 15m);
        context.Products.AddRange(confirmedProduct, previousProduct);
        await context.SaveChangesAsync();
        var invoice = await AddInvoiceAsync(
            context,
            CreateLine(confirmedProduct, 2m, 9m, supplierCode: "XYZ-8"));
        var line = Assert.Single(invoice.Lines);
        context.SupplierProductCodes.Add(new SupplierProductCode
        {
            SupplierId = invoice.SupplierId,
            ProductId = previousProduct.Id,
            Code = "XYZ-8"
        });
        await context.SaveChangesAsync();

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var alias = await context.SupplierProductCodes.SingleAsync();
        Assert.Equal(confirmedProduct.Id, alias.ProductId);
    }

    [Fact]
    public async Task ConfirmAsync_DoesNotWriteAliasWhenSupplierCodeIsMissing()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-NO-ALIAS", 4m, 5m, 20m);
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 2m, 9m, supplierCode: null));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        Assert.Empty(await context.SupplierProductCodes.ToListAsync());
    }

    [Fact]
    public async Task ConfirmAsync_AppliesCorrectionsAndClearsCorrectedFieldConfidences()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-CORRECTION", 4m, 6m, 20m);
        var line = CreateLine(product, 2m, 9m);
        line.Name = "OCR NAME";
        line.UnitCostDocument = 9m;
        line.OcrNameConfidence = 41.5m;
        line.OcrQuantityConfidence = 63.2m;
        line.OcrUnitCostConfidence = 78.9m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, "  Corrected name  ", 3.5m, 12.25m)
        }));

        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        var movement = await context.StockMovements.SingleAsync();
        Assert.Equal("Corrected name", savedLine.Name);
        Assert.Equal(3.5m, savedLine.Quantity);
        Assert.Equal(12.25m, savedLine.UnitCostDocument);
        Assert.Equal(12.25m, savedLine.UnitCostUSD);
        Assert.Null(savedLine.OcrNameConfidence);
        Assert.Null(savedLine.OcrQuantityConfidence);
        Assert.Null(savedLine.OcrUnitCostConfidence);
        Assert.Equal(7.0395m, savedProduct.CostPriceUSD);
        Assert.Equal(9.5m, savedProduct.StockQuantity);
        Assert.Equal(3.5m, movement.QuantityChange);
    }

    [Fact]
    public async Task ConfirmAsync_NormalizesCorrectedBsSCostWithInvoiceSnapshotRate()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-CORRECTION-SNAPSHOT", 4m, 6m, 20m);
        // La tasa "vigente"/del producto difiere del snapshot: la corrección debe usar la de la factura.
        product.LastConversionRate = 50m;
        var line = CreateLine(product, 1m, 10m);
        line.UnitCostDocument = 365m;
        line.OcrUnitCostConfidence = 30m;
        var invoice = await AddInvoiceAsync(context, CurrencyCodes.BsS, 36.5m, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, UnitCostDocument: 730m)
        }));

        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(730m, savedLine.UnitCostDocument);
        Assert.Equal(20m, savedLine.UnitCostUSD);
        Assert.Equal(6.2857m, savedProduct.CostPriceUSD);
        Assert.Null(savedLine.OcrUnitCostConfidence);
        Assert.Equal(1m, savedLine.Quantity);
    }

    [Fact]
    public async Task ConfirmAsync_KeepsUncorrectedFieldConfidences()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-CORRECTION-KEEP", 4m, 6m, 20m);
        var line = CreateLine(product, 2m, 9m);
        line.Name = "OCR NAME";
        line.UnitCostDocument = 9m;
        line.OcrNameConfidence = 41.5m;
        line.OcrQuantityConfidence = 63.2m;
        line.OcrUnitCostConfidence = 78.9m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null, Name: "Corrected name")
        }));

        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        Assert.Equal("Corrected name", savedLine.Name);
        Assert.Null(savedLine.OcrNameConfidence);
        Assert.Equal(63.2m, savedLine.OcrQuantityConfidence);
        Assert.Equal(78.9m, savedLine.OcrUnitCostConfidence);
        Assert.Equal(2m, savedLine.Quantity);
        Assert.Equal(9m, savedLine.UnitCostDocument);
        Assert.Equal(9m, savedLine.UnitCostUSD);
    }

    [Fact]
    public async Task ConfirmAsync_WithoutCorrectionsKeepsLineValuesAndConfidences()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-CORRECTION-NONE", 4m, 6m, 20m);
        var line = CreateLine(product, 2m, 9m);
        line.Name = "OCR NAME";
        line.UnitCostDocument = 9m;
        line.OcrNameConfidence = 41.5m;
        line.OcrQuantityConfidence = 63.2m;
        line.OcrUnitCostConfidence = 78.9m;
        var invoice = await AddInvoiceAsync(context, line);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(new[]
        {
            new ConfirmLineDto(line.Id, true, null, null)
        }));

        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal("OCR NAME", savedLine.Name);
        Assert.Equal(2m, savedLine.Quantity);
        Assert.Equal(9m, savedLine.UnitCostDocument);
        Assert.Equal(9m, savedLine.UnitCostUSD);
        Assert.Equal(41.5m, savedLine.OcrNameConfidence);
        Assert.Equal(63.2m, savedLine.OcrQuantityConfidence);
        Assert.Equal(78.9m, savedLine.OcrUnitCostConfidence);
        Assert.Equal(5.25m, savedProduct.CostPriceUSD);
        Assert.Equal(8m, savedProduct.StockQuantity);
    }

    [Fact]
    public async Task ConfirmAsync_RejectsBlankCorrectedNameWithoutApplyingChanges()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-CORRECTION-BLANK");
        using var contextScope = context;
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, "   ", null, null)
            })));

        Assert.Equal("The corrected product name cannot be blank.", exception.Message);
        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    [Fact]
    public async Task ConfirmAsync_RejectsCorrectedNameLongerThan100Characters()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-CORRECTION-LONG");
        using var contextScope = context;
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, new string('x', 101), null, null)
            })));

        Assert.Equal("The corrected product name cannot exceed 100 characters.", exception.Message);
        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    [Fact]
    public async Task ConfirmAsync_RejectsNegativeCorrectedQuantityWithoutApplyingChanges()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-CORRECTION-QTY");
        using var contextScope = context;
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, null, -1m, null)
            })));

        Assert.Equal("The corrected quantity cannot be negative.", exception.Message);
        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    [Fact]
    public async Task ConfirmAsync_RejectsNegativeCorrectedUnitCostWithoutApplyingChanges()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-CORRECTION-COST");
        using var contextScope = context;
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(new[]
            {
                new ConfirmLineDto(line.Id, true, null, null, null, null, -0.01m)
            })));

        Assert.Equal("The corrected unit cost cannot be negative.", exception.Message);
        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    // ---------------------------------------------------------------------------------------------
    // 8.182-T3 (S7): regla de redondeo en la confirmación de facturas.
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task ConfirmAsync_WithExactMathRoundingRule_KeepsCurrentPricesAndMargins()
    {
        // Regresión S7: ExactMath (explícito) es el flujo vigente: precios matemáticos con techo
        // RoundPriceUp y márgenes del revisor intactos (sin margen efectivo reescrito).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-EXACT", 0m, 0m, 50m);
        product.HasWholesale = true;
        product.ProfitMarginWholesale = 40m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, 50m, 40m) },
            RoundingRule: RoundingRuleType.ExactMath));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(15.00m, savedProduct.PriceRetailUSD);
        Assert.Equal(14.00m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(savedProduct.PriceRetailUSD, savedProduct.PriceUSD);
        Assert.Equal(50m, savedProduct.ProfitMarginRetail);
        Assert.Equal(40m, savedProduct.ProfitMarginWholesale);
        Assert.Equal(50m, savedProduct.ProfitPercentage);
        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        Assert.Equal(15.00m, savedLine.SuggestedRetailPriceUSD);
        Assert.Equal(14.00m, savedLine.SuggestedWholesalePriceUSD);
    }

    [Fact]
    public async Task ConfirmAsync_WithPsychologicalRounding_RoundsChannelsAndKeepsReviewerMargins()
    {
        // S7 / 8.183 (R3): la regla mueve ambos canales a la escalera psicológica (15.00 → 14.99;
        // 14.00 → 13.99) y los márgenes persistidos siguen siendo los DEL REVISOR (50 / 40): el
        // margen efectivo del redondeo no se persiste (raíz del Efecto Trinquete).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-PSY", 0m, 0m, 50m);
        product.HasWholesale = true;
        product.ProfitMarginWholesale = 40m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, 50m, 40m) },
            RoundingRule: RoundingRuleType.UsdPsychological));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(14.99m, savedProduct.PriceRetailUSD);
        Assert.Equal(13.99m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(savedProduct.PriceRetailUSD, savedProduct.PriceUSD);
        Assert.Equal(50m, savedProduct.ProfitMarginRetail);
        Assert.Equal(40m, savedProduct.ProfitMarginWholesale);
        // Legacy: ProfitPercentage espeja el margen retail del revisor.
        Assert.Equal(50m, savedProduct.ProfitPercentage);
        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        Assert.Equal(14.99m, savedLine.SuggestedRetailPriceUSD);
        Assert.Equal(13.99m, savedLine.SuggestedWholesalePriceUSD);
    }

    [Fact]
    public async Task ConfirmAsync_WithPsychologicalRounding_LowersWholesaleToPreviousStepOnCollision()
    {
        // S7 salvaguarda / 8.183 (R3): ambos canales redondean a 11.99; el Mayor baja al escalón .95
        // (11.95, > costo) sin tocar los márgenes del revisor (20 / 20).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-SALVAGE", 0m, 0m, 20m);
        product.HasWholesale = true;
        product.ProfitMarginWholesale = 20m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, 20m, 20m) },
            RoundingRule: RoundingRuleType.UsdPsychological));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(11.99m, savedProduct.PriceRetailUSD);
        Assert.Equal(11.95m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(20m, savedProduct.ProfitMarginRetail);
        Assert.Equal(20m, savedProduct.ProfitMarginWholesale);
        Assert.Equal(20m, savedProduct.ProfitPercentage);
    }

    [Fact]
    public async Task ConfirmAsync_WithPsychologicalRounding_KeepsReviewerMarginsWhenSalvageLowersUnmovedWholesale()
    {
        // S7 / 8.183 (R3): la salvaguarda puede mover el Mayor aunque la regla no lo haya movido
        // (12.25 ya era un escalón); los precios se ajustan pero los márgenes del revisor (23 / 22.5)
        // se conservan verbatim.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-SALVAGE-UNMOVED", 0m, 0m, 23m);
        product.HasWholesale = true;
        product.ProfitMarginWholesale = 22.5m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, 23m, 22.5m) },
            RoundingRule: RoundingRuleType.UsdPsychological));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        // Detal: 12.30 → 12.25 (movido). Mayor: 12.25 sin mover, pero colisiona → baja a 11.99.
        Assert.Equal(12.25m, savedProduct.PriceRetailUSD);
        Assert.Equal(11.99m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(23m, savedProduct.ProfitMarginRetail);
        Assert.Equal(22.5m, savedProduct.ProfitMarginWholesale);
        Assert.Equal(23m, savedProduct.ProfitPercentage);
    }

    [Fact]
    public async Task ConfirmAsync_WithPsychologicalRounding_DegradesToUnroundedPricesWhenGuardFallsBelowCost()
    {
        // S7 degradación: 15.10×1.01 = 15.251 → 15.26 matemático → 15.25 psicológico; el escalón
        // inferior del Mayor (14.99) queda bajo el costo (15.10): la línea entera degrada a los
        // matemáticos y los márgenes del revisor quedan intactos.
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-DEGRADE", 0m, 0m, 1m);
        product.HasWholesale = true;
        product.ProfitMarginWholesale = 1m;
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 15.10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, 1m, 1m) },
            RoundingRule: RoundingRuleType.UsdPsychological));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(15.26m, savedProduct.PriceRetailUSD);
        Assert.Equal(15.26m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(1m, savedProduct.ProfitMarginRetail);
        Assert.Equal(1m, savedProduct.ProfitMarginWholesale);
        Assert.Equal(1m, savedProduct.ProfitPercentage);
    }

    [Fact]
    public async Task ConfirmAsync_WithPsychologicalRoundingOnRetailOnlyProduct_MirrorsRoundedPriceWithoutSalvage()
    {
        // Producto sin mayor habilitado: el precio al mayor es espejo del detal redondeado y la
        // salvaguarda NO interviene (la igualdad es el invariante del espejo, no una colisión).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-MIRROR", 0m, 0m, 10m);
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, null, null) },
            RoundingRule: RoundingRuleType.UsdPsychological));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        // 10×1.10 = 11.00 → 10.99 en ambos canales; 8.183 (R3): los márgenes del catálogo (10 / 10)
        // se conservan verbatim — el efectivo (9.90) no se persiste.
        Assert.Equal(10.99m, savedProduct.PriceRetailUSD);
        Assert.Equal(10.99m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(10m, savedProduct.ProfitMarginRetail);
        Assert.Equal(10m, savedProduct.ProfitMarginWholesale);
    }

    [Fact]
    public async Task ConfirmAsync_WithPsychologicalRoundingWithoutMovement_KeepsMarginsIntact()
    {
        // Regla sin efecto: 10×1.099 = 10.99 ya está en la escalera psicológica; el precio no se mueve
        // y el margen del revisor queda intacto (sin reescritura de margen efectivo).
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context);
        var product = CreateProduct("APPLY-RULE-NO-MOVE", 0m, 0m, 9.9m);
        var invoice = await AddInvoiceAsync(context, CreateLine(product, 1m, 10m));
        var line = Assert.Single(invoice.Lines);

        await service.ConfirmAsync(invoice.Id, new ConfirmSupplierInvoiceRequestDto(
            new[] { new ConfirmLineDto(line.Id, true, null, null) },
            RoundingRule: RoundingRuleType.UsdPsychological));

        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        Assert.Equal(10.99m, savedProduct.PriceRetailUSD);
        Assert.Equal(10.99m, savedProduct.PriceWholesaleUSD);
        Assert.Equal(9.9m, savedProduct.ProfitMarginRetail);
        Assert.Equal(9.9m, savedProduct.ProfitMarginWholesale);
        Assert.Equal(9.9m, savedProduct.ProfitPercentage);
    }

    [Theory]
    [InlineData(RoundingRuleType.VesCashFriendlyInteger)]
    [InlineData(RoundingRuleType.VesCashFriendlyStep5)]
    [InlineData(RoundingRuleType.VesCashFriendlyStep10)]
    public async Task ConfirmAsync_WithVesRoundingRule_RejectsRequestWithoutApplyingChanges(RoundingRuleType rule)
    {
        // S7 v1: las reglas VES (Bs.S) no se soportan en el confirm; se rechazan explícitamente en
        // vez de ignorarlas en silencio.
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync($"APPLY-VES-{rule}");
        using var contextScope = context;
        var service = CreateService(context);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(
                new[] { new ConfirmLineDto(line.Id, true, null, null) },
                RoundingRule: rule)));

        Assert.Contains("not supported", exception.Message, StringComparison.Ordinal);
        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    [Fact]
    public async Task ConfirmAsync_WithUnknownRoundingRule_RejectsRequestWithoutApplyingChanges()
    {
        var (context, product, line, invoice) = await ArrangeCorrectionTestAsync("APPLY-RULE-UNKNOWN");
        using var contextScope = context;
        var service = CreateService(context);

        await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(
                new[] { new ConfirmLineDto(line.Id, true, null, null) },
                RoundingRule: (RoundingRuleType)99)));

        await AssertNoApplySideEffectsAsync(context, product, line);
    }

    private static async Task<(InventoryDbContext Context, Product Product, SupplierInvoiceLine Line, SupplierInvoice Invoice)> ArrangeCorrectionTestAsync(string sku)
    {
        var context = TestDatabaseFactory.CreateInventoryDbContext();
        var product = CreateProduct(sku, 4m, 6m, 20m);
        var line = CreateLine(product, 2m, 9m);
        line.Name = "OCR NAME";
        line.UnitCostDocument = 9m;
        line.OcrNameConfidence = 41.5m;
        line.OcrQuantityConfidence = 63.2m;
        line.OcrUnitCostConfidence = 78.9m;
        var invoice = await AddInvoiceAsync(context, line);
        return (context, product, line, invoice);
    }

    private static async Task AssertNoApplySideEffectsAsync(
        InventoryDbContext context,
        Product product,
        SupplierInvoiceLine line)
    {
        var savedProduct = await context.Products.SingleAsync(candidate => candidate.Id == product.Id);
        var savedLine = await context.SupplierInvoiceLines.SingleAsync(candidate => candidate.Id == line.Id);
        var savedInvoice = await context.SupplierInvoices.SingleAsync(candidate => candidate.Id == line.SupplierInvoiceId);
        Assert.Equal(4m, savedProduct.CostPriceUSD);
        Assert.Equal(6m, savedProduct.StockQuantity);
        Assert.Equal("OCR NAME", savedLine.Name);
        Assert.Equal(2m, savedLine.Quantity);
        Assert.Equal(9m, savedLine.UnitCostDocument);
        Assert.Equal(9m, savedLine.UnitCostUSD);
        Assert.Equal(SupplierInvoiceStatus.Draft, savedInvoice.Status);
        Assert.Empty(await context.StockMovements.ToListAsync());
    }

    [Fact]
    public async Task ConfirmAsync_WithRateOutsideOfficialTolerance_RejectsBeforeApplying()
    {
        using var context = TestDatabaseFactory.CreateInventoryDbContext();
        var service = CreateService(context, rateProvider: new FixedRateProvider(50m));
        var product = CreateProduct("APPLY-RATE-ANCHOR", 4m, 10m, 20m);
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var line = CreateLine(product, 1m, 100m);
        line.UnitCostDocument = 100m;
        var invoice = await AddInvoiceAsync(context, CurrencyCodes.BsS, 50m, line);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.ConfirmAsync(
            invoice.Id,
            new ConfirmSupplierInvoiceRequestDto(
                new[] { new ConfirmLineDto(line.Id, true, null, null) },
                AppliedRate: 80m)));

        Assert.Contains("tasa", exception.Message, StringComparison.OrdinalIgnoreCase);
        var persisted = await context.SupplierInvoices
            .AsNoTracking()
            .SingleAsync(candidate => candidate.Id == invoice.Id);
        Assert.Equal(SupplierInvoiceStatus.Draft, persisted.Status);
    }

    private static SupplierInvoiceService CreateService(
        InventoryDbContext context,
        ICurrentUserService? currentUser = null,
        Microsoft.Extensions.Caching.Memory.IMemoryCache? memoryCache = null,
        ITodayExchangeRateProvider? rateProvider = null)
    {
        var settings = Mock.Of<ISystemSettingsService>();
        var similaritySearch = Mock.Of<ISupplierProductSimilaritySearch>();
        currentUser ??= Mock.Of<ICurrentUserService>();
        return new SupplierInvoiceService(
            context,
            settings,
            similaritySearch,
            currentUser,
            Mock.Of<IProductManagementService>(),
            memoryCache,
            rateProvider: rateProvider);
    }

    private sealed class FixedRateProvider : ITodayExchangeRateProvider
    {
        private readonly decimal _rate;

        public FixedRateProvider(decimal rate)
        {
            _rate = rate;
        }

        public Task<decimal> GetEffectiveTodayRateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_rate);
    }

    private static async Task<SupplierInvoice> AddInvoiceAsync(
        InventoryDbContext context,
        params SupplierInvoiceLine[] lines) => await AddInvoiceAsync(context, CurrencyCodes.Usd, 1m, lines);

    private static async Task<SupplierInvoice> AddInvoiceAsync(
        InventoryDbContext context,
        string currency,
        decimal appliedRate,
        params SupplierInvoiceLine[] lines)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var supplier = new Supplier
        {
            CommercialName = $"Apply Test Supplier {suffix}",
            NormalizedCommercialName = $"APPLY TEST SUPPLIER {suffix}"
        };
        var invoice = new SupplierInvoice
        {
            Supplier = supplier,
            Status = SupplierInvoiceStatus.Draft,
            Currency = currency,
            AppliedRate = appliedRate,
            Lines = new List<SupplierInvoiceLine>(lines)
        };

        context.SupplierInvoices.Add(invoice);
        await context.SaveChangesAsync();
        return invoice;
    }

    private static Product CreateProduct(string sku, decimal cost, decimal stock, decimal retailMargin) => new()
    {
        Name = sku,
        SKU = sku,
        CostPriceUSD = cost,
        Cost = 91m,
        ProfitMarginRetail = retailMargin,
        ProfitMarginWholesale = retailMargin,
        ProfitPercentage = retailMargin,
        PriceUSD = 20m,
        PriceRetailUSD = 20m,
        PriceWholesaleUSD = 18m,
        PriceBsS = 123.45m,
        LastConversionRate = 36.5m,
        StockQuantity = stock
    };

    private static SupplierInvoiceLine CreateLine(
        Product? product,
        decimal quantity,
        decimal unitCost,
        SupplierInvoiceLineStatus status = SupplierInvoiceLineStatus.Update,
        string? supplierCode = null) => new()
    {
        SupplierCode = supplierCode,
        Quantity = quantity,
        UnitCostUSD = unitCost,
        Status = status,
        ResolvedProduct = product,
        MatchMethod = product is null ? MatchMethod.None : MatchMethod.Barcode
    };
}
