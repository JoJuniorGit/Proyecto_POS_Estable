using System;
using System.Text;
using CommandCenter.Tests.Builders;
using CommandCenter.Tests.TestHelpers;
using Sales.Module.DTOs;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Comprobantes de cierre TXT/PDF: la hora impresa es la del cierre convertida a la zona del
/// comercio; nunca la hora UTC del proceso (<see cref="DateTime.UtcNow"/>).
/// </summary>
public class DailyClosureReceiptsTests
{
    private static readonly TimeZoneInfo UtcPlus1 = TimeZoneInfo.CreateCustomTimeZone(
        "Test/UTC+01", TimeSpan.FromHours(1), "UTC+01", "UTC+01");

    private static readonly TimeZoneInfo UtcMinus6 = TimeZoneInfo.CreateCustomTimeZone(
        "Test/UTC-06", TimeSpan.FromHours(-6), "UTC-06", "UTC-06");

    [Theory]
    [InlineData(1, "2025-03-10T23:30:00Z", "2025-03-11 00:30:00", "11/03/2025 00:30:00")]
    [InlineData(-6, "2025-03-11T03:30:00Z", "2025-03-10 21:30:00", "10/03/2025 21:30:00")]
    public void GenerateReceipts_UseStoreTimeZoneAndNeverUtcNow(
        int offsetHours,
        string closureUtcIso,
        string expectedTxtDate,
        string expectedPdfDate)
    {
        var zone = offsetHours == 1 ? UtcPlus1 : UtcMinus6;
        var closureUtc = DateTime.Parse(
            closureUtcIso,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        var closure = CreateClosure(closureUtc);

        string txt = DailyClosureService.GenerateReceiptContent(closure, isBlind: false, timeZone: zone);
        Assert.Contains($"Fecha/Hora:    {expectedTxtDate}", txt);
        Assert.DoesNotContain(closureUtc.ToString("yyyy-MM-dd"), txt);
        Assert.DoesNotContain(DateTime.UtcNow.ToString("yyyy-MM-dd"), txt);

        string pdfText = Encoding.ASCII.GetString(
            ClosurePdfGenerator.GeneratePdf(closure, isBlind: false, timeZone: zone));
        Assert.Contains($"Fecha: {expectedPdfDate}", pdfText);
        Assert.Contains($"Fecha Impr: {expectedPdfDate}", pdfText);
        Assert.DoesNotContain(closureUtc.ToString("dd/MM/yyyy"), pdfText);
        Assert.DoesNotContain(DateTime.UtcNow.ToString("dd/MM/yyyy"), pdfText);
    }

    [Fact]
    public void GenerateReceiptContent_UnspecifiedClosureDateKind_IsInterpretedAsUtc()
    {
        var closureUtc = new DateTime(2025, 3, 10, 23, 30, 0, DateTimeKind.Utc);
        var unspecified = DateTime.SpecifyKind(closureUtc, DateTimeKind.Unspecified);

        string fromUtc = DailyClosureService.GenerateReceiptContent(
            CreateClosure(closureUtc), isBlind: false, timeZone: UtcPlus1);
        string fromUnspecified = DailyClosureService.GenerateReceiptContent(
            CreateClosure(unspecified), isBlind: false, timeZone: UtcPlus1);

        Assert.Equal(fromUtc, fromUnspecified);
    }

    [Fact]
    public async Task WriteClosedClosureReceiptsAsync_WhenAllDirectoriesFail_ReturnsFalse()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = DailyClosureTestHelper.CreateService(context);

        // The test assembly location is a file: any directory nested below it can never be created.
        string blockedDirectory = System.IO.Path.Combine(
            typeof(DailyClosureReceiptsTests).Assembly.Location,
            "receipts");
        service.ReceiptDirectoriesProvider = () => new[] { blockedDirectory };

        bool saved = await service.WriteClosedClosureReceiptsAsync(CreateClosure(DateTime.UtcNow));

        Assert.False(saved);
    }

    [Fact]
    public async Task WriteClosedClosureReceiptsAsync_WhenOneDirectorySucceeds_ReturnsTrue()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = DailyClosureTestHelper.CreateService(context);

        string writableDirectory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "cc-pos-receipts-" + Guid.NewGuid().ToString("N"));
        service.ReceiptDirectoriesProvider = () => new[] { writableDirectory };

        try
        {
            bool saved = await service.WriteClosedClosureReceiptsAsync(CreateClosure(DateTime.UtcNow));

            Assert.True(saved);
            Assert.NotEmpty(System.IO.Directory.GetFiles(writableDirectory));
        }
        finally
        {
            if (System.IO.Directory.Exists(writableDirectory))
            {
                System.IO.Directory.Delete(writableDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WriteClosedClosureReceiptsAsync_WhenProviderThrowsBeforeDirectoriesAssigned_ReturnsFalse()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var service = DailyClosureTestHelper.CreateService(context);

        // #2 follow-up: failure before targetDirs is assigned (provider seam here; PDF/text
        // generation in production) must still surface as a total write failure, not throw.
        service.ReceiptDirectoriesProvider = () => throw new InvalidOperationException("directory resolution failed");

        bool saved = await service.WriteClosedClosureReceiptsAsync(CreateClosure(DateTime.UtcNow));

        Assert.False(saved);
    }

    private static DailyClosureResponseDto CreateClosure(DateTime closureDate) => new(
        Id: 42,
        ClosureDate: closureDate,
        UserId: "Admin",
        ExchangeRate: 40m,
        TotalExpectedBsS: 1000m,
        TotalActualBsS: 1000m,
        TotalDifferenceBsS: 0m,
        Observation: null,
        Details: new[]
        {
            new ClosureDetailResponseDto(
                Id: 421,
                DailyClosureId: 42,
                PaymentMethodId: 1,
                PaymentMethodName: "Efectivo Bs.S",
                ExpectedAmountBsS: 1000m,
                ActualAmountBsS: 1000m,
                DifferenceBsS: 0m,
                PaymentMethodCurrency: "Bs.S")
        });
}
