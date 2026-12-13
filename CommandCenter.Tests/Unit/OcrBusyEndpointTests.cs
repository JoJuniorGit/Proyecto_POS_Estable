using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Interfaces;
using Inventory.Module.Services.Ocr;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Ola 2 S1 (#6): OCR gate saturado tras espera acotada → OcrBusyException en el motor
/// y 503 ProblemDetails en español en el endpoint.
/// </summary>
public class OcrBusyEndpointTests
{
    [Fact]
    public async Task RecognizeAsync_WhenGateHeldBeyondBoundedWait_ThrowsOcrBusyException()
    {
        using var engine = new TesseractOcrEngine();
        engine.ProcessGateWaitTimeout = TimeSpan.FromMilliseconds(100);
        await engine.ProcessGate.WaitAsync();
        try
        {
            var image = new OcrImage(new byte[] { 1, 2, 3 }, 1, 1);

            var exception = await Assert.ThrowsAsync<OcrBusyException>(
                () => engine.RecognizeAsync(image, CancellationToken.None));

            Assert.Equal("Servicio OCR ocupado, intente nuevamente.", exception.Message);
        }
        finally
        {
            engine.ProcessGate.Release();
        }
    }

    [Fact]
    public async Task RecognizeAsync_WhenCancelledWhileWaiting_ThrowsOperationCanceled()
    {
        using var engine = new TesseractOcrEngine();
        await engine.ProcessGate.WaitAsync();
        try
        {
            var image = new OcrImage(new byte[] { 1, 2, 3 }, 1, 1);
            using var cts = new CancellationTokenSource();
            var pending = engine.RecognizeAsync(image, cts.Token);
            await cts.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        finally
        {
            engine.ProcessGate.Release();
        }
    }

    [Fact]
    public async Task OcrExtractionGate_WhenHeld_SecondAcquireFailsFastWithOcrBusyException()
    {
        using var gate = new OcrExtractionGate();

        var lease = await gate.AcquireAsync(CancellationToken.None);
        try
        {
            var exception = await Assert.ThrowsAsync<OcrBusyException>(
                () => gate.AcquireAsync(CancellationToken.None));

            Assert.Equal("Servicio OCR ocupado, intente nuevamente.", exception.Message);
        }
        finally
        {
            lease.Dispose();
        }

        // Released: acquiring again succeeds (and a double dispose is harmless).
        var secondLease = await gate.AcquireAsync(CancellationToken.None);
        secondLease.Dispose();
        secondLease.Dispose();
    }

    [Fact]
    public async Task OcrExtractAsync_WhenEngineBusy_Returns503SpanishProblemDetails()
    {
        var ocrMock = new Mock<IOcrExtractionService>();
        ocrMock
            .Setup(s => s.ExtractAsync(It.IsAny<OcrExtractionRequestDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OcrBusyException());
        var supplierMock = new Mock<ISupplierInvoiceService>();
        var userMock = new Mock<ICurrentUserService>();
        var controller = new SupplierInvoicesController(supplierMock.Object, ocrMock.Object, userMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        var file = new FormFile(new MemoryStream(pngBytes), 0, pngBytes.Length, "file", "factura.png");

        var result = await controller.OcrExtractAsync(file, null, null, null, null, null, null, null, CancellationToken.None);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, problem.Status);
        Assert.Equal("Servicio OCR ocupado, intente nuevamente.", problem.Detail);
    }
}
