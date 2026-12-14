using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 13B (S20/S21): POS manual-price/hold attempts share one wire key across the authorization
/// retry, and the ResilienceHandler bounds each attempt without turning a timeout into a fatal stop.
/// </summary>
public class Lote13BResilienceTests
{
    private const decimal Rate = 50m;

    [Fact]
    public async Task PosViewModel_ManualPriceAuthorizationRetrySendsSameIdempotencyKey()
    {
        var handler = new SequencedHandler(
            first: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    "{\"authorizationRequired\":true,\"authorizationAction\":\"ManualPriceOverride\",\"detail\":\"Requiere autorización\"}",
                    Encoding.UTF8,
                    "application/json")
            }),
            second: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":1,\"items\":[{\"id\":7,\"productId\":42,\"quantity\":1}]}",
                    Encoding.UTF8,
                    "application/json")
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var sales = new SalesService(client);
        var (pos, dialog) = CreatePos(sales);

        var product = new ProductQuickInfoDto { Id = 42, Name = "Harina PAN", SKU = "123", IsActive = true };
        pos.SelectedSuggestion = product;
        dialog.Setup(d => d.ShowManualPriceDialog(Rate, It.IsAny<ProductQuickInfoDto?>(), null))
            .Returns(new ManualPriceDialogResult(10m, 500m));
        dialog.Setup(d => d.ShowAuthorizationWaitAsync(It.IsAny<AuthorizationRequestContext>(), It.IsAny<Func<string, Task>>()))
            .Returns<AuthorizationRequestContext, Func<string, Task>>(async (_, retry) =>
            {
                await retry("token-1");
                return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
            });

        await pos.AddManualPriceSuggestionCommand.ExecuteAsync(null);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("/api/sales/1/items", r.Path));
        Assert.False(string.IsNullOrWhiteSpace(handler.Requests[0].IdempotencyKey));
        Assert.Equal(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
        Assert.Equal("token-1", handler.Requests[1].AuthorizationToken);
        Assert.Single(pos.Cart.CurrentSale!.Items);
    }

    [Fact]
    public async Task PosViewModel_ManualPriceReplaceRetrySendsSameKeyAndReplaceSaleItemId()
    {
        var handler = new SequencedHandler(
            first: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent(
                    "{\"authorizationRequired\":true,\"authorizationAction\":\"ManualPriceOverride\",\"detail\":\"Requiere autorizaci�n\"}",
                    Encoding.UTF8,
                    "application/json")
            }),
            second: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":1,\"status\":\"Pending\",\"appliedRate\":50,\"totalUSD\":10,\"totalBsS\":500,\"items\":[{\"id\":7,\"productId\":42,\"productName\":\"Harina PAN\",\"quantity\":1,\"unitPrice\":10,\"unitPriceBsS\":500,\"isCustomPrice\":true}]}",
                    Encoding.UTF8,
                    "application/json")
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var sales = new SalesService(client);
        var products = new Mock<IProductService>();
        products.Setup(p => p.GetByIdAsync(42)).ReturnsAsync(new ProductDto
        {
            Id = 42,
            Name = "Harina PAN",
            SKU = "123",
            PriceUSD = 12m,
            PriceRetailUSD = 12m,
            PriceBsS = 480m,
            IsActive = true
        });
        var (pos, dialog) = CreatePos(sales, products);

        pos.Cart.CurrentSale = new SaleDto
        {
            Id = 1,
            Status = "Pending",
            AppliedRate = Rate,
            TotalUSD = 10m,
            TotalBsS = 500m,
            Items = new List<SaleItemDto>
            {
                new()
                {
                    Id = 7,
                    ProductId = 42,
                    ProductName = "Harina PAN",
                    Quantity = 1m,
                    UnitPrice = 10m,
                    UnitPriceBsS = 500m,
                    Subtotal = 10m,
                    SubtotalBsS = 500m
                }
            }
        };
        pos.Cart.SelectedSaleItem = pos.Cart.CartItems.Single();

        dialog.Setup(d => d.ShowManualPriceDialog(
                Rate,
                It.Is<ProductQuickInfoDto>(p => p.Id == 42 && p.PriceUSD == 12m),
                1m))
            .Returns(new ManualPriceDialogResult(10m, 500m, 1m));
        dialog.Setup(d => d.ShowAuthorizationWaitAsync(It.IsAny<AuthorizationRequestContext>(), It.IsAny<Func<string, Task>>()))
            .Returns<AuthorizationRequestContext, Func<string, Task>>(async (_, retry) =>
            {
                await retry("token-1");
                return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
            });

        await pos.AddManualPriceSuggestionCommand.ExecuteAsync(null);

        Assert.Equal(2, handler.Requests.Count);
        Assert.False(string.IsNullOrWhiteSpace(handler.Requests[0].IdempotencyKey));
        Assert.Equal(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
        Assert.Contains("\"replaceSaleItemId\":7", handler.Requests[0].Body);
        Assert.Contains("\"replaceSaleItemId\":7", handler.Requests[1].Body);
        Assert.Equal("token-1", handler.Requests[1].AuthorizationToken);
        Assert.Single(pos.Cart.CurrentSale!.Items);
        Assert.Equal(7, pos.Cart.SelectedSaleItem?.Id);
    }

    [Fact]
    public async Task PosViewModel_HoldRetryAfterNetworkErrorSendsSameIdempotencyKey()
    {
        var handler = new SequencedHandler(
            first: _ => throw new HttpRequestException("socket reset"),
            second: _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"id\":11,\"customerName\":\"Cliente Real\",\"items\":[]}",
                    Encoding.UTF8,
                    "application/json")
            }));

        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var sales = new SalesService(client);
        var (pos, dialog) = CreatePos(sales);

        var customer = new CustomerDto
        {
            Id = 3,
            Name = "Cliente Real",
            CedulaOrRif = "V-12345678",
            IsActive = true
        };
        var sale = new SaleDto
        {
            Id = 11,
            Status = "Pending",
            CustomerId = customer.Id,
            Customer = customer,
            CustomerName = customer.Name,
            TotalUSD = 10m,
            TotalBsS = 500m,
            AppliedRate = Rate,
            Items = new List<SaleItemDto>
            {
                new() { Id = 7, ProductId = 42, ProductName = "Harina", Quantity = 1m, UnitPrice = 10m }
            }
        };
        pos.Cart.CurrentSale = sale;
        dialog.Setup(d => d.ShowHoldSaleDialogAsync(customer, 500m, 10m)).ReturnsAsync(customer);

        await pos.HoldOrderCommand.ExecuteAsync(null);
        await pos.HoldOrderCommand.ExecuteAsync(null);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("/api/sales/11/hold", r.Path));
        Assert.False(string.IsNullOrWhiteSpace(handler.Requests[0].IdempotencyKey));
        Assert.Equal(handler.Requests[0].IdempotencyKey, handler.Requests[1].IdempotencyKey);
    }

    [Fact]
    public async Task ResilienceHandler_PerAttemptTimeoutRetriesWithSameKeyWithoutFatalBreaker()
    {
        var inner = new TimeoutThenOkHandler();
        var state = new Mock<IClientStateService>();
        var health = new Mock<IHealthPollingService>();
        var handler = new ResilienceHandler(
            health.Object,
            state.Object,
            normalAttemptTimeout: TimeSpan.FromMilliseconds(80),
            heavyAttemptTimeout: TimeSpan.FromMilliseconds(80),
            quickRetryDelay: TimeSpan.FromMilliseconds(10))
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

        var stopwatch = Stopwatch.StartNew();
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/sales/10/complete")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", "attempt-key");
        using var response = await client.SendAsync(request);
        stopwatch.Stop();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Requests);
        Assert.Equal("attempt-key", inner.IdempotencyKeys[0]);
        Assert.Equal(inner.IdempotencyKeys[0], inner.IdempotencyKeys[1]);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "El timeout por intento no debe congelar la caja.");
        state.Verify(s => s.TryActivateFatalError(), Times.Never);
        health.Verify(h => h.StartPolling(), Times.Never);
    }

    [Fact]
    public async Task ResilienceHandler_KeyedWriteIsBoundedToTwoAttemptsAndNeverTripsFatalBreaker()
    {
        var inner = new AlwaysTimeoutHandler();
        var state = new Mock<IClientStateService>();
        var health = new Mock<IHealthPollingService>();
        var handler = new ResilienceHandler(
            health.Object,
            state.Object,
            normalAttemptTimeout: TimeSpan.FromMilliseconds(50),
            heavyAttemptTimeout: TimeSpan.FromMilliseconds(50),
            quickRetryDelay: TimeSpan.FromMilliseconds(5))
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/sales/10/complete")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", "attempt-key");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request));

        Assert.Equal(2, inner.Requests);
        Assert.Single(inner.IdempotencyKeys.Distinct());
        state.Verify(s => s.TryActivateFatalError(), Times.Never);
        health.Verify(h => h.StartPolling(), Times.Never);
    }

    [Fact]
    public async Task ResilienceHandler_UserCancellationIsNotRetriedNorReportedAsNetworkFailure()
    {
        var inner = new AlwaysTimeoutHandler();
        var state = new Mock<IClientStateService>();
        var health = new Mock<IHealthPollingService>();
        var handler = new ResilienceHandler(
            health.Object,
            state.Object,
            normalAttemptTimeout: TimeSpan.FromSeconds(5),
            quickRetryDelay: TimeSpan.FromMilliseconds(5))
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/sales/10/complete")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", "attempt-key");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request, cts.Token));

        Assert.Equal(1, inner.Requests);
        state.Verify(s => s.TryActivateFatalError(), Times.Never);
        health.Verify(h => h.StartPolling(), Times.Never);
    }

    private static (PosViewModel Pos, Mock<IDialogService> Dialog) CreatePos(SalesService sales, Mock<IProductService>? productService = null)
    {
        productService ??= new Mock<IProductService>();
        var paymentService = new Mock<IPaymentService>();
        var rateService = new Mock<IExchangeRateService>();
        rateService.SetupGet(r => r.CurrentRate).Returns(Rate);
        var dialog = new Mock<IDialogService>();
        var cart = new CartViewModel(sales, rateService.Object);
        WeakReferenceMessenger.Default.UnregisterAll(cart);
        cart.CurrentSale = new SaleDto
        {
            Id = 1,
            Status = "Draft",
            TotalUSD = 10m,
            TotalBsS = 500m,
            AppliedRate = Rate,
            Items = new List<SaleItemDto>()
        };

        var pos = new PosViewModel(
            sales,
            productService.Object,
            paymentService.Object,
            rateService.Object,
            cart,
            new UserSession(),
            dialog.Object);

        WeakReferenceMessenger.Default.UnregisterAll(cart);
        WeakReferenceMessenger.Default.UnregisterAll(pos);
        return (pos, dialog);
    }

    private sealed class SequencedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _first;
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _second;

        public SequencedHandler(
            Func<HttpRequestMessage, Task<HttpResponseMessage>> first,
            Func<HttpRequestMessage, Task<HttpResponseMessage>> second)
        {
            _first = first;
            _second = second;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? key = request.Headers.TryGetValues("Idempotency-Key", out var keys)
                ? keys.FirstOrDefault()
                : null;
            string? token = request.Headers.TryGetValues("X-Authorization-Token", out var tokens)
                ? tokens.FirstOrDefault()
                : null;
            string? body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.RequestUri?.AbsolutePath ?? string.Empty,
                key,
                token,
                body));

            return Requests.Count == 1 ? await _first(request) : await _second(request);
        }
    }

    private sealed class TimeoutThenOkHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public List<string?> IdempotencyKeys { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            IdempotencyKeys.Add(request.Headers.TryGetValues("Idempotency-Key", out var keys)
                ? keys.FirstOrDefault()
                : null);

            if (Requests == 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}")
            };
        }
    }

    private sealed class AlwaysTimeoutHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public List<string?> IdempotencyKeys { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            IdempotencyKeys.Add(request.Headers.TryGetValues("Idempotency-Key", out var keys)
                ? keys.FirstOrDefault()
                : null);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed record CapturedRequest(string Path, string? IdempotencyKey, string? AuthorizationToken, string? Body);
}
