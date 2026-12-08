using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.Common;
using Core.DTOs;
using Desktop.Client.Sync;
using Xunit;

namespace CommandCenter.Tests.Sync;

public class DesktopLocalStoreTests
{
    private static string CreateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "cc-pos-offline-tests", Guid.NewGuid().ToString("N"));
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

    private static (SyncSnapshotProductDto Product, SyncSnapshotCategoryDto Category) CreateSnapshotItems(
        decimal retail = 10m,
        string sku = "SKU-1",
        string name = "Producto")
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
            Name = name,
            Description = "Descripción",
            IsActive = true,
            HasWholesale = true,
            UnitOfMeasure = "Und",
            PriceUsd = retail,
            PriceRetailUsd = retail,
            PriceWholesaleUsd = retail - 1m,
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
                PriceWholesaleUsd = retail - 1m,
                ProfitMarginRetail = 100m,
                ProfitMarginWholesale = 90m,
                Source = "Manual",
                EffectiveAtUtc = DateTime.UtcNow.AddDays(-1),
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            }
        };

        return (product, category);
    }

    private static LocalSnapshotData CreateSnapshot(
        SyncSnapshotProductDto product,
        SyncSnapshotCategoryDto category,
        long serverSequence = 10,
        string? checksum = null)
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
            serverSequence,
            serverSequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            checksum ?? SyncSnapshotChecksum.Compute(products, categories));
    }

    [Fact]
    public async Task LocalStore_PersistsSnapshot_AfterRestart()
    {
        var directory = CreateTempDirectory();
        var databasePath = Path.Combine(directory, "local.db");
        try
        {
            var (product, category) = CreateSnapshotItems(retail: 12.50m);
            var snapshot = CreateSnapshot(product, category);

            var first = new SqliteLocalStore(databasePath);
            await first.ApplySnapshotAsync(snapshot);

            // "Reinicio": una instancia nueva abre el mismo archivo y debe ver el catálogo completo.
            var restarted = new SqliteLocalStore(databasePath);
            var state = await restarted.GetSnapshotStateAsync();
            Assert.True(state.HasSnapshot);
            Assert.Equal(10, state.LastPulledSequence);
            Assert.Equal(snapshot.Checksum, state.Checksum);

            var quickInfo = await restarted.GetQuickInfoBySkuAsync("sku-1");
            Assert.NotNull(quickInfo);
            Assert.Equal("Producto", quickInfo!.Name);
            Assert.Equal(12.50m, quickInfo.PriceRetailUSD);
            Assert.Equal(625m, quickInfo.PriceBsS); // 12.50 * 50 = 625, techo canónico
            Assert.Equal(50m, await restarted.GetCurrentRateAsync());

            var categories = await restarted.GetCategoriesAsync();
            Assert.Single(categories);
            Assert.Equal("Abarrotes", categories[0].Name);
            Assert.Equal(0, categories[0].Depth);

            var paginated = await restarted.GetProductsPagedAsync(null, 1, 20, "active", "name", false, null);
            Assert.Equal(1, paginated.TotalCount);
            var dto = Assert.Single(paginated.Items);
            Assert.Single(dto.Categories);
            Assert.Equal(category.Name, dto.Categories[0].Name);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Snapshot_Roundtrip_ReconstructsCatalogAndPrices_WithChecksum()
    {
        var directory = CreateTempDirectory();
        try
        {
            var (product, category) = CreateSnapshotItems();
            var snapshot = CreateSnapshot(product, category, serverSequence: 42);
            var api = new FakeSyncApiClient
            {
                SnapshotPage = ToSnapshotPage(snapshot)
            };

            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var engine = new SyncEngine(store, api);

            var result = await engine.SyncAsync(Guid.CreateVersion7());

            Assert.True(result.SnapshotCompleted);
            Assert.True(result.HasSnapshot);
            Assert.Equal(42, result.Cursor);
            Assert.Equal(42, (await store.GetSnapshotStateAsync()).LastPulledSequence);
            Assert.Single(api.PullCalls);
            Assert.NotNull(await store.GetQuickInfoBySkuAsync(product.SKU));
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task Snapshot_ChecksumMismatch_LeavesStoreUntouched()
    {
        var directory = CreateTempDirectory();
        try
        {
            var (product, category) = CreateSnapshotItems();
            var snapshot = CreateSnapshot(product, category, checksum: "checksum-invalido");
            var api = new FakeSyncApiClient { SnapshotPage = ToSnapshotPage(snapshot) };
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var engine = new SyncEngine(store, api);

            await Assert.ThrowsAsync<SyncSnapshotIntegrityException>(() => engine.SyncAsync(Guid.CreateVersion7()));

            Assert.False((await store.GetSnapshotStateAsync()).HasSnapshot);
            Assert.Null(await store.GetQuickInfoBySkuAsync(product.SKU));
            Assert.Empty(api.PullCalls);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SyncPull_AppliesCatalogDeltas_AndAdvancesCursor()
    {
        var directory = CreateTempDirectory();
        try
        {
            var (product, category) = CreateSnapshotItems(retail: 10m);
            var snapshot = CreateSnapshot(product, category, serverSequence: 10);
            var api = new FakeSyncApiClient { SnapshotPage = ToSnapshotPage(snapshot) };
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var engine = new SyncEngine(store, api);
            var deviceId = Guid.CreateVersion7();

            await engine.SyncAsync(deviceId);

            var now = DateTime.UtcNow;
            var productVersionSyncId = Guid.CreateVersion7();
            api.PullResponses.Enqueue(new SyncPullResponse
            {
                NextSequence = 20,
                HasMore = false,
                Changes = new List<SyncChangeDto>
                {
                    Change(
                        SyncEntityTypes.Product,
                        product.SyncId,
                        new
                        {
                            sku = product.SKU,
                            name = "Producto editado",
                            isActive = true,
                            isGroupHeader = false,
                            unitOfMeasure = "Und",
                            hasWholesale = true,
                            minWholesaleQuantity = 6,
                            conversionFactor = 1,
                            updatedAtUtc = now,
                            prices = new
                            {
                                versionSyncId = Guid.CreateVersion7(),
                                priceUsd = 12m,
                                priceRetailUsd = 12m,
                                priceWholesaleUsd = 11m,
                                profitMarginRetail = 100m,
                                profitMarginWholesale = 90m,
                                source = "Manual",
                                effectiveAtUtc = now,
                                createdAtUtc = now
                            }
                        }),
                    Change(
                        SyncEntityTypes.ProductPriceVersion,
                        productVersionSyncId,
                        new
                        {
                            productSyncId = product.SyncId,
                            versionSyncId = productVersionSyncId,
                            versionNumber = 3,
                            priceUsd = 15m,
                            priceRetailUsd = 15m,
                            priceWholesaleUsd = 14m,
                            profitMarginRetail = 110m,
                            profitMarginWholesale = 95m,
                            source = "PriceList",
                            effectiveAtUtc = now.AddMinutes(1),
                            createdAtUtc = now.AddMinutes(1),
                            hasWholesale = true,
                            minWholesaleQuantity = 6
                        }),
                    Change(
                        SyncEntityTypes.SystemSetting,
                        SyncIdentity.ForSystemSetting(Core.Constants.SettingKeys.Invoicing.Enabled),
                        new { key = Core.Constants.SettingKeys.Invoicing.Enabled, value = "true" }),
                    Change(
                        SyncEntityTypes.ExchangeRate,
                        Guid.CreateVersion7(),
                        new
                        {
                            rate = 60m,
                            date = now.ToString("yyyy-MM-dd"),
                            effectiveAtUtc = now.AddMinutes(2),
                            createdAtUtc = now.AddMinutes(2),
                            source = "Bcv"
                        }),
                    Change(
                        SyncEntityTypes.Category,
                        Guid.CreateVersion7(),
                        new { name = "Bebidas", parentCategorySyncId = category.SyncId })
                }
            });

            var result = await engine.SyncAsync(deviceId);

            Assert.False(result.SnapshotCompleted);
            Assert.Equal(5, result.PulledChanges);
            Assert.Equal(20, (await store.GetSnapshotStateAsync()).LastPulledSequence);

            var quickInfo = await store.GetQuickInfoBySkuAsync(product.SKU);
            Assert.NotNull(quickInfo);
            Assert.Equal("Producto editado", quickInfo!.Name);
            Assert.Equal(15m, quickInfo.PriceRetailUSD);
            Assert.Equal(900m, quickInfo.PriceBsS); // 15 * 60 (tasa aplicada en el mismo lote)
            Assert.Equal(60m, await store.GetCurrentRateAsync());
            Assert.Equal("true", await store.GetSettingAsync(Core.Constants.SettingKeys.Invoicing.Enabled));

            var categories = await store.GetCategoriesAsync();
            Assert.Contains(categories, candidate => candidate.Name == "Bebidas" && candidate.Depth == 1);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [Fact]
    public async Task SyncPull_SkipsOwnChanges()
    {
        var directory = CreateTempDirectory();
        try
        {
            var (product, category) = CreateSnapshotItems(retail: 10m);
            var snapshot = CreateSnapshot(product, category);
            var api = new FakeSyncApiClient { SnapshotPage = ToSnapshotPage(snapshot) };
            var store = new SqliteLocalStore(Path.Combine(directory, "local.db"));
            var engine = new SyncEngine(store, api);
            var deviceId = Guid.CreateVersion7();

            await engine.SyncAsync(deviceId);

            var ownChangeId = Guid.CreateVersion7();
            await store.EnqueueOutboxAsync(new LocalOutboxItem(
                ownChangeId,
                SyncEntityTypes.Product,
                product.SyncId,
                "Upsert",
                "{}",
                null,
                DateTime.UtcNow,
                LocalOutboxStatus.Pending,
                0,
                null,
                null));

            api.PullResponses.Enqueue(new SyncPullResponse
            {
                NextSequence = 11,
                HasMore = false,
                Changes = new List<SyncChangeDto>
                {
                    Change(
                        SyncEntityTypes.Product,
                        product.SyncId,
                        new
                        {
                            sku = product.SKU,
                            name = "No debe aplicarse",
                            isActive = true,
                            prices = new
                            {
                                priceRetailUsd = 99m,
                                profitMarginRetail = 100m,
                                source = "Manual",
                                effectiveAtUtc = DateTime.UtcNow.AddHours(1),
                                createdAtUtc = DateTime.UtcNow.AddHours(1)
                            }
                        },
                        deviceId: deviceId,
                        clientChangeId: ownChangeId)
                }
            });

            await engine.SyncAsync(deviceId);

            var quickInfo = await store.GetQuickInfoBySkuAsync(product.SKU);
            Assert.NotNull(quickInfo);
            Assert.Equal("Producto", quickInfo!.Name);
            Assert.Equal(10m, quickInfo.PriceRetailUSD);
            Assert.Equal(11, (await store.GetSnapshotStateAsync()).LastPulledSequence);
        }
        finally
        {
            TryDelete(directory);
        }
    }

    private static SyncSnapshotDto ToSnapshotPage(LocalSnapshotData snapshot)
        => new()
        {
            SnapshotVersion = snapshot.SnapshotVersion,
            ServerSequence = snapshot.ServerSequence,
            Page = 1,
            PageSize = 500,
            TotalProducts = snapshot.Products.Count,
            TotalCategories = snapshot.Categories.Count,
            HasMore = false,
            Checksum = snapshot.Checksum,
            Settings = new Dictionary<string, string>(snapshot.Settings, StringComparer.Ordinal),
            ExchangeRate = snapshot.ExchangeRate,
            Products = snapshot.Products.ToList(),
            Categories = snapshot.Categories.ToList()
        };

    private static SyncChangeDto Change(
        string entityType,
        Guid entitySyncId,
        object payload,
        Guid? deviceId = null,
        Guid? clientChangeId = null,
        string operation = "Upsert")
        => new()
        {
            DeviceId = deviceId ?? Guid.CreateVersion7(),
            ClientChangeId = clientChangeId ?? Guid.CreateVersion7(),
            EntityType = entityType,
            EntitySyncId = entitySyncId,
            Operation = operation,
            Payload = JsonSerializer.SerializeToElement(payload)
        };

    private sealed class FakeSyncApiClient : ISyncApiClient
    {
        public SyncSnapshotDto? SnapshotPage { get; init; }

        public Queue<SyncPullResponse> PullResponses { get; } = new();

        public List<(long After, int Limit)> PullCalls { get; } = new();

        public Task<SyncPushResponse> PushAsync(SyncPushRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new SyncPushResponse());

        public Task<SyncPullResponse> PullAsync(
            Guid deviceId,
            long afterSequence,
            int limit,
            CancellationToken cancellationToken = default)
        {
            PullCalls.Add((afterSequence, limit));
            return Task.FromResult(PullResponses.Count > 0 ? PullResponses.Dequeue() : new SyncPullResponse
            {
                NextSequence = afterSequence,
                HasMore = false
            });
        }

        public Task<SyncSnapshotDto> GetSnapshotPageAsync(
            Guid deviceId,
            int page,
            int pageSize,
            CancellationToken cancellationToken = default)
            => Task.FromResult(SnapshotPage ?? throw new InvalidOperationException("Snapshot no configurado."));
    }
}
