using System;
using System.Collections.Generic;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Presentation;
using Desktop.Client.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

[Collection(CurrencyDisplayStateCollection.Name)]
public class OrderDetailProjectionTests
{
    private static readonly DateTime SaleDate = new(2026, 11, 26, 21, 45, 0, DateTimeKind.Unspecified);

    [Fact]
    public void FromCompletedSale_ProjectsRealizedLabelsAndPayments()
    {
        WithDualProfile(() =>
        {
            var sale = new SaleHistoryDto
            {
                Id = 1,
                InvoiceNumber = 288,
                Date = SaleDate,
                Status = "Completed",
                AppliedRate = 60m,
                TotalUSD = 10m,
                TotalBsS = 600m,
                FinalPaidAmountBsS = 600m,
                CashierName = "Ana Pérez",
                CustomerName = "María López",
                CustomerCedula = "V-12345678"
            };
            var items = new List<SaleItemHistoryDto>
            {
                new() { Id = 1, ProductName = "Café 500g", Quantity = 2m, UnitPriceBsS = 300m, SubtotalBsS = 600m }
            };
            var payments = new List<PaymentDetailDto>
            {
                new() { MethodName = "Efectivo Bs.S", AmountBsS = 600m, Reference = "REF-123" }
            };

            var model = OrderDetailProjection.FromCompletedSale(sale, items, payments);

            Assert.Equal("Factura N° 000288", model.Title);
            Assert.StartsWith("Emitida:", model.Subtitle, StringComparison.Ordinal);
            Assert.Contains("26/11/2026", model.Subtitle, StringComparison.Ordinal);
            Assert.Equal("Completada", model.StatusLabel);
            Assert.Equal(OrderDetailStatusTone.Success, model.StatusTone);
            Assert.Equal("María López", model.CustomerName);
            Assert.Equal("V-12345678", model.CustomerDocument);
            Assert.Equal("Cajero", model.OperatorLabel);
            Assert.Equal("Ana Pérez", model.OperatorName);
            Assert.True(model.ShowPaymentsSection);
            Assert.True(model.IsDualCurrency);
            Assert.Equal("Tasa aplicada", model.RateLabel);
            Assert.Equal("1 USD = 60,00 Bs.S", model.RateFormatted);
            Assert.Equal("Total equivalente", model.SecondaryTotalLabel);
            Assert.Equal("$ 10,00", model.SecondaryTotalFormatted);
            Assert.Equal("Total Factura", model.PrimaryTotalLabel);
            Assert.Equal("Bs.S 600,00", model.PrimaryTotalFormatted);
            Assert.False(model.IsLoading);

            var item = Assert.Single(model.Items);
            Assert.Equal("Café 500g", item.ProductName);
            Assert.Equal("2", item.QuantityFormatted);
            Assert.Equal("Bs.S 300,00", item.UnitPriceFormatted);
            Assert.Equal("Bs.S 600,00", item.SubtotalFormatted);
            Assert.Null(item.UnitLabel);

            var payment = Assert.Single(model.Payments);
            Assert.Equal("Efectivo Bs.S", payment.MethodName);
            Assert.Equal("Bs.S 600,00", payment.AmountFormatted);
            Assert.Equal("REF-123", payment.Reference);
        });
    }

