using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.Sync;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Sync;

/// <summary>04-C: catálogo editable offline, versiones append-only y facturas diferidas.</summary>
public class DesktopOfflineCatalogTests
{
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "cc-pos-offline-catalog", Guid.NewGuid().ToString("N"));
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
        }
    }

    private static (SyncSnapshotProductDto Product, SyncSnapshotCategoryDto Category) CreateSnapshotItems(
        decimal retail = 10m,
        string sku = "PROD-1")
    {
        var category = new SyncSnapshotCategoryDto
        {
            SyncId = Guid.CreateVersion7(),
            Name = "Abarrotes",
            NormalizedName = "ABARROTES"
        };

        var product = new SyncSnapshotProductDto
        {
            SyncId = Guid.CreateVersion7(),
            SKU = sku,
            Name = "Producto",
            Description = "Descripción",
            IsActive = true,
            UnitOfMeasure = "Und",
            PriceUsd = retail,
            PriceRetailUsd = retail,
            PriceWholesaleUsd = retail,
            PriceBsS = retail * 50m,
            MinWholesaleQuantity = 6m,
            ConversionFactor = 1m,
            CategorySyncIds = new List<Guid> { category.SyncId },
            ActivePriceVersion = new SyncSnapshotPriceVersionDto
            {
                SyncId = Guid.CreateVersion7(),
                VersionNumber = 1,
                PriceUsd = retail,
                PriceRetailUsd = retail,
                PriceWholesaleUsd = retail,
                ProfitMarginRetail = 100m,
                ProfitMarginWholesale = 100m,
                Source = "Manual",
                EffectiveAtUtc = DateTime.UtcNow.AddDays(-1),
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            }
        };

        return (product, category);
    }

    private static LocalSnapshotData CreateSnapshot(SyncSnapshotProductDto product, SyncSnapshotCategoryDto category)
    {
        var products = new[] { product };
        var categories = new[] { category };
        return new LocalSnapshotData(
            products,
            categories,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Core.Constants.SettingKeys.Pricing.DefaultCashBsRoundingRule] = "ExactMath",
                [Core.Constants.SettingKeys.Pricing.DefaultEnforceMinimumMarginFloor] = "true"
            },
            new SyncSnapshotExchangeRateDto
            {
                SyncId = Guid.CreateVersion7(),
                Rate = 50m,
                Date = DateOnly.FromDateTime(DateTime.UtcNow),
                EffectiveAtUtc = DateTime.UtcNow.AddHours(-1),
                CreatedAtUtc = DateTime.UtcNow.AddHours(-1),
                Source = "Bcv"
            },
            ServerSequence: 10,
            SnapshotVersion: "10",
            Checksum: SyncSnapshotChecksum.Compute(products, categories));
    }

    private static async Task<(SqliteLocalStore Store, string Directory, SyncSnapshotProductDto Product)> CreateStoreAsync(
        decimal retail = 10m,
        string sku = "PROD-1")
    {
        var directory = CreateTempDirectory();
        var (product, category) = CreateSnapshotItems(retail, sku);
        var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
        await store.ApplySnapshotAsync(CreateSnapshot(product, category));
        return (store, directory, product);
    }

    private static OfflineProductData ProductData(string sku, decimal retail, decimal margin = 100m, string name = "Nuevo") => new()
    {
        Name = name,
        Sku = sku,
        Description = string.Empty,
        IsActive = true,
        PriceRetailUsd = retail,
        PriceWholesaleUsd = retail,
        ProfitMarginRetail = margin,
        ProfitMarginWholesale = margin
    };

    [Fact]
    public async Task ProductCreateOffline_MergedBySku_OnSync()
    {
        var (store, directory, _) = await CreateStoreAsync();
        try
        {
            var created = await store.CreateLocalProductAsync(ProductData("SKU-NUEVO", 12m), categoryLocalIds: null);
            var localSyncId = (await store.GetProductSyncIdAsync(created.Id))!.Value;
            var globalSyncId = Guid.CreateVersion7();

            var api = new FakeSyncApi
            {
                OnItem = item => new SyncPushItemResult
                {
                    ClientChangeId = item.ClientChangeId,
                    Status = SyncPushStatuses.Applied,
                    Result = JsonSerializer.SerializeToElement(new
                    {
                        merged = true,
                        globalSyncId,
                        sku = "SKU-NUEVO",
                        stale = false
                    })
                }
            };

            var engine = new SyncEngine(store, api);
            await engine.SyncAsync(Guid.NewGuid());

            Assert.Single(api.Pushes);
            Assert.Equal(SyncEntityTypes.Product, api.Pushes[0].Changes[0].EntityType);
            Assert.Equal(globalSyncId, await store.GetProductSyncIdAsync(created.Id));
            var notices = await store.GetMergeNoticesAsync(includeAcknowledged: false);
            Assert.Single(notices);
            Assert.Equal(localSyncId, notices[0].LocalSyncId);
            Assert.Equal(globalSyncId, notices[0].GlobalSyncId);

            var paged = await store.GetProductsPagedAsync(null, 1, 50, "active", "name", false, null);
            Assert.Equal(2, paged.TotalCount);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task PriceUpdateOffline_CreatesNewVersion_NoInPlaceMutation()
    {
        var (store, directory, product) = await CreateStoreAsync(retail: 10m, sku: "PROD-1");
        try
        {
            var local = await store.GetProductByLocalIdAsync(1);
            Assert.NotNull(local);

            await store.UpdateLocalProductAsync(local!.Id, ProductData("PROD-1", 12m, margin: 20m), categoryLocalIds: null);

            var history = await store.GetLocalPriceHistoryAsync(local.Id);
            Assert.Equal(2, history.Count);
            Assert.Equal(2, history[0].VersionNumber);
            Assert.True(history[0].IsActive);
            Assert.Equal(12m, history[0].PriceRetailUsd);
            Assert.Equal(1, history[1].VersionNumber);
            Assert.False(history[1].IsActive);
            Assert.Equal(10m, history[1].PriceRetailUsd);

            var due = await store.GetDueOutboxAsync(DateTime.UtcNow.AddMinutes(1), 100);
            var versionChange = due.Single(item => item.EntityType == SyncEntityTypes.ProductPriceVersion);
            using var versionPayload = JsonDocument.Parse(versionChange.PayloadJson);
            Assert.Equal(product.SyncId, versionPayload.RootElement.GetProperty("productSyncId").GetGuid());
            Assert.Equal(2, versionPayload.RootElement.GetProperty("versionNumber").GetInt32());
            var productChange = due.Single(item => item.EntityType == SyncEntityTypes.Product);
            using var productPayload = JsonDocument.Parse(productChange.PayloadJson);
            Assert.Equal(JsonValueKind.Null, productPayload.RootElement.GetProperty("prices").ValueKind);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task ProductMerge_UpdatesLocalAlias_NoDuplicate()
    {
        var (store, directory, _) = await CreateStoreAsync();
        try
        {
            var created = await store.CreateLocalProductAsync(ProductData("SKU-MERGE", 15m), null);
            var localSyncId = (await store.GetProductSyncIdAsync(created.Id))!.Value;
            var globalSyncId = Guid.CreateVersion7();
            var saleSyncId = Guid.CreateVersion7();

            await store.EnqueueOutboxAsync(new LocalOutboxItem(
                Guid.CreateVersion7(),
                SyncEntityTypes.Sale,
                saleSyncId,
                "Append",
                JsonSerializer.Serialize(new
                {
                    items = new[] { new { productSyncId = localSyncId, quantity = 1m } },
                    movements = new[] { new { productSyncId = localSyncId, quantityChange = -1m } }
                }),
                null,
                DateTime.UtcNow,
                LocalOutboxStatus.Pending,
                0,
                null,
                null));

            await store.MergeLocalProductAsync(localSyncId, globalSyncId);
            await store.MergeLocalProductAsync(localSyncId, globalSyncId);

            Assert.Equal(globalSyncId, await store.GetProductSyncIdAsync(created.Id));
            var quick = await store.GetQuickInfoBySkuAsync("SKU-MERGE");
            Assert.NotNull(quick);
            Assert.Equal(created.Id, quick!.Id);

            var due = await store.GetDueOutboxAsync(DateTime.UtcNow.AddMinutes(1), 100);
            var sale = due.Single(item => item.EntityType == SyncEntityTypes.Sale);
            using var payload = JsonDocument.Parse(sale.PayloadJson);
            Assert.Equal(globalSyncId, payload.RootElement.GetProperty("items")[0].GetProperty("productSyncId").GetGuid());
            Assert.Equal(globalSyncId, payload.RootElement.GetProperty("movements")[0].GetProperty("productSyncId").GetGuid());
            Assert.Single(await store.GetMergeNoticesAsync(includeAcknowledged: false));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SupplierInvoiceOffline_ConfirmAndSync_LinksGlobalProduct()
    {
        var (store, directory, _) = await CreateStoreAsync();
        try
        {
            var staged = await store.StageLocalSupplierInvoiceAsync(new LocalSupplierInvoiceDraft(
                SupplierId: 5,
                SupplierRifOrNit: "J-123",
                SupplierCommercialName: "Proveedor",
                InvoiceNumber: null,
                Currency: "USD",
                AppliedRate: 1m,
                StageIdempotencyKey: "stage-key-1",
                Lines: new[]
                {
                    new LocalSupplierInvoiceLineDraft(null, "PROD-1", "Caja", 2m, 5m)
                }));

            Assert.True(staged.Id >= SqliteLocalStore.LocalSupplierInvoiceIdFloor);
            var line = Assert.Single(staged.Lines);
            Assert.NotNull(line.ResolvedProductId);

            var confirmed = await store.ConfirmLocalSupplierInvoiceAsync(
                staged.Id,
                new ConfirmSupplierInvoiceRequestDto(
                    new[] { new ConfirmLineDto(line.Id, true, 30m, 20m) },
                    AppliedRate: 1m,
                    Currency: "USD"));
            Assert.Equal("PendingSync", confirmed.Status);

            var before = await store.GetProductByLocalIdAsync(line.ResolvedProductId!.Value);
            Assert.Equal(10m, before!.PriceRetailUSD);

            var handler = new RecordingHandler();
            var invoices = new SupplierInvoiceService(new HttpClient(handler) { BaseAddress = new Uri("http://hub/") });
            var replay = new PendingSupplierInvoiceSync(store, invoices);

            var count = await replay.PushPendingAsync();

            Assert.True(count == 1, await ReadInvoiceErrorAsync(store.DatabasePath));
            var after = await store.GetLocalSupplierInvoiceAsync(staged.Id);
            Assert.Equal("Confirmed", after!.Status);

            Assert.Contains(handler.Calls, call => call.Method == "POST" && call.Path == "api/supplier-invoices");
            Assert.Contains(handler.Calls, call => call.Path.Contains("/lines/7/link-product", StringComparison.Ordinal));
            Assert.Contains(handler.Calls, call => call.Path == "api/supplier-invoices/42/confirm");
            Assert.Equal("stage-key-1", handler.Calls[0].IdempotencyKey);
            var confirmCall = handler.Calls.Single(call => call.Path == "api/supplier-invoices/42/confirm");
            Assert.Contains("\"lineId\":7", confirmCall.Body, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SensitiveOperation_RequiresOnline()
    {
        var (store, directory, _) = await CreateStoreAsync();
        try
        {
            var inner = new Mock<IProductService>();
            inner.Setup(service => service.DeleteAsync(It.IsAny<int>(), true))
                .ThrowsAsync(new HttpRequestException("hub apagado"));
            inner.Setup(service => service.ApplyBulkPricesAsync(It.IsAny<BulkPriceUpdateRequestDto>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("hub apagado"));
            inner.Setup(service => service.CreateAsync(It.IsAny<CreateProductDto>()))
                .ThrowsAsync(new HttpRequestException("hub apagado"));

            var service = new LocalFirstProductService(inner.Object, store);

            await Assert.ThrowsAsync<HttpRequestException>(() => service.DeleteAsync(1, hardDelete: true));
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                service.ApplyBulkPricesAsync(new BulkPriceUpdateRequestDto()));

            var created = await service.CreateAsync(new CreateProductDto
            {
                Name = "Offline",
                SKU = "SKU-OFF",
                PriceRetailUSD = 9m,
                PriceUSD = 9m,
                IsActive = true
            });
            Assert.True(created.Id > 0);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task OnlineProductWrites_UseHubOnly()
    {
        var (store, directory, product) = await CreateStoreAsync();
        try
        {
            var expected = new ProductDto { Id = 777, Name = "Online", SKU = "SKU-ONLINE" };
            var inner = new Mock<IProductService>();
            inner.Setup(service => service.CreateAsync(It.IsAny<CreateProductDto>())).ReturnsAsync(expected);

            var service = new LocalFirstProductService(inner.Object, store);
            var created = await service.CreateAsync(new CreateProductDto { Name = "Online", SKU = "SKU-ONLINE" });

            Assert.Equal(777, created.Id);
            Assert.Equal(0, await store.GetOutboxCountAsync());
            Assert.NotNull(await store.GetProductByLocalIdAsync(1));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    private static async Task<string> ReadInvoiceErrorAsync(string databasePath)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status || ' | ' || COALESCE(error, 'sin error') FROM local_supplier_invoices";
        return (await command.ExecuteScalarAsync()) as string ?? "sin fila";
    }

    private sealed class FakeSyncApi : ISyncApiClient
    {
        public Func<SyncPushItem, SyncPushItemResult> OnItem { get; set; } = item => new SyncPushItemResult
        {
            ClientChangeId = item.ClientChangeId,
            Status = SyncPushStatuses.Applied
        };

        public List<SyncPushRequest> Pushes { get; } = new();

        public Task<SyncPushResponse> PushAsync(SyncPushRequest request, CancellationToken cancellationToken = default)
        {
            Pushes.Add(request);
            return Task.FromResult(new SyncPushResponse
            {
                Items = request.Changes.Select(OnItem).ToList()
            });
        }

        public Task<SyncPullResponse> PullAsync(
            Guid deviceId,
            long afterSequence,
            int limit,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new SyncPullResponse());

        public Task<SyncSnapshotDto> GetSnapshotPageAsync(
            Guid deviceId,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("El snapshot ya existe en este test.");
    }

    private sealed record RecordedCall(string Method, string Path, string Body, string? IdempotencyKey);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public List<RecordedCall> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath.TrimStart('/') ?? string.Empty;
            if (request.RequestUri?.Query is { Length: > 1 } query)
            {
                path += query;
            }

            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            request.Headers.TryGetValues("Idempotency-Key", out var keys);
            Calls.Add(new RecordedCall(
                request.Method.Method,
                path,
                body,
                keys?.FirstOrDefault()));

            if (request.Method == HttpMethod.Get && path.StartsWith("api/products?", StringComparison.Ordinal))
            {
                return Json(new
                {
                    items = new[]
                    {
                        new { id = 99, name = "Producto", sku = "PROD-1", isActive = true, priceRetailUSD = 10m }
                    },
                    totalCount = 1
                });
            }

            if (request.Method == HttpMethod.Post && path == "api/supplier-invoices")
            {
                return Json(StagedDetail());
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/link-product", StringComparison.Ordinal))
            {
                return Json(StagedDetail());
            }

            if (request.Method == HttpMethod.Post && path == "api/supplier-invoices/42/confirm")
            {
                return Json(new
                {
                    id = 42,
                    supplierId = 5,
                    status = "Applied",
                    currency = "USD",
                    appliedRate = 1m,
                    lines = Array.Empty<object>()
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static object StagedDetail() => new
        {
            id = 42,
            supplierId = 5,
            status = "Draft",
            currency = "USD",
            appliedRate = 1m,
            lines = new[]
            {
                new
                {
                    id = 7,
                    barcode = "PROD-1",
                    name = "Caja",
                    quantity = 2m,
                    unitCostDocument = 5m,
                    unitCostUSD = 5m,
                    status = "Update",
                    resolvedProductId = (int?)null,
                    isApproved = true,
                    matchMethod = "Barcode",
                    conversionFactor = 1m
                }
            }
        };

        private static HttpResponseMessage Json(object payload)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
            };
    }
}
