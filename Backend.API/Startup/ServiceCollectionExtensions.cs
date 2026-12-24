using System;
using System.Linq;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Inventory.Module.Services.Ocr;
using Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Backend.API.Hubs;
using Backend.API.Services;
using Backend.API.Services.Sync;

namespace Backend.API.Startup;

public static class ServiceCollectionExtensions
{
    public static WebApplicationBuilder AddBackendServices(this WebApplicationBuilder builder, string? connectionString)
    {
        builder.Services.AddDbContext<InventoryDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                npgsql.EnableRetryOnFailure(3);
            })
                .ConfigureWarnings(w => w.Throw(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));

        builder.Services.AddDbContext<Sales.Module.Data.SalesDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
            {
                npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery);
                npgsql.EnableRetryOnFailure(3);
            })
                .ConfigureWarnings(w => w.Throw(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));

        builder.Services.AddMemoryCache(options =>
        {
            options.SizeLimit = builder.Configuration.GetValue<int>("MemoryCache:SizeLimit", 10000);
        });
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.AddScoped<ITokenService, TokenService>();
        builder.Services.AddScoped<ISecurityStampValidator, SecurityStampValidator>();
        builder.Services.AddSingleton<IServiceRestartCoordinator, ServiceRestartCoordinator>();
        var customPasswordBlacklist = builder.Configuration.GetSection("SecuritySettings:PasswordBlacklist").Get<string[]>();
        builder.Services.AddSingleton<Core.Interfaces.IPasswordPolicyService>(new Core.Services.PasswordPolicyService(customPasswordBlacklist));
        builder.Services.AddSingleton<INetworkDiscoveryService, NetworkDiscoveryService>();
        builder.Services.AddScoped<IInventoryService, InventoryService>();
        builder.Services.AddScoped<IProductManagementService>(sp => (InventoryService)sp.GetRequiredService<IInventoryService>());
        // 8.179-T1 (S2): CRUD de categorías jerárquicas del catálogo.
        builder.Services.AddScoped<ICategoryService, CategoryService>();
        // 8.180-T1 (T1): sesiones de conteo físico ciego del Paso 6 — ciclo de vida, descuadre y
        // apply atómico de ajustes.
        builder.Services.AddScoped<IStockCountService, StockCountService>();
        // 8.177-T2: Centro de Auditoría del Kardex — consulta unificada activa + archivo, KPIs y
        // exportación con encabezado legal.
        builder.Services.AddScoped<IStockKardexService, StockKardexService>();
        builder.Services.AddScoped<ISupplierProductSimilaritySearch, PostgresSupplierProductSimilaritySearch>();
        builder.Services.AddScoped<ISupplierInvoiceService, SupplierInvoiceService>();
        // 06-E: parser/comparador de listas de precio de proveedor en el hub (D2=A).
        builder.Services.AddScoped<IPriceListService, PriceListService>();
        // 8.147-T2: OCR de facturas de proveedor — motor Tesseract, preprocesado OpenCV y
        // decodificadores de imagen/PDF. El motor es singleton (Lazy internamente) y lo consume
        // el endpoint de extracción (T4).
        builder.Services.AddSingleton<ImagePreprocessor>();
        builder.Services.AddSingleton<IOcrEngine>(_ => new TesseractOcrEngine());
        builder.Services.AddSingleton<ImagePageDecoder>();
        builder.Services.AddSingleton<PdfPageDecoder>();
        builder.Services.AddSingleton<DocumentPageDecoder>();
        builder.Services.AddSingleton<InvoiceTableParser>();
        builder.Services.AddScoped<IOcrExtractionService, OcrExtractionService>();
        builder.Services.AddScoped<IReservationService, Inventory.Module.Services.ReservationService>();
        builder.Services.AddScoped<ISystemSettingsService, SystemSettingsService>();
        // Handoff 01: journal de sync del hub, aplicación por política de entidad y alias local->global.
        builder.Services.AddScoped<ISyncEntityHandler, SystemSettingSyncHandler>();
        // Handoff 02: catálogo, categorías y versiones de precio.
        builder.Services.AddScoped<ISyncEntityHandler, ProductSyncHandler>();
        builder.Services.AddScoped<ISyncEntityHandler, CategorySyncHandler>();
        builder.Services.AddScoped<ISyncEntityHandler, ProductPriceVersionSyncHandler>();
        // Handoff 03: venta offline append-only con stock por movimientos y cuarentena.
        builder.Services.AddScoped<ISyncEntityHandler, SaleSyncHandler>();
        builder.Services.AddScoped<SyncService>();
        builder.Services.AddScoped<SyncAliasService>();
        builder.Services.AddScoped<SyncReconciliationService>();
        // 8.211-T1 (S1/S2/S3): perfil monetario configurable (contrato, persistencia y API).
        builder.Services.AddScoped<IMonetaryProfileService, MonetaryProfileService>();
        // 8.211-T2a (S4): tasas manuales por par (USD/VES sigue en ExchangeRateHistory).
        builder.Services.AddScoped<ICurrencyRateService, CurrencyRateService>();
        // 8.211-T3c3a (S11): guarda de transición del régimen monetario (solo lectura).
        builder.Services.AddScoped<IMonetaryTransitionGuard, MonetaryTransitionGuard>();
        // 8.211-T2b (S5): conversión central con identidad exacta y precisión por moneda destino.
        builder.Services.AddScoped<IMonetaryConversionService, MonetaryConversionService>();
        // Paso 14 (F2-S1/S4): Estado de Resultados con ventana UTC de la Zona Horaria Global y
        // moneda de reporte según el régimen (Dual USD / Single primaria).
        builder.Services.AddScoped<Sales.Module.Interfaces.IProfitabilityService, Sales.Module.Services.ProfitabilityService>();
        // Paso 14 (F3-S2/F3-S5): exportacion server-side CSV/XLSX con detalle de Caja Chica.
        builder.Services.AddScoped<Sales.Module.Interfaces.IProfitabilityExportService, Sales.Module.Services.ProfitabilityExportService>();
        // Paso 15 (S1-S7): rotacion y stock muerto on-demand; el catalogo se resuelve por IInventoryService.
        builder.Services.AddScoped<Sales.Module.Interfaces.IInventoryRotationService, Sales.Module.Services.InventoryRotationService>();
        builder.Services.AddScoped<ITimeZoneProvider, Core.Services.TimeZoneProvider>();
        builder.Services.AddScoped<IExchangeRateHistoryService, ExchangeRateHistoryService>();
        builder.Services.AddScoped<IInventoryHealthProbe, InventoryHealthProbe>();
        builder.Services.AddScoped<ISalesHealthProbe, Sales.Module.Services.SalesHealthProbe>();
        builder.Services.AddScoped<IUserService, Sales.Module.Services.UserService>();
        builder.Services.AddScoped<Core.Interfaces.IAuthService, Sales.Module.Services.AuthService>();
        builder.Services.AddScoped<Sales.Module.Interfaces.ISalesService, Sales.Module.Services.SalesService>();
        // 8.159-T1 (CLEAN-04, REQ-CHC-01): cálculo del checkout-preview extraído del controlador.
        builder.Services.AddScoped<Sales.Module.Interfaces.ICheckoutCalculationService, Sales.Module.Services.CheckoutCalculationService>();
        builder.Services.AddScoped<Sales.Module.Interfaces.ICashDrawerService, Sales.Module.Services.CashDrawerService>();
        builder.Services.AddScoped<Sales.Module.Services.CashAdvanceCoordinator>();
        // 8.187-T2 (F2a, S1/S2): perfil crediticio y solvencia en tiempo real del cliente para el
        // checkout a crédito (cupo disponible, utilización, mora dinámica y bloqueos). Lo consume
        // el cierre de venta a crédito y el endpoint de perfil crediticio.
        builder.Services.AddScoped<Sales.Module.Interfaces.ICreditService, Sales.Module.Services.CreditService>();
        builder.Services.AddScoped<Sales.Module.Interfaces.IReceivablesExportService, Sales.Module.Services.ReceivablesExportService>();
        // 8.188-T2a (F2a, S1/S3/S5): caja chica bimonetaria — registro atomico con valoracion
        // dual server-side, liquidez fisica por moneda, autorizacion jerarquica y anulacion
        // compensatoria con snapshots congelados.
        builder.Services.AddScoped<Sales.Module.Interfaces.IPettyCashService, Sales.Module.Services.PettyCashService>();
        // 8.187-T6 (H1, S3/S4): barrido periódico de cartera — materializa Vencida y aplica la
        // suspensión/reactivación automática por mora de forma idempotente (intervalo
        // CreditMora:IntervalHours, default 6 h; cubre el barrido diario).
        builder.Services.AddHostedService<Backend.API.Jobs.CreditMoraJob>();
        builder.Services.AddScoped<Sales.Module.Interfaces.IPaymentMethodService, Sales.Module.Services.PaymentMethodService>();
        // Paso 14 (F3-S1): CRUD de reglas de comisión de medios de pago (Admin) con vigencia,
        // validación monetaria y baja lógica.
        builder.Services.AddScoped<Sales.Module.Interfaces.IPaymentMethodFeeRuleService, Sales.Module.Services.PaymentMethodFeeRuleService>();
        builder.Services.AddScoped<Sales.Module.Interfaces.IPaymentMethodNotifier, Backend.API.Services.SignalRPaymentMethodNotifier>();
        builder.Services.AddScoped<Sales.Module.Interfaces.ICashDrawerChangedNotifier, Backend.API.Services.SignalRCashDrawerNotifier>();
        // 8.211-T3c3b3 (S7/S11): prepara el catálogo de métodos de pago en la moneda primaria al
        // configurar un perfil Single en una instalación nueva (idempotente, caché y SignalR).
        builder.Services.AddScoped<IMonetaryPaymentMethodSeeder, Sales.Module.Services.MonetaryPaymentMethodSeeder>();
        builder.Services.AddScoped<Sales.Module.Interfaces.IHoldOrderNotifier, Backend.API.Services.SignalRHoldOrderNotifier>();
        // 8.150-T4 (design D6): fuente unica de los tiempos de autorizaciones remotas. El mismo
        // TTL se inyecta en el token service, el coordinator y el servicio de estado, de modo que
        // la ventana de consumo no pueda divergir de la expiracion del token.
        var authorizationRequestTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue<int?>("Authorization:RequestTimeoutSeconds") ?? 60);
        var authorizationTokenTtl = TimeSpan.FromSeconds(builder.Configuration.GetValue<int?>("Authorization:TokenTtlSeconds") ?? 60);
        builder.Services.AddScoped<Sales.Module.Interfaces.IAuthorizationService>(sp =>
            new Sales.Module.Services.AuthorizationService(
                sp.GetRequiredService<Sales.Module.Data.SalesDbContext>(),
                authorizationRequestTimeout,
                authorizationTokenTtl));
        builder.Services.AddScoped<Backend.API.Services.IAuthorizationTokenService>(sp =>
            new Backend.API.Services.AuthorizationTokenService(builder.Configuration, authorizationTokenTtl));
        builder.Services.AddScoped<Sales.Module.Interfaces.IAuthorizationNotifier, Backend.API.Services.SignalRAuthorizationNotifier>();
        builder.Services.AddScoped<Backend.API.Services.IAuthorizationCoordinator>(sp =>
            new Backend.API.Services.AuthorizationCoordinator(
                sp.GetRequiredService<Sales.Module.Interfaces.IAuthorizationService>(),
                sp.GetRequiredService<Backend.API.Services.IAuthorizationTokenService>(),
                sp.GetRequiredService<Sales.Module.Interfaces.IAuthorizationNotifier>(),
                sp.GetRequiredService<Sales.Module.Data.SalesDbContext>(),
                authorizationTokenTtl));
        // 8.150-T6 (design D6): barrido periodico de expiraciones. El job solo notifica
        // (ExpireStaleAsync audita y hace push); intervalo Authorization:ExpirySweepSeconds,
        // default 5 s.
        builder.Services.AddHostedService<Backend.API.Jobs.AuthorizationExpiryJob>();
        builder.Services.AddScoped<Sales.Module.Interfaces.IDailyClosureService, Sales.Module.Services.DailyClosureService>();
        builder.Services.AddScoped<Sales.Module.Interfaces.ISalesAuditService, Sales.Module.Services.SalesAuditService>();
        builder.Services.AddScoped<Core.Interfaces.ITodayExchangeRateProvider, Backend.API.Services.TodayExchangeRateProvider>();
        var idempotencyTtlHours = builder.Configuration.GetValue<double?>("Idempotency:TtlHours") ?? 24.0;
        builder.Services.AddScoped<Core.Interfaces.IIdempotencyService>(sp =>
            new Sales.Module.Services.IdempotencyService(
                sp.GetRequiredService<Sales.Module.Data.SalesDbContext>(),
                TimeSpan.FromHours(idempotencyTtlHours)));
        builder.Services.AddScoped<Backend.API.Services.IExchangeRateWriteService, Backend.API.Services.ExchangeRateWriteService>();
        builder.Services.AddHostedService<Backend.API.Jobs.IdempotencyCleanupJob>();
        builder.Services.AddHostedService<Backend.API.Jobs.ReservationExpiryJob>();

        builder.Services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssembly(typeof(Sales.Module.Services.SalesService).Assembly);
            cfg.RegisterServicesFromAssembly(typeof(Inventory.Module.Services.InventoryService).Assembly);
        });

        builder.Services.AddHttpClient<BcvScraperService>();
        builder.Services.AddHostedService<Backend.API.Services.CacheMetricsLoggerService>();
        // 8.157 (SEC-07): filtro global de hubs que revalida el sello de seguridad por conexión e
        // invocación (rechaza reconexiones automáticas con tokens revocados).
        builder.Services.AddSignalR(options => options.AddFilter<StampValidationHubFilter>());

        builder.Services.Configure<Core.Configuration.SystemSettingsOptions>(builder.Configuration.GetSection(Core.Configuration.SystemSettingsOptions.SectionName));

        var jwtKey = builder.Configuration["JWT_SETTINGS_KEY"]
                  ?? builder.Configuration["JwtSettings:Key"]
                  ?? Environment.GetEnvironmentVariable("JWT_SETTINGS_KEY");

        if (string.IsNullOrWhiteSpace(jwtKey) || jwtKey.Length < 32)
        {
            if (builder.Environment.IsDevelopment())
            {
                jwtKey = "POS_System_Default_Development_Secret_Key_At_Least_32_Chars!";
            }
            else
            {
                throw new InvalidOperationException("CRITICAL: JWT Secret Key (JWT_SETTINGS_KEY or JwtSettings:Key) must be configured in production and must be at least 32 characters long.");
            }
        }
        else if (!builder.Environment.IsDevelopment() && (jwtKey.Contains("Default_Development_Secret_Key") || jwtKey.Equals("ddf95c83c01224202681eee4525087512ece338e47f4c4897b6c5d72459b8795", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("CRITICAL: Default or historically leaked development JWT secret key cannot be used in production environments.");
        }

        var jwtIssuer = builder.Configuration["JwtSettings:Issuer"] ?? "SolucionesPos";
        var jwtAudience = builder.Configuration["JwtSettings:Audience"] ?? "PosClient";

        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            // 8.203 (auditoría H-02): fuera de Development el default es exigir HTTPS para la
            // metadata JWT. El transporte Web ya se fuerza en PipelineExtensions cuando hay cert.
            options.RequireHttpsMetadata = builder.Configuration.GetValue<bool>(
                "SecuritySettings:RequireHttpsMetadata",
                !builder.Environment.IsDevelopment());
            options.SaveToken = true;
            options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(jwtKey)),
                ValidateIssuer = true,
                ValidIssuer = jwtIssuer,
                ValidateAudience = true,
                ValidAudience = jwtAudience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero
            };
            options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                    {
                        context.Token = accessToken;
                    }
                    else if (string.IsNullOrEmpty(context.Token))
                    {
                        if (context.Request.Cookies.TryGetValue("pos_jwt", out var cookieToken) && !string.IsNullOrWhiteSpace(cookieToken))
                        {
                            context.Token = cookieToken;
                        }
                    }
                    return Task.CompletedTask;
                }
            };
        });

        // Paso 14 (F3-S1): políticas nombradas de la API de rentabilidad. Los controladores
        // históricos con [Authorize(Roles = ...)] conservan su comportamiento.
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("RequireAdminOrManager", policy => policy.RequireRole("Admin", "Manager"));
            options.AddPolicy("RequireAdmin", policy => policy.RequireRole("Admin"));
        });

        builder.Services.AddControllers(options =>
        {
            options.Filters.Add<Backend.API.Filters.ModelStateValidationFilter>();
            // 8.143: conserva el sufijo "Async" en el nombre de acción. El default de MVC lo elimina
            // (GetByIdAsync -> "GetById") y CreatedAtAction(nameof(GetByIdAsync)) deja de resolver la
            // ruta: "No route matches the supplied values" se lanza al formatear la respuesta,
            // después de persistir, y el POST responde 409 con el registro ya creado (falso error
            // de "Error al Agregar" en el modal de productos del cliente WPF).
            options.SuppressAsyncSuffixInActionNames = false;
        }).AddJsonOptions(x =>
        {
            x.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            x.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        });

        builder.Services.AddOpenApi();
        builder.Services.AddHostedService<Backend.API.Jobs.StockMovementArchiverJob>();
        builder.Services.AddHostedService<Backend.API.Jobs.BcvExchangeRateJob>();
        builder.Services.AddHostedService<Backend.API.Jobs.OutboxProcessorJob>();

        builder.Services.AddSingleton<Backend.API.Services.ChannelReceiptPrintQueue>();
        builder.Services.AddSingleton<Sales.Module.Receipts.IReceiptPrintQueue>(
            sp => sp.GetRequiredService<Backend.API.Services.ChannelReceiptPrintQueue>());
        builder.Services.AddSingleton<Backend.API.Metrics.RequestMetricsRegistry>();
        builder.Services.AddSingleton<Backend.API.Services.IAuthorizationHubRateLimiter, Backend.API.Services.AuthorizationHubRateLimiter>();
        builder.Services.AddSingleton<Sales.Module.Receipts.IReceiptDocumentRenderer, Sales.Module.Receipts.SaleReceiptRenderer>();
        builder.Services.AddScoped<Sales.Module.Receipts.ISalesReceiptService, Sales.Module.Receipts.SalesReceiptService>();
        builder.Services.AddHostedService<Backend.API.Jobs.ReceiptPrintBackgroundService>();

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status429TooManyRequests;

            options.AddPolicy("AuthRateLimit", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));

            // Handoff 05: el pairing remoto se expone a internet; claim e info tienen límites
            // propios por IP además del bloqueo por código que aplica PairingController.
            var pairingClaimPermit = Math.Max(1, builder.Configuration.GetValue<int>("RateLimiting:PairingClaimPerMinute", 10));
            options.AddPolicy("PairingClaimRateLimit", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = pairingClaimPermit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));

            var pairingInfoPermit = Math.Max(1, builder.Configuration.GetValue<int>("RateLimiting:PairingInfoPerMinute", 30));
            options.AddPolicy("PairingInfoRateLimit", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = pairingInfoPermit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));

            var generalApiPermit = Math.Max(1, builder.Configuration.GetValue<int>("RateLimiting:GeneralApiRateLimit", 200));

            options.AddPolicy("GeneralApiRateLimit", httpContext =>
                System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                    {
                        PermitLimit = generalApiPermit,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0
                    }));
        });

        var allowedOriginsConfig = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
        var allowedOriginsSet = new HashSet<string>(allowedOriginsConfig, StringComparer.OrdinalIgnoreCase);

        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
            {
                if (allowedOriginsSet.Count > 0)
                {
                    policy.WithOrigins(allowedOriginsSet.ToArray())
                          .AllowAnyMethod()
                          .AllowAnyHeader()
                          .AllowCredentials();
                    return;
                }

                policy.SetIsOriginAllowed(origin =>
                {
                    if (string.IsNullOrWhiteSpace(origin)) return false;

                    if (Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                    {
                        var host = uri.Host;
                        int port = uri.Port;
                        bool isAllowedPort = port == 5000 || port == 5001 || port == 5173 || port == 80 || port == 443 || port == 4173;
                        if (!isAllowedPort) return false;

                        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals("127.0.0.1") || host.Equals("::1"))
                            return true;

                        if (!builder.Environment.IsDevelopment()) return false;

                        if (System.Net.IPAddress.TryParse(host, out var ip))
                        {
                            var bytes = ip.GetAddressBytes();
                            if (bytes.Length == 4)
                            {
                                if (bytes[0] == 10) return true;
                                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
                                if (bytes[0] == 192 && bytes[1] == 168) return true;
                            }
                        }
                    }
                    return false;
                })
                .AllowAnyMethod()
                .AllowAnyHeader()
                .AllowCredentials();
            });
        });

        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            // En el despliegue con reverse proxy el proxy corre en el mismo host. Se declara
            // explícitamente loopback para que X-Forwarded-For/Proto se apliquen y el pairing
            // no confunda una conexión remota con una local.
            options.KnownProxies.Add(System.Net.IPAddress.Loopback);
            options.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);

            var knownProxiesConfig = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>();
            if (knownProxiesConfig != null)
            {
                foreach (var proxy in knownProxiesConfig)
                {
                    if (System.Net.IPAddress.TryParse(proxy, out var ip))
                    {
                        options.KnownProxies.Add(ip);
                    }
                }
            }

            var knownNetworksConfig = builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>();
            if (knownNetworksConfig != null)
            {
                foreach (var net in knownNetworksConfig)
                {
                    if (System.Net.IPNetwork.TryParse(net, out var parsedNet))
                    {
                        options.KnownIPNetworks.Add(parsedNet);
                    }
                }
            }
        });

        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
            options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
        });

        return builder;
    }
}
