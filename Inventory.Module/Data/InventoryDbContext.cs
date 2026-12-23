using Core.Common;
using Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Module.Data;

public class InventoryDbContext : DbContext
{
    public InventoryDbContext(DbContextOptions<InventoryDbContext> options) : base(options)
    {
    }

    // 01-B: el cursor de pull solo puede avanzar en orden de commit. PostgreSQL asigna la
    // secuencia (identity) al insertar; si una transacción con secuencia baja commitea tarde,
    // un cliente que ya avanzó a una secuencia mayor la perdería para siempre. Serializamos la
    // inserción del journal con un advisory lock transaccional adquirido ANTES del INSERT y
    // retenido hasta el commit: la secuencia se asigna dentro del lock, así que el orden de
    // secuencia coincide con el orden de commit. Costo: los escritores del journal se serializan
    // (volumen bajo); el resto de las escrituras no se ve afectado.
    private const long SyncJournalAdvisoryLockKey = 0x53594E434A524E4C; // "SYNCJRNL"

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (!RequiresSyncJournalLock())
        {
            return await base.SaveChangesAsync(cancellationToken);
        }

        if (Database.CurrentTransaction is not null)
        {
            await AcquireSyncJournalLockAsync(cancellationToken);
            return await base.SaveChangesAsync(cancellationToken);
        }