    [Fact]
    public void FromPendingSale_ProjectsEstimatedLabelsAndHidesEmptyPayments()
    {
        WithDualProfile(() =>
        {
            var sale = CreatePendingSale(2618, "Pedro Ramírez", 650m);
            sale.EffectiveTotalUSD = 10m;
            sale.Items.Add(new SaleItemDto
            {
                ProductName = "Harina P.A.N.",
                Quantity = 1m,
                UnitPriceBsS = 650m,
                SubtotalBsS = 650m,
                UnitOfMeasure = UnitOfMeasureType.Kg
            });

            var model = OrderDetailProjection.FromPendingSale(sale, 65m);

            Assert.Equal("Pedido #2618", model.Title);
            Assert.StartsWith("Guardado:", model.Subtitle, StringComparison.Ordinal);
            Assert.Equal("En espera", model.StatusLabel);
            Assert.Equal(OrderDetailStatusTone.Info, model.StatusTone);
            Assert.Equal("Atendido por", model.OperatorLabel);
            Assert.Equal("Luis Cajero", model.OperatorName);
            Assert.False(model.ShowPaymentsSection);
            Assert.False(model.HasPayments);
            Assert.True(model.IsDualCurrency);
            Assert.Equal("Tasa vigente", model.RateLabel);
            Assert.Equal("1 USD = 65,00 Bs.S", model.RateFormatted);
            Assert.Equal("Total", model.PrimaryTotalLabel);
            Assert.Equal("Bs.S 650,00", model.PrimaryTotalFormatted);

            var item = Assert.Single(model.Items);
            Assert.Equal("Harina P.A.N.", item.ProductName);
            Assert.Equal("Kg", item.UnitLabel);
        });
    }

    [Fact]
    public void FromPendingSale_WithPartialPayments_ShowsPaymentBreakdown()
    {
        WithDualProfile(() =>
        {
            var sale = CreatePendingSale(99, "Cliente Abono", 500m);
            sale.Payments.Add(new Core.DTOs.SalePaymentDto
            {
                PaymentMethodName = "Pago Móvil",
                AmountBsS = 150m,
                ReferenceNumber = "PM-77"
            });
            sale.Payments.Add(new Core.DTOs.SalePaymentDto
            {
                PaymentMethodName = "Método sin monto",
                AmountBsS = 0m
            });

            var model = OrderDetailProjection.FromPendingSale(sale, 50m);

            Assert.True(model.ShowPaymentsSection);
            Assert.True(model.HasPayments);
            var payment = Assert.Single(model.Payments);
            Assert.Equal("Pago Móvil", payment.MethodName);
            Assert.Equal("Bs.S 150,00", payment.AmountFormatted);
            Assert.Equal("PM-77", payment.Reference);
        });
    }

    [Fact]
    public void Projections_WhenProfileIsSingle_MarkDrawerAsSingleCurrency()
    {
        WithSingleProfile(() =>
        {
            var completed = OrderDetailProjection.FromCompletedSale(new SaleHistoryDto
            {
                Id = 2,
                InvoiceNumber = 3,
                Status = "Completed",
                AppliedRate = 50m,
                TotalUSD = 4m,
                TotalBsS = 200m
            });
            var pending = OrderDetailProjection.FromPendingSale(CreatePendingSale(7, "Cliente", 200m), 50m);

            Assert.False(completed.IsDualCurrency);
            Assert.False(pending.IsDualCurrency);
        });
    }

    [Fact]
    public void FromCompletedSale_WhenCancelledAndMissingInvoice_UsesDangerToneAndFallback()
    {
        WithDualProfile(() =>
        {
            var sale = new SaleHistoryDto
            {
                Id = 3,
                InvoiceNumber = null,
                Status = "Cancelled",
                CashierName = string.Empty,
                CustomerName = null,
                CustomerCedula = null
            };

            var model = OrderDetailProjection.FromCompletedSale(sale);

            Assert.Equal("Factura N° —", model.Title);
            Assert.Equal("Anulada", model.StatusLabel);
            Assert.Equal(OrderDetailStatusTone.Danger, model.StatusTone);
            Assert.Equal("Consumidor Final", model.CustomerName);
            Assert.Equal("Usuario Desconocido", model.OperatorName);
            Assert.Null(model.CustomerDocument);
        });
    }

