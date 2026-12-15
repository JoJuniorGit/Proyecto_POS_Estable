using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.Diagnostics;
using Core.Logging;
using Inventory.Module.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Sales.Module.Entities;

namespace Backend.API.Startup;

/// <summary>
/// Centraliza la inicialización de la base de datos en el arranque: verificación de credenciales,
/// creación idempotente de la BD, aplicación de migraciones EF, convergencia de esquema legacy y
/// sembrado de datos iniciales. Se extrajo del monolito Program.cs (hallazgo B11) para mantener el
/// punto de entrada legible y facilitar su prueba unitaria.
/// </summary>
public static class DatabaseInitializer
{
    /// <summary>
    /// Versión del bloque de convergencia legacy. Se persiste en la tabla __ConvergenceApplied:
    /// al cambiarla, el bloque defensivo vuelve a ejecutarse una vez en el próximo arranque.
    /// </summary>
    public const string ConvergenceVersion = "v2-2026-12-07";

    /// <summary>
    /// The host's environment is the single source of truth for the seed-password policy. Kept as
    /// a pure seam so the startup policy can be tested without booting the API.
    /// </summary>
    internal static bool RequiresProductionSeedPassword(IHostEnvironment environment)
        => environment.IsProduction();

    /// <summary>
    /// Ejecuta la inicialización completa de la BD con política fail-fast: ante cualquier fallo
    /// crítico registra el error, fija Environment.ExitCode (1 operativo / 2 de configuración)
    /// y devuelve false para que el arranque se aborte sin servir peticiones.
    /// </summary>
    public static async Task<bool> InitializeAsync(WebApplication app, string? connectionString, IHostEnvironment environment)
    {
        using var scope = app.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var salesDb = scope.ServiceProvider.GetRequiredService<Sales.Module.Data.SalesDbContext>();
        var invDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            var criticalMsg = "[ERROR CRÍTICO] No se encontró la cadena de conexión ConnectionStrings:DefaultConnection. " +
                "Establezca la variable de entorno ConnectionStrings__DefaultConnection (o el appsettings) antes de arrancar.";
            Console.WriteLine(criticalMsg);
            AppLogger.LogDbError(criticalMsg, "Program.ConnectionString");
            Environment.ExitCode = StartupExitCodes.ConfigurationError;
            return false;
        }

        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        var dbName = csb.Database;
        if (string.IsNullOrWhiteSpace(dbName))
        {
            var criticalMsg = "[ERROR CRÍTICO] La cadena de conexión no especifica la base de datos (Database).";
            Console.WriteLine(criticalMsg);
            AppLogger.LogDbError(criticalMsg, "Program.DatabaseName");
            Environment.ExitCode = StartupExitCodes.ConfigurationError;
            return false;
        }

