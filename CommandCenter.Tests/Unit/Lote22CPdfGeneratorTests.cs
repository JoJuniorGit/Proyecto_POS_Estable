using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Core.DTOs;
using Core.Helpers;
using Sales.Module.DTOs;
using Sales.Module.DTOs.Profitability;
using Sales.Module.Entities;
using Sales.Module.Receipts;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S7 (22C): every PDF generator must return a structurally valid container (header, startxref
/// pointing at the xref table and each entry pointing at its object) and keep WinAnsi accents
/// (Café -> Caf\351) instead of transliterating or collapsing them to '?'.
/// </summary>
public class Lote22CPdfGeneratorTests
{
    private static readonly DateTime FixedDate = new(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EveryGenerator_ProducesStructurallyValidPdfAndPreservesWinAnsiAccents()
    {
        AssertValid("SaleReceipt", SaleReceiptPdfGenerator.BuildPdf(BuildSaleContext(), ReceiptDocumentKind.NonFiscalSaleReceipt, MoneyDisplayFormat.Venezuelan));
        AssertValid("CreditSaleReceipt", CreditSaleReceiptPdfGenerator.BuildPdf(BuildCreditSaleContext(), MoneyDisplayFormat.Venezuelan));
        AssertValid("CreditPaymentReceipt", CreditPaymentReceiptPdfGenerator.BuildPdf(BuildCreditPaymentContext(), MoneyDisplayFormat.Venezuelan));
        AssertValid("CustomerAdvance", CustomerAdvanceReceiptPdfGenerator.BuildPdf(BuildAdvanceTicket(), MoneyDisplayFormat.Venezuelan));
        AssertValid("DeliveryNote", DeliveryNotePdfGenerator.BuildPdf(BuildDelivery(), BuildSale(1, "Café"), Array.Empty<DeliveryNotePendingItem>()));
        AssertValid("PettyCashVoucher", PettyCashVoucherPdfGenerator.BuildPdf(BuildPettyCashContext(), MoneyDisplayFormat.Venezuelan));
        AssertValid("SalesReturn", SalesReturnReceiptPdfGenerator.BuildPdf(BuildReturnTicket(), MoneyDisplayFormat.Venezuelan));
        AssertValid("Receivables", ReceivablesPdfGenerator.BuildPaidHistory(
            "CONSTANCIA DE CANCELACION - Café",
            new[] { "Cliente: Café" },
            "ABONO   FECHA   MONTO",
            new[] { "#1   17/10/2026   Café" }));
        AssertValid("Profitability", ProfitabilityPdfGenerator.BuildPdf(BuildProfitabilityContext()));
        AssertValid("Closure", ClosurePdfGenerator.GeneratePdf(new DailyClosureResponseDto(
            1,
            FixedDate,
            "Café",
            10m,
            10m,
            10m,
            0m,
            null,
            Array.Empty<ClosureDetailResponseDto>())));
    }

    [Fact]
    public void SaleReceipt_UsesChargedBsSParityAndLegacyDualLabels()
    {
        var bytes = SaleReceiptPdfGenerator.BuildPdf(
            BuildSaleContext(totalUsd: 1.15m, totalBsS: 12m, rate: 10m, paidUsd: 1.2m, paidBsS: 12m),
            ReceiptDocumentKind.NonFiscalSaleReceipt,
            MoneyDisplayFormat.Venezuelan);
        string content = Encoding.ASCII.GetString(bytes);

        // Paridad ANEXO XIII: el $ impreso es el inverso del Bs.S cobrado (12/10 = 1,20).
        Assert.Contains("Total USD: 1,20", content);
        Assert.DoesNotContain("Total USD: 1,15", content);
        Assert.Contains(@"PRECIO \($\)", content);
        Assert.Contains("Bs.S", content);
        Assert.DoesNotContain("?", content);
    }

    [Fact]
    public void CustomerAdvanceReceipt_UnderEsVeCulture_UsesInvariantDecimalSeparatorInCoordinates()
    {
        // Audit Round 4 (#4): PDF coordinates must always use '.'; under es-VE the interpolated
        // "{x:0.##}" pattern used to emit "513,2 Td", corrupting the content stream.
        var originalCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("es-VE");
            var bytes = CustomerAdvanceReceiptPdfGenerator.BuildPdf(BuildAdvanceTicket(), MoneyDisplayFormat.Venezuelan);
            string content = Encoding.ASCII.GetString(bytes);

            foreach (string line in content.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');
                if (trimmed.EndsWith(" Td", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain(',', trimmed);
                }
            }

            // Sanity: the fractional WriteRight coordinate really was exercised (ends with a
            // decimal fraction, not only integral coordinates).
            Assert.Contains(" Td", content);
            Assert.Matches(@"\d+\.\d+ \d+ Td", content);
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void PdfTextLayout_WriteRight_ExplicitFontSizeWinsOverDefault_AndDefaultAppliesOtherwise()
    {
        // Explicit sizes measure identically regardless of the per-generator default...
        var withDefault9 = new StringBuilder();
        PdfTextLayout.WriteRight(withDefault9, "TOTAL", 500, 100, "/F1 9 Tf", "0 0 0 rg", defaultFontSize: 9f);
        var withDefault8 = new StringBuilder();
        PdfTextLayout.WriteRight(withDefault8, "TOTAL", 500, 100, "/F1 9 Tf", "0 0 0 rg", defaultFontSize: 8f);
        Assert.Equal(withDefault9.ToString(), withDefault8.ToString());

        // ...while unrecognized sizes fall back to the generator default (9 vs 8 layout shift guard).
        var fallback9 = new StringBuilder();
        PdfTextLayout.WriteRight(fallback9, "TOTAL", 500, 100, "/F1 7 Tf", "0 0 0 rg", defaultFontSize: 9f);
        var fallback8 = new StringBuilder();
        PdfTextLayout.WriteRight(fallback8, "TOTAL", 500, 100, "/F1 7 Tf", "0 0 0 rg", defaultFontSize: 8f);
        Assert.NotEqual(fallback9.ToString(), fallback8.ToString());
        Assert.True(PdfTextLayout.MeasureTextWidth("TOTAL", "/F1 7 Tf", 8f) < PdfTextLayout.MeasureTextWidth("TOTAL", "/F1 7 Tf", 9f));
    }

    [Fact]
    public void PdfDocumentWriter_ValidatesEveryMultiPageObjectEntry()
    {
        var objects = new List<string>
        {
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /Contents 4 0 R >>\nendobj",
            "4 0 obj\n<< /Length 0 >>\nstream\n\nendstream\nendobj"
        };

        AssertValid("PdfDocumentWriter", PdfDocumentWriter.Write(objects), expectCafe: false);
    }

    private static void AssertValid(string name, byte[] pdf, bool expectCafe = true)
    {
        string content = Encoding.ASCII.GetString(pdf);

        Assert.True(content.StartsWith("%PDF-1.4", StringComparison.Ordinal), $"{name}: missing PDF header");
        Assert.True(content.TrimEnd('\r', '\n').EndsWith("%%EOF", StringComparison.Ordinal), $"{name}: missing EOF");
        if (expectCafe)
        {
            Assert.Contains(@"Caf\351", content);
        }

        int startXrefKeyword = content.LastIndexOf("startxref", StringComparison.Ordinal);
        Assert.True(startXrefKeyword > 0, $"{name}: missing startxref");
        long startXref = long.Parse(
            content[(startXrefKeyword + "startxref".Length)..].Trim().Split('\n')[0].Trim(),
            CultureInfo.InvariantCulture);
        Assert.True(content.Substring((int)startXref, 4) == "xref", $"{name}: startxref does not point at xref");

        string[] xrefLines = content[(int)startXref..].Split('\n');
        int totalEntries = int.Parse(xrefLines[1].Trim().Split(' ')[1], CultureInfo.InvariantCulture);
        Assert.True(totalEntries > 1, $"{name}: xref has no object entries");
        for (int objectNumber = 1; objectNumber < totalEntries; objectNumber++)
        {
            string entry = xrefLines[2 + objectNumber].TrimEnd('\r');
            long objectOffset = long.Parse(entry[..10], CultureInfo.InvariantCulture);
            string expectedHeader = $"{objectNumber} 0 obj";
            Assert.True(
                content.Substring((int)objectOffset, expectedHeader.Length) == expectedHeader,
                $"{name}: xref entry {objectNumber} does not point at its object");
        }
    }

    private static SaleReceiptContext BuildSaleContext(
        decimal totalUsd = 10m,
        decimal totalBsS = 730m,
        decimal rate = 73m,
        decimal paidUsd = 10m,
        decimal paidBsS = 730m)
    {
        var sale = new Sale
        {
            Id = 7,
            InvoiceNumber = 90210,
            Date = FixedDate,
            CustomerName = "Café",
            CustomerCedula = "V-12345678",
            Subtotal = totalUsd,
            TotalUSD = totalUsd,
            TotalBsS = totalBsS,
            SubtotalBsS = totalBsS,
            AppliedRate = rate,
            FinalPaidAmountBsS = paidBsS
        };
        sale.Items.Add(new SaleItem
        {
            ProductName = "Café",
            Quantity = 1m,
            UnitPrice = totalUsd,
            Subtotal = totalUsd,
            UnitPriceBsS = totalBsS,
            SubtotalBsS = totalBsS
        });
        sale.Payments.Add(new SalePayment
        {
            PaymentMethod = new PaymentMethod { Name = "Efectivo", IsCash = true },
            Amount = paidUsd,
            AmountBsS = paidBsS,
            ExchangeRate = rate
        });
        return SaleReceiptContext.CreateFrom(sale);
    }

    private static Sale BuildSale(int id, string customerName) => new()
    {
        Id = id,
        InvoiceNumber = 1100,
        CustomerName = customerName,
        CustomerCedula = "V-12345678"
    };

    private static CreditSaleReceiptContext BuildCreditSaleContext() => new()
    {
        SaleId = 8,
        InvoiceNumber = 90211,
        Date = FixedDate,
        CustomerName = "Café",
        CustomerCedula = "V-12345678",
        TotalUSD = 10m,
        EffectiveTotalUSD = 10m,
        TotalBsS = 730m,
        AppliedRate = 73m,
        ReceivableId = 5,
        FinancedUSD = 10m,
        FinancedBsS = 730m,
        HistoricalRate = 73m,
        IssuedAtUtc = FixedDate,
        DueDateUtc = FixedDate.AddDays(30),
        Lines = new[]
        {
            new ReceiptLine("Café", 1m, 10m, 10m, 730m, 730m)
        }
    };

    private static CreditPaymentReceiptContext BuildCreditPaymentContext() => new()
    {
        PaymentId = 3,
        CustomerId = 1,
        CustomerName = "Café",
        CustomerCedula = "V-12345678",
        ReceivedAtUtc = FixedDate,
        PaymentRate = 73m,
        TodayRate = 73m,
        PaymentMethodName = "Efectivo",
        ReferenceNumber = "REF-1",
        TotalAmountUSD = 10m,
        TotalAmountBsS = 730m,
        FxDifferenceBsS = 0m,
        CurrentDebtUSD = 5m,
        CurrentDebtTodayBsS = 365m,
        Lines = new[]
        {
            new CreditPaymentReceiptLine(5, 8, 90211, 15m, 10m, 730m, 0m, 5m)
        }
    };

    private static CustomerAdvanceTicketDto BuildAdvanceTicket() => new()
    {
        ReceiptNumber = "ANT-000001",
        BusinessName = "Café C.A.",
        CreatedAtLocalFormatted = "17/10/2026 08:00",
        CashierName = "Cajero",
        CustomerName = "Café",
        CustomerCedulaOrRif = "V-12345678",
        PaymentMethodName = "Efectivo",
        CurrencySymbol = "Bs.S",
        AmountReceived = 10m,
        BalanceBefore = 0m,
        BalanceAfter = 10m
    };

    private static SaleDelivery BuildDelivery() => new()
    {
        Id = 5,
        SaleId = 1,
        DeliveredAt = FixedDate,
        DeliveredByName = "Cajero",
        Items = new List<SaleDeliveryItem>
        {
            new() { ProductId = 1, ProductName = "Café", QuantityDelivered = 1m }
        }
    };

    private static PettyCashVoucherContext BuildPettyCashContext() => new()
    {
        ExpenseId = 1,
        VoucherNumber = 42,
        SessionId = 1,
        CreatedAtUtc = FixedDate,
        Category = PettyCashCategory.Varios,
        Concept = "Café",
        Beneficiary = "Café",
        ReferenceNumber = "REF-1",
        Currency = PettyCashCurrency.BsS,
        NominalAmount = 10m,
        AmountBsS = 10m,
        AmountUsd = 0.14m,
        HistoricalRate = 73m,
        CashierName = "Cajero"
    };

    private static SalesReturnTicketDto BuildReturnTicket() => new()
    {
        ReturnId = 1,
        ReturnNumber = "DEV-00001",
        OriginalOrderId = 7,
        CreatedAtUtc = FixedDate,
        CashierName = "Cajero",
        CustomerName = "Café",
        CustomerCedula = "V-12345678",
        ReasonLabel = "Defecto",
        ResolutionLabel = "Reingreso",
        TotalReturnedBsS = 10m,
        TotalReturnedUsd = 0.14m,
        Items = new List<SalesReturnTicketItemDto>
        {
            new() { ProductName = "Café", GoodConditionQty = 1m, LineTotalBsS = 10m }
        }
    };

    private static ProfitabilityPdfContext BuildProfitabilityContext() => new()
    {
        Summary = new ProfitabilitySummaryDto
        {
            FromUtc = FixedDate,
            ToUtc = FixedDate.AddDays(1),
            ReportCurrencyCode = "USD",
            ReportCurrencySymbol = "$"
        },
        Export = new ProfitabilityExportContext
        {
            CompanyName = "Café C.A.",
            ExportedBy = "Ana",
            GeneratedAtUtc = FixedDate
        },
        TimeZone = TimeZoneInfo.Utc
    };
}
