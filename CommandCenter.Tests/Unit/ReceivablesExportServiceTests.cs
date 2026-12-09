using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Core.Constants;
using Core.DTOs;
using Core.Interfaces;
using Moq;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Exportación server-side de Deudas Pagadas y constancia de cancelación: CSV/XLSX/PDF con los
/// snapshots históricos, sin recalcular tasas, con streaming por página y cap compartido.
/// </summary>
public class ReceivablesExportServiceTests
{
    private static readonly TimeZoneInfo PlusTwoZone =
        TimeZoneInfo.CreateCustomTimeZone("Test+02", TimeSpan.FromHours(2), "Test +02", "Test +02");

    private static Mock<ICreditService> CreateCreditService()
    {
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesListDto
            {
                Items = new List<PaidReceivableItemDto>
                {
                    new()
                    {
                        ObligationId = 12,
                        InvoiceNumber = 288,
                        SaleId = 288,
                        CustomerName = "Ana Pérez",
                        CustomerDocument = "V-12345678",
                        IssuedAt = DateTime.UtcNow.AddDays(-20),
                        DueDate = DateTime.UtcNow.AddDays(-5),
                        PaidAt = DateTime.UtcNow.AddDays(-2),
                        DaysToSettle = 18,
                        SettledOnTime = false,
                        OriginalAmountUsd = 60m,
                        TotalPaidUsd = 60m,
                        TotalPaidLocalHistorical = 3120m,
                        PaymentsCount = 2,
                        PaymentMethodsSummary = "Pago Móvil"
                    }
                },
                Summary = new PaidReceivablesSummaryDto
                {
                    PaidDebtsCount = 1,
                    TotalCollectedUsd = 60m,
                    TotalCollectedLocalHistorical = 3120m,
                    TotalPaymentsCount = 2,
                    AverageDaysToSettle = 18m
                },
                TotalCount = 1,
                Page = 1,
                PageSize = 25,
                HasMore = false
            });

        credit.Setup(service => service.GetPaidReceivablePaymentsAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablePaymentsListDto
            {
                Items = new List<PaidReceivablePaymentItemDto>
                {
                    new()
                    {
                        PaymentId = 301,
                        PaidAt = DateTime.UtcNow.AddDays(-2),
                        CashierName = "Cajera",
                        CustomerName = "Ana Pérez",
                        CustomerDocument = "V-12345678",
                        PaymentMethodName = "Pago Móvil",
                        PaymentCurrency = "Bs.S",
                        AmountPaidInCurrency = 3120m,
                        ExchangeRateApplied = 52m,
                        AmountCreditedUsd = 60m,
                        Reference = "1234",
                        ImputationMode = "FIFO",
                        Status = "Aplicado",
                        InvoiceSummary = "F00288"
                    }
                },
                Summary = new PaidReceivablesSummaryDto
                {
                    PaidDebtsCount = 1,
                    TotalCollectedUsd = 60m,
                    TotalCollectedLocalHistorical = 3120m,
                    TotalPaymentsCount = 1
                },
                TotalCount = 1,
                Page = 1,
                PageSize = 25,
                HasMore = false
            });

        credit.Setup(service => service.GetReceivablePaymentTimelineAsync(12, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceivablePaymentTimelineDto
            {
                ObligationId = 12,
                InvoiceNumber = 288,
                SaleId = 288,
                CustomerName = "Ana Pérez",
                CustomerDocument = "V-12345678",
                Status = "Pagada",
                OriginalAmountUsd = 60m,
                TotalPaidUsd = 60m,
                BalanceUsd = 0m,
                IssuedAt = DateTime.UtcNow.AddDays(-20),
                DueDate = DateTime.UtcNow.AddDays(-5),
                Payments = new List<ObligationPaymentTimelineItemDto>
                {
                    new()
                    {
                        PaymentId = 301,
                        SequenceNumber = 1,
                        PaidAt = DateTime.UtcNow.AddDays(-2),
                        PaymentMethodName = "Pago Móvil",
                        PaymentCurrency = "Bs.S",
                        AmountPaidInCurrency = 3120m,
                        ExchangeRateApplied = 52m,
                        AmountCreditedUsd = 60m,
                        RunningBalanceAfterUsd = 0m,
                        Status = "Aplicado"
                    }
                }
            });

        return credit;
    }