        var maintenanceCs = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = "postgres"
        }.ConnectionString;

        // 1) Probar conexión contra la BD de mantenimiento "postgres" para distinguir
        //    credenciales incorrectas de base de datos inexistente.
        try
        {
            AppLogger.LogStart($"Probing PostgreSQL maintenance database (postgres) for {dbName}...");
            using var probe = new NpgsqlConnection(maintenanceCs);
            probe.Open();

            // 2) Crear la base de datos si no existe (idempotente).
            using (var cmd = probe.CreateCommand())
            {
                cmd.CommandText = "SELECT 1 FROM pg_database WHERE datname = @db";
                cmd.Parameters.AddWithValue("db", dbName);
                var exists = cmd.ExecuteScalar() != null;
                if (!exists)
                {
                    AppLogger.LogStart($"[START] Creando base de datos {dbName}...");
                    using var create = probe.CreateCommand();
                    create.CommandText = $"CREATE DATABASE \"{dbName}\"";
                    create.ExecuteNonQuery();
                }
            }
        }
        catch (System.Exception connEx)
        {
            var criticalMsg = "[ERROR CRÍTICO] No se pudo conectar a PostgreSQL. " +
                "Verifique que el servicio de BD esté activo y que la variable de entorno " +
                $"ConnectionStrings__DefaultConnection (o el appsettings) sea correcta. {connEx.Message}";
            Console.WriteLine(criticalMsg);
            AppLogger.LogDbError(connEx, "Program.ProbePostgres");
            // 8.142: 28P01/28000 = credenciales inválidas (configuración: no se reintenta);
            // cualquier otro fallo de conexión es operativo y sí se reintenta.
            var isAuthenticationFailure = connEx is PostgresException pg &&
                (pg.SqlState == "28P01" || pg.SqlState == "28000");
            Environment.ExitCode = isAuthenticationFailure
                ? StartupExitCodes.ConfigurationError
                : StartupExitCodes.OperationalFailure;
            return false;
        }

        StartupTimeline.Mark("Backend.Db.Probe.Done");

        // 3) Verificar migraciones pendientes antes de ejecutar el pipeline pesado.
        //    Si el esquema ya está al día, se evita el viaje completo de MigrateAsync.
        try
        {
            var pendingInventoryTask = invDb.Database.GetPendingMigrationsAsync();
            var pendingSalesTask = salesDb.Database.GetPendingMigrationsAsync();
            await Task.WhenAll(pendingInventoryTask, pendingSalesTask);

            var pendingInventory = (await pendingInventoryTask).ToList();
            var pendingSales = (await pendingSalesTask).ToList();
            AppLogger.LogStart(
                $"[START] Migraciones pendientes: Inventory={pendingInventory.Count}, Sales={pendingSales.Count}.");

            if (pendingInventory.Count > 0 || pendingSales.Count > 0)
            {
                AppLogger.LogStart("Running EF Core Database Migrations asynchronously...");
                await invDb.Database.MigrateAsync();
                await salesDb.Database.MigrateAsync();
            }
            else
            {
                AppLogger.LogStart("[START] Esquema al día; se omite MigrateAsync.");
            }

            StartupTimeline.Mark("Backend.Db.Migrations.Done");

            // 8.7-B8 (segregación): bloque de CONVERGENCIA LEGACY idempotente (information_schema),
            // solo alcanza a BD instaladas ANTES de que existieran estas migraciones EF. 8.12-B1/B2/B3:
            // las 8 migraciones que estaban HUERFANAS (sin [Migration]) fueron reactivadas con guards
            // idempotentes, por lo que en instalaciones frescas el esquema proviene 100% de las
            // migraciones EF y este bloque es un no-op; en BD legacy actúa de red de seguridad.
            // PendingModelChangesWarning está en modo THROW (ver registros de DbContext) para
            // detectar cualquier divergencia futura del modelo.
            // CONSERVAR: no agregar más ALTER TABLE inline aquí — toda evolución de esquema debe ser una
            // migración EF (dotnet ef migrations add).
            // 8.142: gate de convergencia versionado. El marcador se escribe SOLO si el bloque
            // terminó OK (al final del try); ante un fallo parcial se reintenta en el próximo
            // arranque. Chequeo tolerante a fallos: si no se puede leer, se ejecuta el bloque.
            bool convergenceAlreadyApplied = false;
            try
            {
                var markerTableExists = (await salesDb.Database.SqlQueryRaw<int>(
                    @"SELECT CASE WHEN to_regclass('public.""__ConvergenceApplied""') IS NOT NULL THEN 1 ELSE 0 END AS ""Value"""
                ).ToListAsync()).FirstOrDefault() == 1;

                if (markerTableExists)
                {
                    convergenceAlreadyApplied = (await salesDb.Database.SqlQueryRaw<int>(
                        $@"SELECT 1 FROM ""__ConvergenceApplied"" WHERE ""Version"" = '{ConvergenceVersion}'"
                    ).ToListAsync()).Any();
                }
            }
            catch (System.Exception markerEx)
            {
                AppLogger.LogDbError(markerEx, "Program.ConvergenceMarkerCheck");
            }

            if (convergenceAlreadyApplied)
            {
                AppLogger.LogStart($"[Convergence] Convergencia legacy ya aplicada ({ConvergenceVersion}); se omite el bloque defensivo.");
                StartupDiagnostics.RecordConvergence("skipped", ConvergenceVersion, null);
            }
            else
            try
            {
                AppLogger.LogStart("Verifying and adjusting database schema and column precision (stock 18,4 / thresholds 18,3)...");

                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'PaymentMethods') THEN
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'PaymentMethods' AND column_name = 'DisplayOrder') THEN
            ALTER TABLE ""PaymentMethods"" ADD COLUMN ""DisplayOrder"" integer NOT NULL DEFAULT 0;
        END IF;
    END IF;
END $$;");

                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'CashTransactions') THEN
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'CashTransactions' AND column_name = 'IsPhysicalCash') THEN
            ALTER TABLE ""CashTransactions"" ADD COLUMN ""IsPhysicalCash"" boolean NOT NULL DEFAULT true;
        END IF;
    END IF;
END $$;");

                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'Sales') THEN
        CREATE SEQUENCE IF NOT EXISTS factura_number_seq START WITH 1 INCREMENT BY 1 NO MINVALUE NO MAXVALUE CACHE 1;
        PERFORM setval('factura_number_seq', GREATEST(COALESCE((SELECT MAX(""InvoiceNumber"") FROM ""Sales""), 0) + 1, 1), false);
    END IF;
END $$;");

                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'CustomerCreditLots') THEN
        CREATE SEQUENCE IF NOT EXISTS ""customer_credit_advance_receipt_seq"" START WITH 1 INCREMENT BY 1 NO MINVALUE NO MAXVALUE CACHE 1;
        PERFORM setval('customer_credit_advance_receipt_seq', GREATEST(COALESCE((SELECT MAX(CAST(SUBSTRING(""ReceiptNumber"" FROM 5) AS BIGINT)) FROM ""CustomerCreditLots"" WHERE ""ReceiptNumber"" ~ '^ANT-[0-9]+$'), 0) + 1, 1), false);
    END IF;
END $$;");

                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'IdempotentRequests') THEN
        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'IdempotentRequests' AND column_name = 'UserId') THEN
            ALTER TABLE ""IdempotentRequests"" ADD COLUMN ""UserId"" integer NULL;
        END IF;
    END IF;