        // EnableRetryOnFailure(3): la transacción manual debe vivir dentro de la execution strategy.
        var strategy = Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await Database.BeginTransactionAsync(cancellationToken);
            await AcquireSyncJournalLockAsync(cancellationToken);
            var result = await base.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        });
    }

    public override int SaveChanges()
    {
        if (!RequiresSyncJournalLock())
        {
            return base.SaveChanges();
        }

        if (Database.CurrentTransaction is not null)
        {
            AcquireSyncJournalLock();
            return base.SaveChanges();
        }

        var strategy = Database.CreateExecutionStrategy();
        return strategy.Execute(() =>
        {
            using var transaction = Database.BeginTransaction();
            AcquireSyncJournalLock();
            var result = base.SaveChanges();
            transaction.Commit();
            return result;
        });
    }

    private bool RequiresSyncJournalLock()
        => Database.IsNpgsql()
           && ChangeTracker.Entries<SyncChange>().Any(entry => entry.State == EntityState.Added);

    private Task AcquireSyncJournalLockAsync(CancellationToken cancellationToken)
        => Database.ExecuteSqlRawAsync(
            $"SELECT pg_advisory_xact_lock({SyncJournalAdvisoryLockKey})",
            cancellationToken);

    private void AcquireSyncJournalLock()
        => Database.ExecuteSqlRaw($"SELECT pg_advisory_xact_lock({SyncJournalAdvisoryLockKey})");

    public DbSet<Product> Products { get; set; }
    // Handoff 02 (D5): historial append-only de precios por producto.
    public DbSet<ProductPriceVersion> ProductPriceVersions { get; set; }
    public DbSet<StockMovement> StockMovements { get; set; }
    public DbSet<StockMovementArchive> StockMovements_Archive { get; set; }
    public DbSet<StockReservation> StockReservations { get; set; }
    public DbSet<SystemSetting> SystemSettings { get; set; }
    // Handoff 01: journal de sync, dispositivos, cursores y alias local->global.
    public DbSet<SyncDevice> SyncDevices { get; set; }
    public DbSet<SyncChange> SyncChanges { get; set; }
    public DbSet<SyncEntityAlias> SyncEntityAliases { get; set; }
    public DbSet<SyncCursor> SyncCursors { get; set; }
    public DbSet<ExchangeRateHistory> ExchangeRateHistory { get; set; }
    // 8.211-T2a (S4): tasas manuales diarias para pares distintos de USD/VES.
    public DbSet<CurrencyPairRate> CurrencyPairRates { get; set; }
    public DbSet<Supplier> Suppliers { get; set; }
    public DbSet<SupplierColumnMapping> SupplierColumnMappings { get; set; }
    public DbSet<SupplierOcrTemplate> SupplierOcrTemplates { get; set; }
    public DbSet<SupplierProductFactor> SupplierProductFactors { get; set; }
    public DbSet<SupplierProductCode> SupplierProductCodes { get; set; }
    public DbSet<SupplierInvoice> SupplierInvoices { get; set; }
    public DbSet<SupplierInvoiceLine> SupplierInvoiceLines { get; set; }
    // 8.179-T1 (S1): categorías jerárquicas + junction N:M producto-categoría.
    public DbSet<Category> Categories { get; set; }
    public DbSet<ProductCategory> ProductCategories { get; set; }
    // 8.180-T1 (S1): sesiones de conteo físico ciego + ítems contados (Paso 6).
    public DbSet<StockCountSession> StockCountSessions { get; set; }
    public DbSet<StockCountItem> StockCountItems { get; set; }
    public DbSet<StockCountSessionProduct> StockCountSessionProducts { get; set; }



    private static UnitOfMeasureType ParseUnitOfMeasure(string v)
    {
        return Enum.TryParse<UnitOfMeasureType>(v, true, out var result) ? result : UnitOfMeasureType.Und;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Product>().Property(p => p.Name).IsRequired().HasMaxLength(200);
        modelBuilder.Entity<Product>().Property(p => p.SKU).IsRequired().HasMaxLength(50);
        modelBuilder.Entity<Product>().Property(p => p.GroupKey).HasMaxLength(50);
        modelBuilder.Entity<Product>(entity =>
        {
            entity.HasIndex(p => p.SKU)
                .IsUnique()
                .HasFilter("\"IsDeleted\" = false")
                .HasDatabaseName("IX_Products_SKU");

            entity.HasIndex(p => p.Name)
                .HasDatabaseName("IX_Products_Name");

            entity.HasIndex(p => new { p.IsActive, p.IsDeleted, p.Name })
                .HasDatabaseName("IX_Products_Active_Deleted_Name")
                .HasFilter("\"IsActive\" = true AND \"IsDeleted\" = false");

            entity.HasOne(p => p.ParentProduct)
                .WithMany(p => p.Variants)
                .HasForeignKey(p => p.ParentProductId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(p => new { p.ParentProductId, p.IsActive, p.IsDeleted })
                .HasDatabaseName("IX_Products_Parent_Active_Deleted")
                .HasFilter("\"ParentProductId\" IS NOT NULL");

            entity.HasIndex(p => new { p.IsGroupHeader, p.IsActive, p.IsDeleted, p.Name })
                .HasDatabaseName("IX_Products_GroupActiveName");

            entity.Property(p => p.IsStockShared).HasDefaultValue(false);
            entity.Property(p => p.HasIndependentPricing).HasDefaultValue(false);
            entity.Property(p => p.ConversionFactor).HasPrecision(18, 4).HasDefaultValue(1.0000m);
            entity.Property(p => p.UnitsPerPackage).HasPrecision(18, 4);

            entity.ToTable(t => {
                t.HasCheckConstraint("CK_Products_Variant_Flags",
                    "(\"IsGroupHeader\" = TRUE AND \"ParentProductId\" IS NULL) OR (\"IsStockShared\" = FALSE AND \"HasIndependentPricing\" = FALSE)");
                t.HasCheckConstraint("CK_Products_ConversionFactor", "\"ConversionFactor\" > 0");
            });

            entity.HasIndex(p => p.GroupKey)
                .HasDatabaseName("IX_Products_GroupKey")
                .HasFilter("\"GroupKey\" IS NOT NULL AND \"IsDeleted\" = false");

            entity.HasIndex(p => p.SyncId)
                .IsUnique()
                .HasDatabaseName("IX_Products_SyncId");

            // Handoff 02 (D5): el puntero a la versión activa es una FK nullable con historial
            // Restrict (una versión nunca se borra y un producto con versiones no se hard-deletea).
            entity.HasOne(p => p.ActivePriceVersion)
                .WithMany()
                .HasForeignKey(p => p.ActivePriceVersionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(p => p.ActivePriceVersionId)
                .HasDatabaseName("IX_Products_ActivePriceVersionId");
        });

        modelBuilder.Entity<ProductPriceVersion>(entity =>
        {
            entity.HasKey(v => v.Id);
            entity.Property(v => v.SyncId).IsRequired();
            entity.HasIndex(v => v.SyncId)
                .IsUnique()
                .HasDatabaseName("IX_ProductPriceVersions_SyncId");
            entity.HasIndex(v => new { v.ProductId, v.VersionNumber })
                .IsUnique()
                .HasDatabaseName("IX_ProductPriceVersions_Product_VersionNumber");
            entity.HasIndex(v => new { v.ProductId, v.EffectiveAtUtc })
                .HasDatabaseName("IX_ProductPriceVersions_Product_EffectiveAtUtc");
            entity.Property(v => v.PriceUsd).HasPrecision(18, 2);
            entity.Property(v => v.PriceRetailUsd).HasPrecision(18, 2);
            entity.Property(v => v.PriceWholesaleUsd).HasPrecision(18, 2);
            entity.Property(v => v.ProfitMarginRetail).HasPrecision(18, 2);
            entity.Property(v => v.ProfitMarginWholesale).HasPrecision(18, 2);
            entity.Property(v => v.RoundingRuleUsd).HasConversion<string>().HasMaxLength(32);
            entity.Property(v => v.RoundingRuleCashBs).HasConversion<string>().HasMaxLength(32);
            entity.Property(v => v.Source).HasConversion<string>().HasMaxLength(32);
            entity.HasOne(v => v.Product)
                .WithMany()
                .HasForeignKey(v => v.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Precision and conversion configurations
        modelBuilder.Entity<Product>()
            .Property(p => p.UnitOfMeasure)
            .HasConversion(
                v => v.ToString(),
                v => ParseUnitOfMeasure(v)
            );

        modelBuilder.Entity<Product>().Property(p => p.PriceUSD).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.PriceRetailUSD).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.PriceWholesaleUSD).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.CostPriceUSD).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.ProfitMarginRetail).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.ProfitMarginWholesale).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.MinWholesaleQuantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        modelBuilder.Entity<Product>().Property(p => p.Cost).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.ProfitPercentage).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.StockQuantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        modelBuilder.Entity<Product>().Property(p => p.ReservedQuantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        modelBuilder.Entity<Product>().Property(p => p.LowStockThreshold).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        modelBuilder.Entity<Product>().Property(p => p.PriceBsS).HasPrecision(18, 2);
        modelBuilder.Entity<Product>().Property(p => p.LastConversionRate).HasPrecision(18, 4);
        // 8.184-T2 (S5): reglas de redondeo por artículo persistidas por NOMBRE (estilo StockMovement/
        // SupplierInvoiceLine); nullable = hereda la política global de Pricing.
        modelBuilder.Entity<Product>().Property(p => p.RoundingRuleUsd).HasConversion<string>().HasMaxLength(32);
        modelBuilder.Entity<Product>().Property(p => p.RoundingRuleCashBs).HasConversion<string>().HasMaxLength(32);

        modelBuilder.Entity<StockMovement>().HasKey(m => m.Id);
        modelBuilder.Entity<StockMovement>().HasOne(m => m.Product).WithMany().HasForeignKey(m => m.ProductId);
        modelBuilder.Entity<StockMovement>().Property(m => m.QuantityChange).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        modelBuilder.Entity<StockMovement>().Property(m => m.NewStockLevel).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        // 8.177-T1: auditoría del Kardex. Enums persistidos como string (estilo del repo) y
        // nullable para no clasificar los movimientos históricos/legados.
        modelBuilder.Entity<StockMovement>().Property(m => m.OriginType).HasConversion<string>().HasMaxLength(32);
        modelBuilder.Entity<StockMovement>().Property(m => m.ReasonCode).HasConversion<string>().HasMaxLength(32);
        // 8.177-T1: costo unitario histórico del movimiento. Se usa numeric(18,4) porque el costo
        // renormalizado de las líneas de factura proveedor (factor de conversión → 4 decimales)
        // se snapshotea tal cual; las columnas de costo de Product son numeric(18,2).
        modelBuilder.Entity<StockMovement>().Property(m => m.UnitCostUSD).HasColumnType("numeric(18,4)").HasPrecision(18, 4);
        // 8.9-M9: el archiver recorre por MovementDate (StockMovementArchiverJob).
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.MovementDate).HasDatabaseName("IX_StockMovements_MovementDate");
        // 8.16-H03: lookup de idempotencia por SaleId (dedupe de deducción, handler de inventario).
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.SaleId).HasDatabaseName("IX_StockMovements_SaleId");
        // 8.177: el Centro (T2) filtra por producto y motivo; ProductId ya existía por convención FK
        // (se explicita su nombre canónico, sin duplicar estructura).
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.ProductId).HasDatabaseName("IX_StockMovements_ProductId");
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.ReasonCode).HasDatabaseName("IX_StockMovements_ReasonCode");
        // 8.180-T1: lookup de trazabilidad por sesión de conteo físico.
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.StockCountSessionId).HasDatabaseName("IX_StockMovements_StockCountSessionId");
        // Handoff 03: identidad global e idempotencia de la venta offline que originó el movimiento.
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.SyncId)
            .IsUnique()
            .HasDatabaseName("IX_StockMovements_SyncId");
        modelBuilder.Entity<StockMovement>().HasIndex(m => m.SaleSyncId)
            .HasDatabaseName("IX_StockMovements_SaleSyncId");

        modelBuilder.Entity<StockMovementArchive>(entity =>
        {
            entity.HasKey(m => m.Id);
            entity.ToTable("StockMovements_Archive");
            entity.Property(m => m.QuantityChange).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
            entity.Property(m => m.NewStockLevel).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
            // 8.177-T1: espejo de auditoría en el archivo (L2: la consulta une activa + archivo).
            entity.Property(m => m.OriginType).HasConversion<string>().HasMaxLength(32);
            entity.Property(m => m.ReasonCode).HasConversion<string>().HasMaxLength(32);
            entity.Property(m => m.UnitCostUSD).HasColumnType("numeric(18,4)").HasPrecision(18, 4);
            entity.HasIndex(m => m.OriginalMovementId).HasDatabaseName("IX_StockMovements_Archive_OriginalMovementId");
            entity.HasIndex(m => m.MovementDate).HasDatabaseName("IX_StockMovements_Archive_MovementDate");
            entity.HasIndex(m => m.ProductId).HasDatabaseName("IX_StockMovements_Archive_ProductId");
            entity.HasIndex(m => m.ReasonCode).HasDatabaseName("IX_StockMovements_Archive_ReasonCode");
        });

        // Token de concurrencia basado en la pseudo-columna de sistema `xmin` de PostgreSQL
        // (hallazgo 8.2-A1). Se configura en caliente sin DDL adicional; se omite en SQLite.
        if (Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
        {
            modelBuilder.Entity<Product>()
                .Property<uint>("xmin")
                .HasColumnType("xid")
                .ValueGeneratedOnAddOrUpdate()
                .IsConcurrencyToken();
        }

        modelBuilder.Entity<StockReservation>().HasKey(r => r.Id);
        modelBuilder.Entity<StockReservation>().HasOne(r => r.Product).WithMany().HasForeignKey(r => r.ProductId);
        modelBuilder.Entity<StockReservation>().HasOne(r => r.SourceProduct).WithMany().HasForeignKey(r => r.SourceProductId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<StockReservation>().Property(r => r.Quantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
        modelBuilder.Entity<StockReservation>()
            .HasIndex(r => new { r.ExpiryDate, r.IsConfirmed })
            .HasDatabaseName("IX_StockReservations_ExpiryDate_IsConfirmed");
        // 8.9-M9: tope de reservas por usuario/referencia (ReservationsController).
        modelBuilder.Entity<StockReservation>()
            .HasIndex(r => r.ReferenceId)
            .HasDatabaseName("IX_StockReservations_ReferenceId");

        // SystemSetting: Key-value store for app configuration
        modelBuilder.Entity<SystemSetting>(entity =>
        {
            entity.HasKey(s => s.Key);
            entity.Property(s => s.Key).HasMaxLength(100);
            entity.Property(s => s.Value).HasMaxLength(500);
        });

        // Handoff 01: identidad de dispositivos, journal global y cursores. El journal vive en
        // este contexto para que un cambio de settings y su SyncChange se persistan en el mismo
        // SaveChanges (transacción implícita por ítem).
        modelBuilder.Entity<SyncDevice>(entity =>
        {
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Name).IsRequired().HasMaxLength(150);
            entity.Property(d => d.Platform).IsRequired().HasMaxLength(32);
            entity.Property(d => d.Fingerprint).IsRequired().HasMaxLength(128).HasDefaultValue(string.Empty);
            entity.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
            entity.HasIndex(d => d.UserId).HasDatabaseName("IX_SyncDevices_UserId");
        });

        modelBuilder.Entity<SyncChange>(entity =>
        {
            entity.HasKey(c => c.Sequence);
            entity.Property(c => c.Sequence).ValueGeneratedOnAdd();
            entity.Property(c => c.EntityType).IsRequired().HasMaxLength(64);
            entity.Property(c => c.Operation).HasConversion<string>().HasMaxLength(16);
            entity.Property(c => c.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(c => c.ResultJson).HasColumnType("jsonb");
            entity.HasIndex(c => new { c.DeviceId, c.ClientChangeId })
                .IsUnique()
                .HasDatabaseName("IX_SyncChanges_DeviceId_ClientChangeId");
        });

        modelBuilder.Entity<SyncEntityAlias>(entity =>
        {
            entity.HasKey(a => new { a.DeviceId, a.EntityType, a.LocalId });
            entity.Property(a => a.EntityType).IsRequired().HasMaxLength(64);
        });

        modelBuilder.Entity<SyncCursor>(entity =>
        {
            entity.HasKey(c => c.DeviceId);
        });

        // Handoff 02 (D11): historial append-only. Varias filas por fecha conviven; la vigente se
        // resuelve por EffectiveAtUtc/CreatedAtUtc. El índice (Date, EffectiveAtUtc) cubre ese
        // lookup y el histórico por día.
        modelBuilder.Entity<ExchangeRateHistory>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Rate).HasPrecision(18, 4);
            entity.Property(e => e.Source).HasMaxLength(16);
            entity.HasIndex(e => e.SyncId)
                .IsUnique()
                .HasDatabaseName("IX_ExchangeRateHistory_SyncId");
            entity.HasIndex(e => new { e.Date, e.EffectiveAtUtc })
                .HasDatabaseName("IX_ExchangeRateHistory_Date_EffectiveAtUtc");
        });

        // 8.211-T2a (S4): una tasa manual por par y fecha. USD/VES no se persiste aquí (sigue en
        // ExchangeRateHistory) y UpdatedByUserId es solo auditoría, sin FK a usuarios.
        modelBuilder.Entity<CurrencyPairRate>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.Property(r => r.FromCurrencyCode).IsRequired().HasMaxLength(3);
            entity.Property(r => r.ToCurrencyCode).IsRequired().HasMaxLength(3);
            entity.Property(r => r.RateDate).HasColumnType("date");
            entity.Property(r => r.Rate).HasColumnType("numeric(18,8)").HasPrecision(18, 8);
            entity.HasIndex(r => new { r.RateDate, r.FromCurrencyCode, r.ToCurrencyCode })
                .IsUnique()
                .HasDatabaseName("IX_CurrencyPairRates_RateDate_From_To");
            entity.ToTable(t =>
                t.HasCheckConstraint("CK_CurrencyPairRates_Rate_Positive", "\"Rate\" > 0"));
        });

        modelBuilder.Entity<Supplier>(entity =>
        {
            entity.Property(s => s.RifOrNit).HasMaxLength(50);
            entity.Property(s => s.NormalizedRifOrNit).HasMaxLength(50);
            entity.Property(s => s.CommercialName).IsRequired().HasMaxLength(200);
            entity.Property(s => s.NormalizedCommercialName).IsRequired().HasMaxLength(200);
            // 8.167: moneda de facturación recordada del proveedor.
            entity.Property(s => s.InvoiceCurrency).HasMaxLength(8);
            entity.HasIndex(s => s.NormalizedRifOrNit)
                .IsUnique()
                .HasFilter("\"NormalizedRifOrNit\" IS NOT NULL AND \"NormalizedRifOrNit\" <> ''")
                .HasDatabaseName("IX_Suppliers_NormalizedRifOrNit");
            entity.HasIndex(s => s.NormalizedCommercialName)
                .HasDatabaseName("IX_Suppliers_NormalizedCommercialName");

            entity.HasIndex(s => s.SyncId)
                .IsUnique()
                .HasDatabaseName("IX_Suppliers_SyncId");
        });

        modelBuilder.Entity<SupplierColumnMapping>(entity =>
        {
            entity.Property(m => m.NameColumnName).IsRequired();
            entity.Property(m => m.QuantityColumnName).IsRequired();
            entity.Property(m => m.UnitCostColumnName).IsRequired();
            entity.HasIndex(m => m.SupplierId)
                .IsUnique()
                .HasDatabaseName("IX_SupplierColumnMappings_SupplierId");
            entity.HasOne(m => m.Supplier)
                .WithOne(s => s.ColumnMapping)
                .HasForeignKey<SupplierColumnMapping>(m => m.SupplierId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SupplierOcrTemplate>(entity =>
        {
            entity.HasIndex(t => t.SupplierId)
                .IsUnique()
                .HasDatabaseName("IX_SupplierOcrTemplates_SupplierId");
            entity.Property(t => t.HeaderAnchorKeywords).HasMaxLength(500);
            entity.Property(t => t.FooterAnchorKeywords).HasMaxLength(500);
            entity.Property(t => t.CharacterReplacementsJson).HasMaxLength(2000);
            entity.Property(t => t.FactorExtractionPattern).HasMaxLength(200);
            entity.Property(t => t.CostAmountRule)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(Core.DTOs.OcrCostAmountRule.UnitCost);
            entity.Property(t => t.DecimalSeparator)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(Core.DTOs.OcrDecimalSeparatorRule.Auto);
            entity.HasOne(t => t.Supplier)
                .WithOne(s => s.OcrTemplate)
                .HasForeignKey<SupplierOcrTemplate>(t => t.SupplierId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SupplierProductCode>(entity =>
        {
            entity.HasIndex(c => new { c.SupplierId, c.Code, c.ProductId })
                .IsUnique()
                .HasFilter("\"Code\" IS NOT NULL")
                .HasDatabaseName("IX_SupplierProductCodes_Supplier_Code");
            entity.HasOne(c => c.Supplier)
                .WithMany(s => s.ProductCodes)
                .HasForeignKey(c => c.SupplierId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(c => c.Product)
                .WithMany()
                .HasForeignKey(c => c.ProductId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 8.179-T1 (S1): categoría jerárquica. Unicidad de nombre por padre a nivel de servicio
        // (PostgreSQL trata NULL como distinto en índices únicos, por lo que el índice protege
        // duplicados entre hermanas no raíz y el servicio cubre las raíces).
        modelBuilder.Entity<Category>(entity =>
        {
            entity.Property(c => c.Name).IsRequired().HasMaxLength(60);
            entity.Property(c => c.NormalizedName).IsRequired().HasMaxLength(60);
            entity.HasOne(c => c.ParentCategory)
                .WithMany(c => c.Children)
                .HasForeignKey(c => c.ParentCategoryId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(c => c.ParentCategoryId).HasDatabaseName("IX_Categories_ParentCategoryId");
            entity.HasIndex(c => c.NormalizedName).HasDatabaseName("IX_Categories_NormalizedName");
            entity.HasIndex(c => new { c.ParentCategoryId, c.NormalizedName })
                .IsUnique()
                .HasDatabaseName("IX_Categories_ParentCategoryId_NormalizedName");
            entity.HasIndex(c => c.SyncId)
                .IsUnique()
                .HasDatabaseName("IX_Categories_SyncId");
        });

        // 8.179-T1 (S1): junction N:M (molde SupplierProductCode). Product Cascade; Category Restrict.
        modelBuilder.Entity<ProductCategory>(entity =>
        {
            entity.HasIndex(pc => new { pc.ProductId, pc.CategoryId })
                .IsUnique()
                .HasDatabaseName("IX_ProductCategories_ProductId_CategoryId");
            entity.HasIndex(pc => pc.CategoryId).HasDatabaseName("IX_ProductCategories_CategoryId");
            entity.HasOne(pc => pc.Product)
                .WithMany()
                .HasForeignKey(pc => pc.ProductId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(pc => pc.Category)
                .WithMany()
                .HasForeignKey(pc => pc.CategoryId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplierProductFactor>(entity =>
        {
            // 8.166: un factor caja→unidad por par proveedor+producto.
            entity.HasIndex(f => new { f.SupplierId, f.ProductId })
                .IsUnique()
                .HasDatabaseName("IX_SupplierProductFactors_Supplier_Product");
            entity.Property(f => f.ConversionFactor)
                .HasColumnType("numeric(18,2)")
                .HasPrecision(18, 2)
                .HasDefaultValue(1m);
            entity.HasOne(f => f.Supplier)
                .WithMany()
                .HasForeignKey(f => f.SupplierId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(f => f.Product)
                .WithMany()
                .HasForeignKey(f => f.ProductId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SupplierInvoice>(entity =>
        {
            entity.Property(i => i.Status)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(SupplierInvoiceStatus.Draft);
            entity.Property(i => i.Currency)
                .HasMaxLength(8)
                .HasDefaultValue(CurrencyCodes.Usd);
            entity.Property(i => i.AppliedRate)
                .HasColumnType("numeric(18,4)")
                .HasPrecision(18, 4)
                .HasDefaultValue(1m);
            entity.HasOne(i => i.Supplier)
                .WithMany(s => s.Invoices)
                .HasForeignKey(i => i.SupplierId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(i => i.SyncId)
                .IsUnique()
                .HasDatabaseName("IX_SupplierInvoices_SyncId");

            if (Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
            {
                entity.Property<uint>("xmin")
                    .HasColumnType("xid")
                    .ValueGeneratedOnAddOrUpdate()
                    .IsConcurrencyToken();
            }
        });

        modelBuilder.Entity<SupplierInvoiceLine>(entity =>
        {
            entity.Property(line => line.SupplierCode).HasMaxLength(100);
            entity.Property(line => line.Barcode).HasMaxLength(100);
            entity.Property(line => line.Name).HasMaxLength(200);
            entity.Property(line => line.Status)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(SupplierInvoiceLineStatus.New);
            entity.Property(line => line.MatchMethod)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(MatchMethod.None);
            entity.Property(line => line.IsApproved).HasDefaultValue(true);
            entity.Property(line => line.Quantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
            entity.Property(line => line.UnitCostDocument).HasColumnType("numeric(18,4)").HasPrecision(18, 4).HasDefaultValue(0m);
            entity.Property(line => line.UnitCostUSD).HasColumnType("numeric(18,4)").HasPrecision(18, 4);
            entity.Property(line => line.OldCostPriceUSD).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            entity.Property(line => line.OldProfitMarginRetail).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            entity.Property(line => line.OldProfitMarginWholesale).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            entity.Property(line => line.OldStockQuantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
            entity.Property(line => line.MarginRetailOverride).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            entity.Property(line => line.MarginWholesaleOverride).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            entity.Property(line => line.SuggestedRetailPriceUSD).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            entity.Property(line => line.SuggestedWholesalePriceUSD).HasColumnType("numeric(18,2)").HasPrecision(18, 2);
            // 8.165: factor de conversión caja→unidad (default 1, sin conversión).
            entity.Property(line => line.ConversionFactor).HasColumnType("numeric(18,2)").HasPrecision(18, 2).HasDefaultValue(1m);
            // 8.184-T2 (S5): regla de redondeo por línea persistida por NOMBRE (estilo Status/MatchMethod);
            // nullable = hereda la regla de la factura al confirmar (precedencia línea ?? factura).
            entity.Property(line => line.RoundingRule).HasConversion<string>().HasMaxLength(32);
            // 8.147-S6/D10: confianza OCR por campo (0–100, numeric(5,2)); null en filas tabulares.
            entity.Property(line => line.OcrNameConfidence).HasColumnType("numeric(5,2)").HasPrecision(5, 2);
            entity.Property(line => line.OcrQuantityConfidence).HasColumnType("numeric(5,2)").HasPrecision(5, 2);
            entity.Property(line => line.OcrUnitCostConfidence).HasColumnType("numeric(5,2)").HasPrecision(5, 2);
            entity.HasOne(line => line.SupplierInvoice)
                .WithMany(invoice => invoice.Lines)
                .HasForeignKey(line => line.SupplierInvoiceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(line => line.ResolvedProduct)
                .WithMany()
                .HasForeignKey(line => line.ResolvedProductId)
                .OnDelete(DeleteBehavior.SetNull);

            // SRE-09: token de concurrencia para que dos confirmaciones simultáneas de la
            // misma línea no dupliquen StockMovements.
            if (Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
            {
                entity.Property<uint>("xmin")
                    .HasColumnType("xid")
                    .ValueGeneratedOnAddOrUpdate()
                    .IsConcurrencyToken();
            }
        });

        // 8.180-T1 (S1): sesión de conteo físico (molde SupplierInvoice: status string(32) + xmin
        // condicional). ScopeCategory Restrict: una categoría con sesiones no puede eliminarse.
        modelBuilder.Entity<StockCountSession>(entity =>
        {
            entity.Property(s => s.Name).IsRequired().HasMaxLength(80);
            entity.Property(s => s.Notes).HasMaxLength(300);
            entity.Property(s => s.Status)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(StockCountStatus.Open);
            entity.Property(s => s.ScopeType)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(StockCountScopeType.All);
            entity.HasOne(s => s.ScopeCategory)
                .WithMany()
                .HasForeignKey(s => s.ScopeCategoryId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(s => s.Status).HasDatabaseName("IX_StockCountSessions_Status");

            if (Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
            {
                entity.Property<uint>("xmin")
                    .HasColumnType("xid")
                    .ValueGeneratedOnAddOrUpdate()
                    .IsConcurrencyToken();
            }
        });

        // 8.180-T1 (S1): ítems contados. Único (sesión, producto); FK Session Cascade (borrar la
        // sesión borra sus ítems) y FK Product Restrict (un producto con ítems no se hard-deletea).
        modelBuilder.Entity<StockCountItem>(entity =>
        {
            entity.Property(i => i.CountedQuantity).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
            entity.Property(i => i.TheoreticalStock).HasColumnType("numeric(18,3)").HasPrecision(18, 3);
            entity.Property(i => i.UnitCostUSD).HasColumnType("numeric(18,4)").HasPrecision(18, 4);
            entity.HasIndex(i => new { i.StockCountSessionId, i.ProductId })
                .IsUnique()
                .HasDatabaseName("IX_StockCountItems_SessionId_ProductId");
            entity.HasIndex(i => i.ProductId).HasDatabaseName("IX_StockCountItems_ProductId");
            entity.HasOne(i => i.Session)
                .WithMany(s => s.Items)
                .HasForeignKey(i => i.StockCountSessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(i => i.Product)
                .WithMany()
                .HasForeignKey(i => i.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // WU1: alcance estricto por producto. Clave compuesta (sesión, producto) + índice por
        // producto para búsquedas de alcance; ambos FKs Restrict para no borrar en cascada.
        modelBuilder.Entity<StockCountSessionProduct>(entity =>
        {
            entity.HasKey(sp => new { sp.StockCountSessionId, sp.ProductId });
            entity.ToTable("StockCountSessionProducts");
            entity.HasIndex(sp => sp.ProductId)
                .HasDatabaseName("IX_StockCountSessionProducts_ProductId");
            entity.HasOne(sp => sp.StockCountSession)
                .WithMany(s => s.ScopeProducts)
                .HasForeignKey(sp => sp.StockCountSessionId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(sp => sp.Product)
                .WithMany()
                .HasForeignKey(sp => sp.ProductId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