    private static PaidReceivableItemDto CreateItem(
        string customerName,
        string paymentMethodsSummary,
        DateTime paidAt)
    {
        return new PaidReceivableItemDto
        {
            ObligationId = 1,
            InvoiceNumber = 1,
            SaleId = 1,
            CustomerName = customerName,
            CustomerDocument = "V-1",
            IssuedAt = paidAt,
            DueDate = paidAt,
            PaidAt = paidAt,
            DaysToSettle = 1,
            SettledOnTime = true,
            OriginalAmountUsd = 1m,
            TotalPaidUsd = 1m,
            TotalPaidLocalHistorical = 1m,
            PaymentsCount = 1,
            PaymentMethodsSummary = paymentMethodsSummary
        };
    }

    private static PaidReceivablePaymentItemDto CreatePayment(DateTime paidAt, string reference)
    {
        return new PaidReceivablePaymentItemDto
        {
            PaymentId = 1,
            PaidAt = paidAt,
            CashierName = "Cajera",
            CustomerName = "Ana Pérez",
            CustomerDocument = "V-1",
            PaymentMethodName = "Pago Móvil",
            PaymentCurrency = "Bs.S",
            AmountPaidInCurrency = 1m,
            ExchangeRateApplied = 1m,
            AmountCreditedUsd = 1m,
            Reference = reference,
            ImputationMode = "FIFO",
            Status = "Aplicado",
            InvoiceSummary = "F00001"
        };
    }