END $$;");

                // 1. Sales module: SaleItems.Quantity -> numeric(18,3)
                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.columns 
        WHERE table_schema = 'public' AND table_name = 'SaleItems' AND column_name = 'Quantity' AND (data_type <> 'numeric' OR numeric_precision <> 18 OR numeric_scale <> 3)
    ) THEN
        ALTER TABLE ""SaleItems"" ALTER COLUMN ""Quantity"" TYPE numeric(18,3);
        RAISE NOTICE 'Column SaleItems.Quantity altered to numeric(18,3)';
    END IF;
END $$;");

                // 2. Inventory module: parent table (Products) first. The three remaining stock-quantity
                //    columns converge to numeric(18,4), matching the EF model and
                //    HardenInventoryStockIntegrityLote8; LowStockThreshold and MinWholesaleQuantity
                //    keep the model's numeric(18,3).
                await invDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Products' AND column_name = 'StockQuantity' AND (data_type <> 'numeric' OR numeric_precision <> 18 OR numeric_scale <> 4)) THEN
        ALTER TABLE ""Products"" ALTER COLUMN ""StockQuantity"" TYPE numeric(18,4);
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Products' AND column_name = 'LowStockThreshold' AND (data_type <> 'numeric' OR numeric_precision <> 18 OR numeric_scale <> 3)) THEN
        ALTER TABLE ""Products"" ALTER COLUMN ""LowStockThreshold"" TYPE numeric(18,3);
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Products' AND column_name = 'MinWholesaleQuantity' AND (data_type <> 'numeric' OR numeric_precision <> 18 OR numeric_scale <> 3)) THEN
        ALTER TABLE ""Products"" ALTER COLUMN ""MinWholesaleQuantity"" TYPE numeric(18,3);
    END IF;

    -- Child tables: StockMovements
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'StockMovements' AND column_name = 'QuantityChange' AND (data_type <> 'numeric' OR numeric_precision <> 18 OR numeric_scale <> 4)) THEN
        ALTER TABLE ""StockMovements"" ALTER COLUMN ""QuantityChange"" TYPE numeric(18,4);
    END IF;
    IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'StockMovements' AND column_name = 'NewStockLevel' AND (data_type <> 'numeric' OR numeric_precision <> 18 OR numeric_scale <> 4)) THEN
        ALTER TABLE ""StockMovements"" ALTER COLUMN ""NewStockLevel"" TYPE numeric(18,4);
    END IF;
END $$;");

                // Phase 4: User Hardening, Token Revocation & Role Migration (Defensive with information_schema checks)
                await salesDb.Database.ExecuteSqlRawAsync(@"
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'Users') THEN
        UPDATE ""Users""
        SET ""Username"" = COALESCE(NULLIF(TRIM(""Username""), ''), NULLIF(TRIM(""Cedula""), ''), 'user_' || ""Id""::text)
        WHERE ""Username"" IS NULL OR TRIM(""Username"") = '';

        IF NOT EXISTS (SELECT 1 FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'Users' AND indexname = 'ix_users_username_lower') THEN
            CREATE UNIQUE INDEX ""ix_users_username_lower"" ON ""Users"" (LOWER(""Username""));
        END IF;

        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Users' AND column_name = 'SecurityStamp') THEN
            ALTER TABLE ""Users"" ADD COLUMN ""SecurityStamp"" character varying(64) NOT NULL DEFAULT '';
        END IF;
        UPDATE ""Users"" SET ""SecurityStamp"" = md5(random()::text || clock_timestamp()::text) WHERE ""SecurityStamp"" = '' OR ""SecurityStamp"" IS NULL;

        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Users' AND column_name = 'AccessFailedCount') THEN
            ALTER TABLE ""Users"" ADD COLUMN ""AccessFailedCount"" integer NOT NULL DEFAULT 0;
        END IF;

        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Users' AND column_name = 'LockoutEndUtc') THEN
            ALTER TABLE ""Users"" ADD COLUMN ""LockoutEndUtc"" timestamp with time zone NULL;
        END IF;

        IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'Users' AND column_name = 'LastLoginUtc') THEN
            ALTER TABLE ""Users"" ADD COLUMN ""LastLoginUtc"" timestamp with time zone NULL;
        END IF;
    END IF;
