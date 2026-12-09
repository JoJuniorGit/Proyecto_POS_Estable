using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.Sync;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Sync;

/// <summary>
/// Handoff 04-B: ventas offline del Desktop, outbox real, idempotencia, cuarentena, día de negocio
/// provisional y regresión del modo online.
/// </summary>
public class DesktopOfflineSalesTests
{
    private static readonly DateTime FixedNow = new(2026, 12, 9, 16, 30, 0, DateTimeKind.Utc);

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "cc-pos-offline-sales-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // El runner de tests en Windows puede retener el handle del WAL unos ms.
        }
    }

    private static async Task<(SqliteLocalStore Store, OfflineSalesService Offline, SyncSnapshotProductDto Product, string Directory)> CreateStoreAsync(
        decimal stock = 10m,
        bool allowNegativeStock = true,
        decimal retail = 10m)
    {
        var directory = CreateTempDirectory();
        var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));

        var product = new SyncSnapshotProductDto
        {
            SyncId = Guid.CreateVersion7(),
            SKU = "SKU-OFFLINE",
            Name = "Producto offline",
            IsActive = true,
            HasWholesale = false,
            UnitOfMeasure = "Und",
            StockQuantity = stock,
            PriceUsd = retail,
            PriceRetailUsd = retail,
            PriceWholesaleUsd = retail,
            ActivePriceVersion = new SyncSnapshotPriceVersionDto
            {
                SyncId = Guid.CreateVersion7(),
                VersionNumber = 1,
                PriceUsd = retail,
                PriceRetailUsd = retail,
                PriceWholesaleUsd = retail,
                Source = "Manual",
                EffectiveAtUtc = FixedNow.AddDays(-1),
                CreatedAtUtc = FixedNow.AddDays(-1)
            }
        };

        var checksum = SyncSnapshotChecksum.Compute(new[] { product }, Array.Empty<SyncSnapshotCategoryDto>());
        await store.ApplySnapshotAsync(new LocalSnapshotData(
            new[] { product },
            Array.Empty<SyncSnapshotCategoryDto>(),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Core.Constants.SettingKeys.AllowNegativeStock] = allowNegativeStock ? "True" : "False",
                [Core.Constants.SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath",
                [Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor] = "true"
            },
            new SyncSnapshotExchangeRateDto
            {
                SyncId = Guid.CreateVersion7(),
                Rate = 50m,
                Date = DateOnly.FromDateTime(FixedNow),
                EffectiveAtUtc = FixedNow.AddHours(-1),
                CreatedAtUtc = FixedNow.AddHours(-1),
                Source = "Bcv"
            },
            1,
            "1",
            checksum));

        await store.SavePaymentMethodsAsync(new List<PaymentMethodDto>
        {
            new() { Id = 1, Name = "Efectivo Bs.S", IsCash = true, IsActive = true, Currency = "VES", DisplayOrder = 1 },
            new() { Id = 3, Name = "Efectivo USD", IsCash = true, IsActive = true, Currency = "USD", DisplayOrder = 2 }
        }, CancellationToken.None);

        var offline = new OfflineSalesService(store, () => FixedNow);
        return (store, offline, product, directory);
    }

    private static async Task<(int SaleId, int LocalProductId, SaleDto Sale)> StartAndAddAsync(
        SqliteLocalStore store,
        OfflineSalesService offline,
        SyncSnapshotProductDto product,
        decimal quantity)
    {
        var quickInfo = await store.GetQuickInfoBySkuAsync(product.SKU)
            ?? throw new InvalidOperationException("El producto del snapshot no se encontró en el store.");
        var sale = await offline.StartSaleAsync(cashierId: 1);
        sale = await offline.AddItemAsync(sale.Id, quickInfo.Id, quantity, 50m);
        return (sale.Id, quickInfo.Id, sale);
    }

    private static async Task<int> SellAsync(
        SqliteLocalStore store,
        OfflineSalesService offline,
        SyncSnapshotProductDto product,
        decimal quantity,
        decimal amountUsd,
        decimal amountBsS)
    {
        var (saleId, _, _) = await StartAndAddAsync(store, offline, product, quantity);
        var payments = new[] { new SalePaymentDto(1, amountUsd, amountBsS, null) };
        return await offline.CompleteSaleAsync(saleId, 50m, payments, cashierId: 1, isPendingPickup: false);
    }

    [Fact]
    public async Task OfflineSale_PersistsAfterRestart_AndSyncsOnce()
    {
        var (store, offline, product, directory) = await CreateStoreAsync();
        try
        {
            var invoice = await SellAsync(store, offline, product, quantity: 2m, amountUsd: 20m, amountBsS: 1000m);
            Assert.Equal(0, invoice);

            var databasePath = store.DatabasePath;
            var restarted = new SqliteLocalStore(databasePath);
            var sales = await restarted.GetLocalSalesAsync(null, null, null, 50);
            var sale = Assert.Single(sales);
            Assert.Equal(LocalSaleStatus.Pending, sale.Status);
            Assert.Null(sale.InvoiceNumber);
            Assert.Equal(20m, sale.TotalUsd);
            Assert.Equal(1000m, sale.TotalBsS);

            var stockAfterSale = await TestStoreAccess.ReadStockAsync(restarted, product.SyncId);
            Assert.Equal(8m, stockAfterSale);

            var api = new FakeSyncApi
            {
                OnPush = request => AppliedResponse(request, hubSaleId: 77, invoiceNumber: 12, businessDay: "2026-12-05")
            };
            var engine = new SyncEngine(restarted, api);

            var first = await engine.SyncAsync(Guid.CreateVersion7());
            Assert.Equal(1, first.PushedChanges);

            var confirmed = Assert.Single(await restarted.GetLocalSalesAsync(null, null, null, 50));
            Assert.Equal(LocalSaleStatus.Confirmed, confirmed.Status);
            Assert.Equal(12, confirmed.InvoiceNumber);
            Assert.Equal(new DateOnly(2026, 12, 5), confirmed.BusinessDay);
            Assert.Equal(new DateOnly(2026, 12, 5), await restarted.GetLastKnownBusinessDayAsync());

            var second = await engine.SyncAsync(Guid.CreateVersion7());
            Assert.Equal(0, second.PushedChanges);
            Assert.Single(api.PushCalls);
            Assert.Equal(1, await TestStoreAccess.CountRowsAsync(databasePath, "local_sales"));
            Assert.Equal(8m, await TestStoreAccess.ReadStockAsync(restarted, product.SyncId));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSale_Replay_NoDuplicate()
    {
        var (store, offline, product, directory) = await CreateStoreAsync();
        try
        {
            await SellAsync(store, offline, product, quantity: 1m, amountUsd: 10m, amountBsS: 500m);

            var api = new FakeSyncApi
            {
                OnPush = request => ResultResponse(request, SyncPushStatuses.Duplicate, hubSaleId: 5, invoiceNumber: 9)
            };
            var engine = new SyncEngine(store, api);

            await engine.SyncAsync(Guid.CreateVersion7());
            var replay = await engine.SyncAsync(Guid.CreateVersion7());

            Assert.Equal(0, replay.PushedChanges);
            Assert.Single(api.PushCalls);
            Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50));
            Assert.Equal(9, Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50)).InvoiceNumber);
            Assert.Equal(9m, await TestStoreAccess.ReadStockAsync(store, product.SyncId));
            Assert.Equal(1, await TestStoreAccess.CountRowsAsync(store.DatabasePath, "local_stock_movements"));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSale_NegativeStock_AllowedWhenSettingOn()
    {
        var (store, offline, product, directory) = await CreateStoreAsync(stock: 1m, allowNegativeStock: true);
        try
        {
            var (saleId, _, sale) = await StartAndAddAsync(store, offline, product, quantity: 3m);
            Assert.Equal(3m, sale.Items.Single().Quantity);

            var payments = new[] { new SalePaymentDto(1, 30m, 1500m, null) };
            Assert.Equal(0, await offline.CompleteSaleAsync(saleId, 50m, payments, 1, false));

            Assert.Equal(-2m, await TestStoreAccess.ReadStockAsync(store, product.SyncId));
            Assert.Equal(LocalSaleStatus.Pending, Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50)).Status);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSale_QuarantineOnReject_VisibleAndRetryable()
    {
        var (store, offline, product, directory) = await CreateStoreAsync(stock: 1m, allowNegativeStock: false);
        try
        {
            await SellAsync(store, offline, product, quantity: 2m, amountUsd: 20m, amountBsS: 1000m);

            var api = new FakeSyncApi
            {
                OnPush = request => ResultResponse(request, SyncPushStatuses.Conflict, error: "Stock insuficiente para 'Producto offline'.")
            };
            var engine = new SyncEngine(store, api);
            await engine.SyncAsync(Guid.CreateVersion7());

            var quarantined = Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50));
            Assert.Equal(LocalSaleStatus.Quarantined, quarantined.Status);
            Assert.Contains("Stock insuficiente", quarantined.ConflictReason);
            Assert.Equal(1, await store.GetQuarantinedSaleCountAsync());

            var history = await offline.GetLocalHistoryAsync(null, null, null, includeConfirmed: false, limit: 50);
            var historySale = Assert.Single(history);
            Assert.True(historySale.CanRetrySync);

            Assert.True(await offline.RetryLocalSaleAsync(quarantined.SyncId));

            api.OnPush = request => AppliedResponse(request, hubSaleId: 8, invoiceNumber: 4, businessDay: "2026-12-09");
            await new SyncEngine(store, api).SyncAsync(Guid.CreateVersion7());

            var confirmed = Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50));
            Assert.Equal(LocalSaleStatus.Confirmed, confirmed.Status);
            Assert.Null(confirmed.ConflictReason);
            Assert.Equal(0, await store.GetQuarantinedSaleCountAsync());
            Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSale_BusinessDayProvisional_CorrectedByHub()
    {
        var (store, offline, product, directory) = await CreateStoreAsync();
        try
        {
            await store.SetLastKnownBusinessDayAsync(new DateOnly(2026, 12, 1));
            await SellAsync(store, offline, product, quantity: 1m, amountUsd: 10m, amountBsS: 500m);

            var localSale = Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50));
            Assert.Equal(new DateOnly(2026, 12, 1), localSale.BusinessDay);

            var api = new FakeSyncApi
            {
                OnPush = request => AppliedResponse(request, hubSaleId: 3, invoiceNumber: 2, businessDay: "2026-12-05")
            };
            await new SyncEngine(store, api).SyncAsync(Guid.CreateVersion7());

            Assert.Equal(
                new DateOnly(2026, 12, 5),
                Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50)).BusinessDay);

            api.Pulls.Enqueue(new SyncPullResponse
            {
                NextSequence = 2,
                HasMore = false,
                Changes = new List<SyncChangeDto>
                {
                    new()
                    {
                        Sequence = 2,
                        DeviceId = Guid.CreateVersion7(),
                        ClientChangeId = Guid.CreateVersion7(),
                        EntityType = SyncEntityTypes.SaleBusinessDayCorrected,
                        EntitySyncId = localSale.SyncId,
                        Operation = "Append",
                        Payload = JsonSerializer.SerializeToElement(new
                        {
                            saleSyncId = localSale.SyncId,
                            declaredBusinessDay = "2026-12-05",
                            businessDay = "2026-12-06"
                        })
                    }
                }
            });

            await new SyncEngine(store, api).SyncAsync(Guid.CreateVersion7());

            Assert.Equal(
                new DateOnly(2026, 12, 6),
                Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50)).BusinessDay);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSale_NoPrint_NoInvoiceDisplay()
    {
        var (store, offline, product, directory) = await CreateStoreAsync();
        try
        {
            var (saleId, _, _) = await StartAndAddAsync(store, offline, product, quantity: 1m);
            var payments = new[] { new SalePaymentDto(1, 10m, 500m, null) };

            var invoice = await offline.CompleteSaleAsync(saleId, 50m, payments, 1, false);
            Assert.Equal(0, invoice);

            var pending = Assert.Single(await store.GetLocalSalesAsync(null, null, null, 50));
            Assert.Null(pending.InvoiceNumber);
            Assert.Equal(LocalSaleStatus.Pending, pending.Status);

            var history = await offline.GetLocalHistoryAsync(null, null, null, includeConfirmed: false, limit: 50);
            Assert.Null(Assert.Single(history).InvoiceNumber);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSalePayload_OmitsLocalCost_SoHubUsesCanonicalCost()
    {
        var (store, offline, product, directory) = await CreateStoreAsync();
        try
        {
            await SellAsync(store, offline, product, quantity: 1m, amountUsd: 10m, amountBsS: 500m);

            var outbox = Assert.Single(await store.GetDueOutboxAsync(FixedNow, 10));
            using var document = JsonDocument.Parse(outbox.PayloadJson);
            var item = document.RootElement.GetProperty("items")[0];

            // El snapshot local no expone costo: el payload no debe mandar el 0 local y debe
            // dejar que el hub resuelva `item.UnitCostUSD ?? product.CostPriceUSD`.
            Assert.False(
                item.TryGetProperty("unitCostUsd", out var cost)
                && cost.ValueKind != JsonValueKind.Null);

            // 06-B (A): la versión que produjo el precio viaja al hub.
            Assert.Equal(
                product.ActivePriceVersion!.SyncId.ToString("D"),
                item.GetProperty("priceVersionSyncId").GetString());
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OfflineSale_MixedPayments_ChangeIsDual()
    {
        var (store, offline, product, directory) = await CreateStoreAsync();
        try
        {
            var (saleId, _, sale) = await StartAndAddAsync(store, offline, product, quantity: 2m);
            Assert.Equal(1000m, sale.TotalBsS);

            // 10 USD + 600 Bs.S cubre el total efectivo (1000) y deja 100 Bs.S = 2 USD de vuelto.
            var payments = new[]
            {
                new SalePaymentDto(3, 10m, 500m, null),
                new SalePaymentDto(1, 2m, 600m, null)
            };

            var preview = await offline.GetCheckoutPreviewAsync(saleId, 50m, payments);
            Assert.True(preview.IsFullyPaid);
            Assert.Equal(1100m, preview.TotalPaidBsS);
            Assert.Equal(100m, preview.ChangeDueBsS);
            Assert.Equal(2m, preview.ChangeDueUSD);
            Assert.Equal(0m, preview.RoundingAdjustment);

            Assert.Equal(0, await offline.CompleteSaleAsync(saleId, 50m, payments, 1, false));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OnlineMode_Checkout_Unchanged()
    {
        var saleResponse = new SaleDto
        {
            Id = 41,
            Status = "Pending",
            CustomerName = "Consumidor Final",
            PriceListType = "Retail",
            Items = new List<SaleItemDto>(),
            Payments = new List<Core.DTOs.SalePaymentDto>()
        };

        var handler = new JsonHandler("api/sales/start", saleResponse);
        var service = new SalesService(new HttpClient(handler) { BaseAddress = new Uri("https://localhost:5001/") });

        var sale = await service.StartSaleAsync();
        Assert.Equal(41, sale.Id);
        Assert.Equal("Pending", sale.Status);
        Assert.Single(handler.Requests);

        // Sin OfflineSalesService inyectado, una falla de transporte NO se convierte en venta local.
        var failing = new SalesService(new HttpClient(new ThrowingHandler(new HttpRequestException("connection refused")))
        {
            BaseAddress = new Uri("https://localhost:5001/")
        });
        await Assert.ThrowsAsync<HttpRequestException>(() => failing.StartSaleAsync());
    }

    // ── Respuestas fake del hub ────────────────────────────────────────────────────────────────

    private static SyncPushResponse AppliedResponse(
        SyncPushRequest request,
        int hubSaleId,
        int? invoiceNumber,
        string businessDay)
        => ResultResponse(request, SyncPushStatuses.Applied, hubSaleId, invoiceNumber, businessDay: businessDay);

    private static SyncPushResponse ResultResponse(
        SyncPushRequest request,
        string status,
        int? hubSaleId = null,
        int? invoiceNumber = null,
        string businessDay = "2026-12-09",
        string? error = null)
        => new()
        {
            Items = request.Changes.Select(change => new SyncPushItemResult
            {
                ClientChangeId = change.ClientChangeId,
                Status = status,
                Result = hubSaleId is null
                    ? null
                    : JsonSerializer.SerializeToElement(new
                    {
                        saleSyncId = change.EntitySyncId,
                        saleId = hubSaleId.Value,
                        invoiceNumber,
                        businessDay,
                        businessDayCorrected = false,
                        status,
                        reason = error
                    }),
                Error = error
            }).ToList()
        };

    private sealed class FakeSyncApi : ISyncApiClient
    {
        public Func<SyncPushRequest, SyncPushResponse> OnPush { get; set; } = _ => new SyncPushResponse();

        public List<SyncPushRequest> PushCalls { get; } = new();

        public Queue<SyncPullResponse> Pulls { get; } = new();

        public Task<SyncPushResponse> PushAsync(SyncPushRequest request, CancellationToken cancellationToken = default)
        {
            PushCalls.Add(request);
            return Task.FromResult(OnPush(request));
        }

        public Task<SyncPullResponse> PullAsync(
            Guid deviceId,
            long afterSequence,
            int limit,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Pulls.Count > 0
                ? Pulls.Dequeue()
                : new SyncPullResponse { NextSequence = afterSequence, HasMore = false });

        public Task<SyncSnapshotDto> GetSnapshotPageAsync(
            Guid deviceId,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("El snapshot ya está aplicado en el store local.");
    }

    private sealed class JsonHandler : HttpMessageHandler
    {
        private readonly string _path;
        private readonly object _payload;

        public JsonHandler(string path, object payload)
        {
            _path = path;
            _payload = payload;
        }

        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri?.AbsolutePath ?? string.Empty);
            if (!string.Equals(request.RequestUri?.AbsolutePath, $"/{_path}", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(_payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                    System.Text.Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception) => _exception = exception;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw _exception;
    }

    /// <summary>Consultas directas de verificación (stock y filas) sin ampliar la superficie pública.</summary>
    private static class TestStoreAccess
    {
        public static async Task<decimal> ReadStockAsync(SqliteLocalStore store, Guid productSyncId)
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store.DatabasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT stock_quantity FROM products WHERE sync_id = $syncId";
            command.Parameters.AddWithValue("$syncId", productSyncId.ToString("D"));
            var value = await command.ExecuteScalarAsync() as string;
            return decimal.Parse(value ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        }

        public static async Task<int> CountRowsAsync(string databasePath, string table)
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            var value = await command.ExecuteScalarAsync();
            return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