    private static Mock<ICreditService> CreateSingleItemCreditService(PaidReceivableItemDto item)
    {
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesListDto
            {
                Items = new List<PaidReceivableItemDto> { item },
                Summary = new PaidReceivablesSummaryDto { PaidDebtsCount = 1, TotalCollectedUsd = 1m, TotalPaymentsCount = 1 },
                TotalCount = 1,
                Page = 1,
                PageSize = 200,
                HasMore = false
            });
        return credit;
    }

    private sealed class FixedTimeZoneProvider : ITimeZoneProvider
    {
        private readonly TimeZoneInfo _timeZone;

        public FixedTimeZoneProvider(TimeZoneInfo timeZone)
        {
            _timeZone = timeZone;
        }

        public Task<TimeZoneInfo> GetTimeZoneInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_timeZone);

        public Task<string> GetTimeZoneIdAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_timeZone.Id);

        public void Invalidate()
        {
        }
    }

    [Fact]
    public async Task ExportPaid_Csv_ContainsHistoricalHeaderAndRow()
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        var file = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", "csv");

        string text = Encoding.UTF8.GetString(file.Content);
        Assert.Contains("Total pagado USD", text);
        Assert.Contains("F00288", text);
        Assert.Contains("Ana Pérez", text);
        Assert.Equal("text/csv; charset=utf-8", file.ContentType);
    }

    [Fact]
    public async Task ExportPaid_Csv_PreservesUtf8BomAndSemicolonSeparator()
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        var file = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", "csv");

        Assert.True(file.Content.Length > 3);
        Assert.Equal(0xEF, file.Content[0]);
        Assert.Equal(0xBB, file.Content[1]);
        Assert.Equal(0xBF, file.Content[2]);
        Assert.Contains("Documento;Cliente", Encoding.UTF8.GetString(file.Content));
    }

    [Theory]
    [InlineData("=HYPERLINK")]
    [InlineData("+cmd")]
    [InlineData("-2+3")]
    [InlineData("@SUM")]
    public async Task ExportPaid_Csv_NeutralizesFormulaInjectionInCustomerAndMethods(string payload)
    {
        var credit = CreateSingleItemCreditService(CreateItem(payload, payload, new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc)));
        var service = new ReceivablesExportService(credit.Object);

        var file = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", "csv");
        string text = Encoding.UTF8.GetString(file.Content);

        Assert.Contains($"'{payload}", text);
        Assert.DoesNotContain($";{payload};", text);
    }

    [Theory]
    [InlineData("=HYPERLINK")]
    [InlineData("+cmd")]
    [InlineData("-2+3")]
    [InlineData("@SUM")]
    public async Task ExportPaid_PaymentCsv_NeutralizesFormulaInjectionInReference(string payload)
    {
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetPaidReceivablePaymentsAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablePaymentsListDto
            {
                Items = new List<PaidReceivablePaymentItemDto>
                {
                    CreatePayment(new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc), payload)
                },
                Summary = new PaidReceivablesSummaryDto { PaidDebtsCount = 1, TotalCollectedUsd = 1m, TotalPaymentsCount = 1 },
                TotalCount = 1,
                Page = 1,
                PageSize = 200,
                HasMore = false
            });
        var service = new ReceivablesExportService(credit.Object);

        var file = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "payment", "csv");
        string text = Encoding.UTF8.GetString(file.Content);

        Assert.Contains($"'{payload}", text);
        Assert.DoesNotContain($";{payload};", text);
    }

    [Theory]
    [InlineData("payments")]
    [InlineData("invoices")]
    [InlineData("paymentx")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ExportPaid_RejectsUnknownMode(string mode)
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ExportPaidAsync(new PaidReceivablesFilterDto(), mode, "csv"));
    }

    [Theory]
    [InlineData(" PAYMENT ")]
    [InlineData("Invoice")]
    public async Task ExportPaid_AcceptsTrimmedCaseInsensitiveMode(string mode)
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        var file = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), mode, "csv");

        Assert.True(file.Content.Length > 0);
    }

    [Fact]
    public async Task ValidatePaidExport_RejectsUnknownMode()
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ValidatePaidExportAsync(new PaidReceivablesFilterDto(), "payments", "csv"));
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("xlsx")]
    [InlineData("pdf")]
    public async Task ExportPaid_ExceedingSharedCap_ThrowsClearValidationError(string format)
    {
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesListDto
            {
                Items = new List<PaidReceivableItemDto>(),
                TotalCount = ExportLimits.MaxRows + 1,
                Page = 1,
                PageSize = 200,
                HasMore = true
            });
        var service = new ReceivablesExportService(credit.Object);

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", format));

        Assert.Contains("50", exception.Message);
        Assert.Contains("máximo permitido", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidatePaidExport_ExceedingSharedCap_ThrowsBeforeHeaders()
    {
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesListDto
            {
                Items = new List<PaidReceivableItemDto>(),
                TotalCount = ExportLimits.MaxRows + 1,
                Page = 1,
                PageSize = 1,
                HasMore = true
            });
        var service = new ReceivablesExportService(credit.Object);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ValidatePaidExportAsync(new PaidReceivablesFilterDto(), "invoice", "csv"));
    }

    [Fact]
    public async Task ExportPaidCsv_StopsPagingWhenHasMoreButPageIsEmpty()
    {
        var pageCalls = 0;
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaidReceivablesFilterDto filter, CancellationToken _) =>
            {
                pageCalls++;
                return filter.Page switch
                {
                    1 => new PaidReceivablesListDto
                    {
                        Items = new List<PaidReceivableItemDto>
                        {
                            CreateItem("Ana Pérez", "Pago Móvil", new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc))
                        },
                        TotalCount = 1,
                        Page = 1,
                        PageSize = 200,
                        HasMore = true
                    },
                    2 => new PaidReceivablesListDto
                    {
                        Items = new List<PaidReceivableItemDto>(),
                        TotalCount = 1,
                        Page = 2,
                        PageSize = 200,
                        HasMore = true
                    },
                    _ => throw new InvalidOperationException("Se paginó más allá de la página vacía.")
                };
            });
        var service = new ReceivablesExportService(credit.Object);
        using var stream = new MemoryStream();

        await service.ExportPaidCsvAsync(new PaidReceivablesFilterDto(), "invoice", stream, CancellationToken.None);

        string text = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Equal(2, pageCalls);
        Assert.Equal(1, CountOccurrences(text, "F00001"));
    }

    [Fact]
    public async Task ExportPaid_UsesConfiguredTimeZoneForLocalDatesAndFileNameStamp()
    {
        var instant = new DateTime(2026, 1, 15, 22, 30, 0, DateTimeKind.Utc);
        var credit = CreateCreditService();
        credit.Setup(service => service.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesListDto
            {
                Items = new List<PaidReceivableItemDto>
                {
                    CreateItem("Ana Pérez", "Pago Móvil", instant)
                },
                Summary = new PaidReceivablesSummaryDto { PaidDebtsCount = 1, TotalCollectedUsd = 1m, TotalPaymentsCount = 1 },
                TotalCount = 1,
                Page = 1,
                PageSize = 200,
                HasMore = false
            });
        credit.Setup(service => service.GetPaidReceivablePaymentsAsync(It.IsAny<PaidReceivablesFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablePaymentsListDto
            {
                Items = new List<PaidReceivablePaymentItemDto> { CreatePayment(instant, "1234") },
                Summary = new PaidReceivablesSummaryDto { PaidDebtsCount = 1, TotalCollectedUsd = 1m, TotalPaymentsCount = 1 },
                TotalCount = 1,
                Page = 1,
                PageSize = 200,
                HasMore = false
            });
        var service = new ReceivablesExportService(credit.Object, new FixedTimeZoneProvider(PlusTwoZone));

        string stampBefore = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PlusTwoZone)
            .ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture);
        var invoice = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", "csv");
        var payment = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "payment", "csv");
        string stampAfter = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PlusTwoZone)
            .ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture);

        string invoiceText = Encoding.UTF8.GetString(invoice.Content);
        string paymentText = Encoding.UTF8.GetString(payment.Content);

        Assert.Contains("16/01/2026", invoiceText);
        Assert.DoesNotContain("15/01/2026", invoiceText);
        Assert.Contains("16/01/2026 00:30", paymentText);
        Assert.True(
            invoice.FileName.Contains(stampBefore, StringComparison.Ordinal)
                || invoice.FileName.Contains(stampAfter, StringComparison.Ordinal),
            $"El nombre '{invoice.FileName}' no usa la zona configurada ({stampBefore}/{stampAfter}).");
    }

    [Fact]
    public async Task ExportPaid_Xlsx_And_Pdf_AreBinaryDocuments()
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        var xlsx = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", "xlsx");
        var pdf = await service.ExportPaidAsync(new PaidReceivablesFilterDto(), "invoice", "pdf");

        Assert.True(xlsx.Content.Length > 0);
        Assert.Equal((byte)'P', xlsx.Content[0]);
        Assert.Equal((byte)'K', xlsx.Content[1]);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf.Content, 0, 4));
        Assert.Equal("application/pdf", pdf.ContentType);
    }

    [Fact]
    public async Task ExportStatement_ReturnsCancellationPdfWithPayments()
    {
        var service = new ReceivablesExportService(CreateCreditService().Object);

        var file = await service.ExportStatementAsync(12);

        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(file.Content, 0, 4));
        Assert.Contains("Constancia", file.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("application/pdf", file.ContentType);
    }

    [Fact]
    public async Task ExportStatement_UsesConfiguredTimeZoneForLocalDates()
    {
        var instant = new DateTime(2026, 1, 15, 22, 30, 0, DateTimeKind.Utc);
        var credit = new Mock<ICreditService>();
        credit.Setup(service => service.GetReceivablePaymentTimelineAsync(12, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceivablePaymentTimelineDto
            {
                ObligationId = 12,
                InvoiceNumber = 288,
                SaleId = 288,
                CustomerName = "Ana Pérez",
                CustomerDocument = "V-12345678",
                Status = "Pagada",
                OriginalAmountUsd = 60m,
                TotalPaidUsd = 60m,
                BalanceUsd = 0m,
                IssuedAt = instant,
                DueDate = instant,
                Payments = new List<ObligationPaymentTimelineItemDto>
                {
                    new()
                    {
                        PaymentId = 1,
                        SequenceNumber = 1,
                        PaidAt = instant,
                        PaymentMethodName = "Pago Móvil",
                        PaymentCurrency = "Bs.S",
                        AmountPaidInCurrency = 3120m,
                        ExchangeRateApplied = 52m,
                        AmountCreditedUsd = 60m,
                        RunningBalanceAfterUsd = 0m,
                        Status = "Aplicado"
                    }
                }
            });
        var service = new ReceivablesExportService(credit.Object, new FixedTimeZoneProvider(PlusTwoZone));

        var file = await service.ExportStatementAsync(12);
        string text = Encoding.ASCII.GetString(file.Content);

        Assert.Contains("16/01/2026", text);
        Assert.Contains("16/01/2026 00:30", text);
        Assert.DoesNotContain("15/01/2026", text);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