END $$;");

                await salesDb.Database.ExecuteSqlRawAsync(@"
                    DO $$
                    DECLARE
                        v_has_migrated boolean;
                        v_anomalous_count integer;
                    BEGIN
                        IF EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'Users') THEN
                            CREATE TABLE IF NOT EXISTS ""__RoleMigrationApplied"" (""AppliedAt"" timestamp with time zone NOT NULL);
                            SELECT EXISTS (SELECT 1 FROM ""__RoleMigrationApplied"") INTO v_has_migrated;
                            IF NOT v_has_migrated THEN
                                SELECT COUNT(*) INTO v_anomalous_count 
                                FROM ""Users"" 
                                WHERE ""Role"" NOT IN (0, 1, 2, 3, 4);

                                IF v_anomalous_count > 0 THEN
                                    RAISE WARNING 'Se detectaron % usuarios con roles no estándar. Se preservará su valor para auditoría manual.', v_anomalous_count;
                                END IF;

                                UPDATE ""Users"" 
                                SET ""Role"" = CASE 
                                    WHEN ""Role"" = 0 THEN 3  -- Admin previo (0 en C#) -> nuevo Admin (3)
                                    WHEN ""Role"" = 1 AND (LOWER(""Username"") = 'admin' OR LOWER(""Cedula"") = '12345678' OR LOWER(""Username"") = 'v-12345678') THEN 3
                                    WHEN ""Role"" = 1 THEN 1  -- Cashier previo (1) -> nuevo Cashier (1)
                                    WHEN ""Role"" = 2 THEN 4  -- Driver previo (2 en C#) -> nuevo Driver (4)
                                    ELSE ""Role""             -- Preserva valores desconocidos
                                END;

                                INSERT INTO ""__RoleMigrationApplied"" VALUES (NOW());
                            END IF;
                        END IF;
                    END $$;
                ");

                // Upgrade legacy plain-text passwords to PBKDF2 immediately (H-API-23)
                var usersTableExists = (await salesDb.Database.SqlQueryRaw<int>(
                    @"SELECT 1 FROM information_schema.tables WHERE table_schema = 'public' AND table_name = 'Users'"
                ).ToListAsync()).Any();

                if (usersTableExists)
                {
                    var plainUsers = await salesDb.Users
                        .Where(u => !string.IsNullOrEmpty(u.PasswordHash) && !u.PasswordHash.StartsWith("PBKDF2$"))
                        .ToListAsync();
                    foreach (var u in plainUsers)
                    {
                        u.PasswordHash = Core.Security.PasswordHasher.HashPassword(u.PasswordHash);
                        u.MustChangePassword = true;
                    }
                    if (plainUsers.Count > 0)
                    {
                        await salesDb.SaveChangesAsync();
                        AppLogger.LogStart($"[Security] Upgraded {plainUsers.Count} legacy plain-text password(s) to PBKDF2 with MustChangePassword=true.");
                    }
                }

                AppLogger.LogStart("Database schema and column precision verification completed successfully.");

                await salesDb.Database.ExecuteSqlRawAsync(
                    @"CREATE TABLE IF NOT EXISTS ""__ConvergenceApplied"" (""Version"" text NOT NULL, ""AppliedAt"" timestamp with time zone NOT NULL DEFAULT NOW());
                      INSERT INTO ""__ConvergenceApplied"" (""Version"") SELECT {0} WHERE NOT EXISTS (SELECT 1 FROM ""__ConvergenceApplied"" WHERE ""Version"" = {0});",
                    ConvergenceVersion);
                StartupDiagnostics.RecordConvergence("ok", ConvergenceVersion, null);
            }
            catch (System.Exception schemaEx)
            {
                AppLogger.LogDbError(schemaEx, "Program.DefensiveSchemaCheck");
                StartupDiagnostics.RecordConvergence("failed", ConvergenceVersion, schemaEx.Message);
            }

            AppLogger.LogStart("EF Core Database Migrations applied successfully.");
            StartupTimeline.Mark("Backend.Db.Convergence.Done");
        }
        catch (System.Exception ex)
        {
            var criticalMsg = "[ERROR CRÍTICO] Error ejecutando las migraciones de base de datos. Abortando el arranque. " + ex.Message;
            Console.Error.WriteLine(criticalMsg);
            AppLogger.LogCrash(ex, "Database.Migrate.Startup");
            AppLogger.LogDbError(ex, "Database.Migrate");
            Environment.ExitCode = 1;
            return false;
        }

        // 4) Seed del admin: el usuario y la contraseña semilla vienen de la configuración / variables de entorno.
        var seedUsername = !string.IsNullOrWhiteSpace(config["SystemSettings:AdminSeedUsername"])
            ? config["SystemSettings:AdminSeedUsername"]!.Trim()
            : "admin";
        var seedName = !string.IsNullOrWhiteSpace(config["SystemSettings:AdminSeedName"])
            ? config["SystemSettings:AdminSeedName"]!.Trim()
            : "Administrador";
        var seedPassword = config["SystemSettings:AdminSeedPassword"];
        // 8.7-B9: en Producción el arranque es fail-fast si falta la contraseña del Admin seed
        // (nunca hay un default conocido). En Development/otras se continúa sin sembrar el Admin
        // semilla (appsettings.Development.json puede aportarla explícitamente).
        // The host decides the environment; the raw ASPNETCORE_ENVIRONMENT variable is never read here.
        var isProductionSeed = RequiresProductionSeedPassword(environment);
        if (string.IsNullOrWhiteSpace(seedPassword))
        {
            if (isProductionSeed)
            {
                var criticalMsg = "[ERROR CRÍTICO] Falta SystemSettings__AdminSeedPassword. " +
                    "Establezca la variable de entorno del servicio antes de arrancar en Producción.";
                Console.WriteLine(criticalMsg);
                AppLogger.LogDbError(criticalMsg, "Program.SeedPassword");
                Environment.ExitCode = StartupExitCodes.ConfigurationError;
                return false;
            }

            AppLogger.LogWarn("[SEED] SystemSettings:AdminSeedPassword no configurada en este entorno. Se omite el sembrado del Admin semilla.");
            seedPassword = string.Empty;
        }

        try
        {
            // 8.7-B9: sin contraseña semilla (dev) se conservan los seeds no sensibles
            // (cliente por defecto, producto adelanto) pero NUNCA se hashea una clave vacía.
            bool hasSeedPassword = !string.IsNullOrWhiteSpace(seedPassword);

            // 8.9-B1: en Producción la clave semilla debe cumplir la política de contraseñas
            // (fail-fast, cubre seed de admin nuevo y de admins existentes sin hash). Impide
            // desplegar con claves conocidas por defecto ("Admin123!", "postgres", etc.).
            if (isProductionSeed && hasSeedPassword)
            {
                var (isSeedPolicyValid, seedPolicyError) =
                    new Core.Services.PasswordPolicyService().ValidatePassword(seedPassword, seedUsername);
                if (!isSeedPolicyValid)
                {
                    var policyMsg = "[ERROR CRÍTICO] SystemSettings__AdminSeedPassword no cumple la política de contraseñas: " + seedPolicyError;
                    Console.WriteLine(policyMsg);
                    AppLogger.LogDbError(policyMsg, "Program.SeedPolicy");
                    Environment.ExitCode = StartupExitCodes.ConfigurationError;
                    return false;
                }
            }

            SeedAdminUser(salesDb, seedUsername, seedName, seedPassword, hasSeedPassword);

            // Add default customer if not exists
            if (!salesDb.Customers.Any(c => c.IsDefault))
            {
                var existingGeneral = salesDb.Customers.FirstOrDefault(c => c.CedulaOrRif == "V-00000000");
                if (existingGeneral != null)
                {
                    existingGeneral.IsDefault = true;
                    existingGeneral.Name = "CLIENTE GENERAL / CONSUMIDOR FINAL";
                }
                else
                {
                    salesDb.Customers.Add(new Core.Entities.Customer
                    {
                        CedulaOrRif = "V-00000000",
                        Name = "CLIENTE GENERAL / CONSUMIDOR FINAL",
                        Phone = "",
                        CreditLimitUSD = 0,
                        IsActive = true,
                        IsDefault = true
                    });
                }
                salesDb.SaveChanges();
            AppLogger.LogStart("[Seed] Created default Customer.");
            }

            var inventoryService = scope.ServiceProvider.GetRequiredService<Core.Interfaces.IInventoryService>();
            var cashAdvanceProducts = invDb.Products.Where(p => p.IsCashAdvance).ToList();
            if (cashAdvanceProducts.Count == 0)
            {
                await inventoryService.CreateSystemProductAsync(new Core.DTOs.CreateSystemProductRequest
                {
                    Name = "Adelanto de Efectivo",
                    SKU = "ADV-001",
                    Description = "Producto de sistema para operaciones de adelanto de efectivo en caja",
                    PriceRetailUSD = 0m,
                    StockQuantity = 0m,
                    IsCashAdvance = true,
                    IsActive = true
                });
                AppLogger.LogStart("[Seed] Created default Cash Advance System Product via CreateSystemProductAsync (stock 0 por regla, sin movimiento).");
            }
            else
            {
                // AUD-21/AUD-22: convergencia sin StockMovement — el stock del seed legacy nunca fue
                // inventario real y el forzado a 0 por regla permanece silencioso en el ledger.
                bool normalized = false;
                foreach (var cashAdvanceProduct in cashAdvanceProducts)
                {
                    if (cashAdvanceProduct.StockQuantity != 0m || cashAdvanceProduct.LowStockThreshold != 0m)
                    {
                        cashAdvanceProduct.StockQuantity = 0m;
                        cashAdvanceProduct.LowStockThreshold = 0m;
                        normalized = true;
                    }
                }

                if (normalized)
                {
                    invDb.SaveChanges();
                    AppLogger.LogStart("[Seed] Normalized legacy Cash Advance product stock to 0 (AUD-22 convergence).");
                }
            }

            var activePaymentMethods = EnsureDefaultPaymentMethods(salesDb);
            EnsureP0CommissionAndOperatingExpenseDefaults(salesDb, activePaymentMethods);
        }
        catch (System.Exception ex)
        {
            var criticalMsg = "[ERROR CRÍTICO] Error sembrando los datos iniciales. Abortando el arranque. " + ex.Message;
            Console.WriteLine(criticalMsg);
            AppLogger.LogCrash(ex, "SeedDataInitialization");
            Environment.ExitCode = 1;
            return false;
        }

        StartupTimeline.Mark("Backend.Db.Seeds.Done");
        return true;
    }

    internal static void SeedAdminUser(
        Sales.Module.Data.SalesDbContext salesDb,
        string seedUsername,
        string seedName,
        string seedPassword,
        bool hasSeedPassword)
    {
        ArgumentNullException.ThrowIfNull(salesDb);

        if (!hasSeedPassword)
        {
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(seedUsername);
        ArgumentException.ThrowIfNullOrWhiteSpace(seedPassword);

        var normalizedSeedUsername = seedUsername.Trim();
        var effectiveSeedName = string.IsNullOrWhiteSpace(seedName) ? normalizedSeedUsername : seedName.Trim();
        var seedLower = normalizedSeedUsername.ToLowerInvariant();

        var targetAdmin = salesDb.Users.FirstOrDefault(u =>
            u.Role == Core.Entities.UserRole.Admin &&
            (u.Username.ToLower() == seedLower ||
             u.Cedula.ToLower() == seedLower ||
             u.Username == "V-12345678" ||
             u.Cedula == "V-12345678"));

        if (targetAdmin != null)
        {
            if (string.IsNullOrWhiteSpace(targetAdmin.PasswordHash))
            {
                targetAdmin.PasswordHash = Core.Security.PasswordHasher.HashPassword(seedPassword);
                targetAdmin.MustChangePassword = true;
                AppLogger.LogStart($"[Seed] Set password hash for Admin user: {targetAdmin.Username} (MustChangePassword=true)");
                salesDb.SaveChanges();
            }
        }
        else
        {
            // Never overwrite or silently collide with an existing non-Admin account occupying the seed identifier.
            var conflictingNonAdmin = salesDb.Users
                .AsNoTracking()
                .FirstOrDefault(u =>
                    u.Role != Core.Entities.UserRole.Admin &&
                    (u.Username.ToLower() == seedLower || u.Cedula.ToLower() == seedLower));

            if (conflictingNonAdmin != null)
            {
                throw new InvalidOperationException(
                    $"Cannot seed Admin user '{normalizedSeedUsername}': username or cedula is already assigned to non-Admin user Id={conflictingNonAdmin.Id} (Role={conflictingNonAdmin.Role}).");
            }

            var newAdmin = new Core.Entities.User
            {
                Cedula = normalizedSeedUsername,
                Username = normalizedSeedUsername,
                Name = effectiveSeedName,
                FullName = effectiveSeedName,
                PasswordHash = Core.Security.PasswordHasher.HashPassword(seedPassword),
                Role = Core.Entities.UserRole.Admin,
                IsActive = true,
                MustChangePassword = true, // 8.9-B1: rotación obligatoria en el primer login,
                                           // aunque la clave provenga del instalador
                SecurityStamp = Guid.NewGuid().ToString("N")
            };
            salesDb.Users.Add(newAdmin);
            salesDb.SaveChanges();
            AppLogger.LogStart($"[Seed] Created customized admin user: {normalizedSeedUsername} ({effectiveSeedName})");
        }

        // #3: When a custom AdminSeedUsername is configured, deactivate the EF HasData default
        // 'admin' row (only if its PasswordHash is still empty) and exclude it from backfilling
        // so it never becomes an active account holding AdminSeedPassword.
        Core.Entities.User? excludedDefaultAdmin = null;
        if (seedLower != "admin")
        {
            var defaultAdmin = salesDb.Users.FirstOrDefault(u =>
                u.Role == Core.Entities.UserRole.Admin &&
                u.Username.ToLower() == "admin");
            if (defaultAdmin != null && string.IsNullOrWhiteSpace(defaultAdmin.PasswordHash))
            {
                if (defaultAdmin.IsActive)
                {
                    defaultAdmin.IsActive = false;
                    salesDb.SaveChanges();
                    AppLogger.LogStart($"[Seed] Deactivated unused default 'admin' user because custom AdminSeedUsername '{normalizedSeedUsername}' is configured.");
                }
                excludedDefaultAdmin = defaultAdmin;
            }
        }

        // Ensure ALL Admin users in the system have valid security stamp and password hash if missing (never forcibly reactivate inactive admins)
        var allAdmins = salesDb.Users.Where(u => u.Role == Core.Entities.UserRole.Admin).ToList();
        bool modifiedAdmins = false;
        foreach (var admin in allAdmins)
        {
            bool isExcludedDefaultAdmin = excludedDefaultAdmin != null && ReferenceEquals(admin, excludedDefaultAdmin);
            if (!isExcludedDefaultAdmin && string.IsNullOrWhiteSpace(admin.PasswordHash))
            {
                admin.PasswordHash = Core.Security.PasswordHasher.HashPassword(seedPassword);
                admin.MustChangePassword = true;
                modifiedAdmins = true;
                AppLogger.LogStart($"[Seed] Set seed password hash for Admin user: {admin.Username} ({admin.Cedula}) with MustChangePassword=true");
            }
            if (!isExcludedDefaultAdmin && string.IsNullOrWhiteSpace(admin.SecurityStamp))
            {
                admin.SecurityStamp = Guid.NewGuid().ToString("N");
                modifiedAdmins = true;
            }
        }
        if (modifiedAdmins)
        {
            salesDb.SaveChanges();
        }
    }

    /// <summary>
    /// Converge the default payment methods with the legacy seed names created by the first
    /// migration ("Cash" and "Card"). Renaming the legacy row instead of inserting a second
    /// default keeps a single physical method per currency, which the drawer auto-open path
    /// requires when a sale completes without an explicit MethodBalances payload.
    /// </summary>
    private static List<PaymentMethod> EnsureDefaultPaymentMethods(Sales.Module.Data.SalesDbContext salesDb)
    {
        var defaults = Sales.Module.PaymentMethodDefaults.CreateDefault();
        var existing = salesDb.PaymentMethods
            .Where(method => !method.IsDeleted)
            .ToList();

        var legacyNamesByDefaultName = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Efectivo"] = new[] { "Cash" },
            ["Tarjeta (Punto de Venta)"] = new[] { "Card" },
            ["Transferencia / Pago Móvil"] = new[] { "Transfer" }
        };

        var changed = false;
        foreach (var defaultMethod in defaults)
        {
            var current = existing.FirstOrDefault(method =>
                string.Equals(method.Name, defaultMethod.Name, StringComparison.OrdinalIgnoreCase));

            if (current is null &&
                legacyNamesByDefaultName.TryGetValue(defaultMethod.Name, out var legacyNames))
            {
                var legacy = existing.FirstOrDefault(method =>
                    legacyNames.Any(legacyName =>
                        string.Equals(method.Name, legacyName, StringComparison.OrdinalIgnoreCase)));
                if (legacy is not null)
                {
                    legacy.Name = defaultMethod.Name;
                    legacy.IsActive = true;
                    legacy.IsCash = defaultMethod.IsCash;
                    legacy.RequiresReference = defaultMethod.RequiresReference;
                    current = legacy;
                    changed = true;
                }
            }

            if (current is null)
            {
                salesDb.PaymentMethods.Add(defaultMethod);
                existing.Add(defaultMethod);
                changed = true;
                continue;
            }

            if (legacyNamesByDefaultName.TryGetValue(defaultMethod.Name, out var legacyDuplicates))
            {
                foreach (var duplicate in existing.Where(method =>
                    !ReferenceEquals(method, current) &&
                    legacyDuplicates.Any(legacyName =>
                        string.Equals(method.Name, legacyName, StringComparison.OrdinalIgnoreCase))))
                {
                    duplicate.IsDeleted = true;
                    duplicate.IsActive = false;
                    changed = true;
                }
            }

            if (string.IsNullOrWhiteSpace(current.Currency) &&
                !string.IsNullOrWhiteSpace(defaultMethod.Currency))
            {
                current.Currency = defaultMethod.Currency;
                changed = true;
            }

            if (current.DisplayOrder == 0 && defaultMethod.DisplayOrder > 0)
            {
                current.DisplayOrder = defaultMethod.DisplayOrder;
                changed = true;
            }
        }

        if (changed)
        {
            salesDb.SaveChanges();
            AppLogger.LogStart("[Seed] Ensured default payment methods (Efectivo, Tarjeta PDV, Transferencia/Pago Movil, Divisas USD).");
        }

        return existing.Where(method => !method.IsDeleted).ToList();
    }

    /// <summary>
    /// P0 (S2/S4): converge la configuracion real del punto de venta. Asegura los metodos digitales
    /// TDD/TDC/BIOpago con sus reglas activas (0.75%, 2.50%, 2.70%), y los dos gastos operativos
    /// mensuales ($1.60 mantenimiento de cuenta TDC y $41.12 gastos del POS). Es idempotente: no
    /// renombra, borra ni desactiva metodos historicos, no crea una regla para un metodo que ya
    /// tiene alguna (activa o inactiva) y usa la descripcion exacta como clave natural de los gastos.
    /// </summary>
    internal static void EnsureP0CommissionAndOperatingExpenseDefaults(
        Sales.Module.Data.SalesDbContext salesDb,
        List<PaymentMethod>? preloadedActiveMethods = null)
    {
        ArgumentNullException.ThrowIfNull(salesDb);

        var effectiveFromUtc = DateTime.UtcNow.Date;
        // The recurring charge starts with the current Venezuelan month; do not apply the P0
        // configuration retroactively to prior months.
        var venezuelaToday = Core.Helpers.TimeZoneHelper.GetVenezuelaDate();
        var effectiveFromDate = new DateOnly(venezuelaToday.Year, venezuelaToday.Month, 1);
        var existingMethods = preloadedActiveMethods ?? salesDb.PaymentMethods
            .Where(method => !method.IsDeleted)
            .ToList();
        var nextDisplayOrder = existingMethods.Count == 0
            ? 1
            : existingMethods.Max(method => method.DisplayOrder) + 1;

        // 1) Metodos digitales reales. Un metodo existente con el mismo nombre se conserva tal
        // cual: la semilla nunca renombra, borra ni desactiva filas historicas.
        var methodsByName = new Dictionary<string, PaymentMethod>(StringComparer.OrdinalIgnoreCase);
        var methodsChanged = false;
        foreach (var (name, _) in P0CommissionMethods)
        {
            var method = existingMethods.FirstOrDefault(candidate =>
                string.Equals(candidate.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));

            if (method is null)
            {
                method = new PaymentMethod
                {
                    Name = name,
                    IsActive = true,
                    IsCash = false,
                    RequiresReference = true,
                    DisplayOrder = nextDisplayOrder++,
                    IsDeleted = false,
                    Currency = Sales.Module.PaymentMethodCurrencyResolver.LocalCurrency
                };
                salesDb.PaymentMethods.Add(method);
                existingMethods.Add(method);
                methodsChanged = true;
            }

            methodsByName[name] = method;
        }

        if (methodsChanged)
        {
            // Los Ids son necesarios para asociar reglas y gastos: se persisten antes de seguir.
            salesDb.SaveChanges();
            AppLogger.LogStart("[Seed] Ensured P0 payment methods (TDD, TDC, BIOpago).");
        }

        // 2) Reglas por transaccion. Cualquier regla existente para el metodo es configuracion del
        // administrador, activa o inactiva y sin importar su vigencia: la semilla no crea una
        // segunda regla ni resucita una comision que fue desactivada. Jamas se asigna comision a
        // efectivo ni al metodo generico legacy "Tarjeta (Punto de Venta)".
        var candidateMethodIds = P0CommissionMethods
            .Select(item => methodsByName[item.Name])
            .Where(method => !method.IsCash && !method.IsDeleted)
            .Select(method => method.Id)
            .ToList();
        var methodsWithRules = salesDb.PaymentMethodFeeRules
            .AsNoTracking()
            .Where(rule => candidateMethodIds.Contains(rule.PaymentMethodId))
            .Select(rule => rule.PaymentMethodId)
            .Distinct()
            .ToList();

        var rulesChanged = false;
        foreach (var (name, percentage) in P0CommissionMethods)
        {
            var method = methodsByName[name];
            if (method.IsCash || method.IsDeleted)
            {
                continue;
            }

            // El indice unico (PaymentMethodId, EffectiveFromUtc) sigue protegiendo una carrera
            // entre instancias; el guard por metodo evita incluso intentar la insercion.
            if (methodsWithRules.Contains(method.Id))
            {
                continue;
            }

            var now = DateTime.UtcNow;
            salesDb.PaymentMethodFeeRules.Add(new PaymentMethodFeeRule
            {
                PaymentMethodId = method.Id,
                FeeType = PaymentMethodFeeType.Percentage,
                Percentage = percentage,
                FixedAmount = null,
                CurrencyCode = "USD",
                EffectiveFromUtc = effectiveFromUtc,
                EffectiveToUtc = null,
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            });
            rulesChanged = true;
        }

        if (rulesChanged)
        {
            salesDb.SaveChanges();
            AppLogger.LogStart("[Seed] Ensured P0 payment method commission rules (TDD 0.75%, TDC 2.50%, BIOpago 2.70%).");
        }

        // 3) Gastos operativos mensuales. La descripcion exacta es la clave de idempotencia: si ya
        // existe un gasto activo equivalente, se omite.
        const string tdcMaintenanceDesc = "Mantenimiento de cuenta TDC";
        const string posMonthlyDesc = "Gastos mensuales del POS";
        var existingExpenseDescriptions = salesDb.OperatingExpenses
            .AsNoTracking()
            .Where(expense => expense.Description == tdcMaintenanceDesc || expense.Description == posMonthlyDesc)
            .Select(expense => expense.Description)
            .ToHashSet(StringComparer.Ordinal);

        var expensesChanged = EnsureOperatingExpense(
            salesDb,
            tdcMaintenanceDesc,
            monthlyAmountUsd: 1.60m,
            paymentMethodId: methodsByName["Tarjeta de Crédito (TDC)"].Id,
            effectiveFromDate,
            existingExpenseDescriptions);
        expensesChanged |= EnsureOperatingExpense(
            salesDb,
            posMonthlyDesc,
            monthlyAmountUsd: 41.12m,
            paymentMethodId: null,
            effectiveFromDate,
            existingExpenseDescriptions);

        if (expensesChanged)
        {
            salesDb.SaveChanges();
            AppLogger.LogStart("[Seed] Ensured P0 monthly operating expenses (TDC maintenance $1.60, POS $41.12).");
        }
    }

    private static readonly (string Name, decimal Percentage)[] P0CommissionMethods =
    {
        ("Tarjeta de Débito (TDD)", 0.75m),
        ("Tarjeta de Crédito (TDC)", 2.50m),
        ("BIOpago", 2.70m)
    };

    private static bool EnsureOperatingExpense(
        Sales.Module.Data.SalesDbContext salesDb,
        string description,
        decimal monthlyAmountUsd,
        int? paymentMethodId,
        DateOnly effectiveFromDate,
        HashSet<string> existingExpenseDescriptions)
    {
        // Any row with the canonical description is the idempotency key, including an inactive
        // one: a restart must not resurrect a charge the admin deliberately disabled.
        if (existingExpenseDescriptions.Contains(description))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        salesDb.OperatingExpenses.Add(new OperatingExpense
        {
            Description = description,
            MonthlyAmountUsd = monthlyAmountUsd,
            MonthlyAmountLocal = null,
            LocalCurrencyCode = null,
            PaymentMethodId = paymentMethodId,
            EffectiveFromDate = effectiveFromDate,
            EffectiveToDate = null,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        return true;
    }
}