    [Fact]
    public void FromCompletedSale_ProjectsCreditBadgeAndFrozenBalance()
    {
        WithDualProfile(() =>
        {
            var partial = new SaleHistoryDto
            {
                Id = 10,
                InvoiceNumber = 302,
                Status = "Completed",
                AppliedRate = 50m,
                TotalUSD = 10m,
                TotalBsS = 500m,
                IsCredit = true,
                CreditStatus = "Parcial",
                CreditBalanceUSD = 3.5m,
                CreditBalanceBsS = 175m
            };

            var partialModel = OrderDetailProjection.FromCompletedSale(partial);
            Assert.Equal("Crédito", partialModel.CreditBadgeLabel);
            Assert.True(partialModel.HasCreditBadge);
            Assert.Equal("Parcial · Saldo Bs.S 175,00", partialModel.CreditSummaryLabel);
            Assert.True(partialModel.HasCreditSummary);

            var paid = new SaleHistoryDto
            {
                Id = 11,
                InvoiceNumber = 303,
                Status = "Completed",
                IsCredit = true,
                CreditStatus = "Saldada",
                CreditBalanceUSD = 0m,
                CreditBalanceBsS = 0m
            };
            var paidModel = OrderDetailProjection.FromCompletedSale(paid);
            Assert.Equal("Crédito", paidModel.CreditBadgeLabel);
            Assert.Equal("Saldada", paidModel.CreditSummaryLabel);

            var cash = new SaleHistoryDto
            {
                Id = 12,
                InvoiceNumber = 304,
                Status = "Completed"
            };
            var cashModel = OrderDetailProjection.FromCompletedSale(cash);
            Assert.Null(cashModel.CreditBadgeLabel);
            Assert.False(cashModel.HasCreditBadge);
            Assert.Null(cashModel.CreditSummaryLabel);
        });
    }

    [Fact]
    public void ItemsCountLabel_PluralizesExactly()
    {
        var single = new OrderDetailDrawerModel
        {
            Items = new[] { new OrderDetailLineItemModel { ProductName = "Café" } }
        };
        var several = new OrderDetailDrawerModel
        {
            Items = new List<OrderDetailLineItemModel>
            {
                new() { ProductName = "Uno" },
                new() { ProductName = "Dos" },
                new() { ProductName = "Tres" }
            }
        };

        Assert.Equal("1 ítem", single.ItemsCountLabel);
        Assert.Equal("3 ítems", several.ItemsCountLabel);
    }

    [Fact]
    public void FooterMetadata_JoinsSummaryAndRateOnlyWhenDual()
    {
        var dual = new OrderDetailDrawerModel
        {
            IsDualCurrency = true,
            SummaryLabel = "Pendiente por entregar",
            SummaryValue = "1 producto · 1 unidad",
            RateLabel = "Tasa aplicada",
            RateFormatted = "1 USD = 60,00 Bs.S"
        };

        Assert.Equal(
            "Pendiente por entregar: 1 producto · 1 unidad · Tasa aplicada: 1 USD = 60,00 Bs.S",
            dual.FooterMetadataLabel);
        Assert.True(dual.HasFooterMetadata);

        var single = new OrderDetailDrawerModel
        {
            IsDualCurrency = false,
            RateLabel = "Tasa aplicada",
            RateFormatted = "1 USD = 60,00 Bs.S"
        };

        Assert.Equal(string.Empty, single.FooterMetadataLabel);
        Assert.False(single.HasFooterMetadata);
    }

    private static SaleDto CreatePendingSale(int id, string customerName, decimal totalBsS) => new()
    {
        Id = id,
        Date = SaleDate,
        Status = "OnHold",
        TotalUSD = 10m,
        TotalBsS = totalBsS,
        AppliedRate = 65m,
        CashierName = "Luis Cajero",
        CustomerName = customerName,
        CustomerCedula = "V-99887766"
    };

    private static void WithDualProfile(Action action) => WithProfile(
        new MonetaryProfileDto
        {
            Mode = MonetaryMode.Dual,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            SecondaryCurrencyCode = "VES",
            SecondaryCurrencySymbol = "Bs.S",
            IsConfigured = true
        },
        action);

    private static void WithSingleProfile(Action action) => WithProfile(
        new MonetaryProfileDto
        {
            Mode = MonetaryMode.Single,
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            IsConfigured = true
        },
        action);

    private static void WithProfile(MonetaryProfileDto profile, Action action)
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.Current = Core.Helpers.MoneyDisplayFormat.Venezuelan;
            CurrencyDisplay.SetMonetaryProfile(profile);
            action();
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }
}
