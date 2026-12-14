using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// LOTE 21 (S2): the export controller must reject an invalid mode with 400 before it commits
/// CSV response headers, so the client receives ProblemDetails instead of a broken download.
/// </summary>
public class Lote21ReceivablesControllerTests
{
    [Fact]
    public async Task ExportPaidAsync_InvalidMode_Returns400WithoutStartingResponse()
    {
        var credit = new Mock<ICreditService>();
        var service = new ReceivablesExportService(credit.Object);
        var controller = new ReceivablesController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = await controller.ExportPaidAsync(
            new PaidReceivablesFilterDto(),
            "csv",
            "payments",
            service,
            CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        Assert.Null(controller.Response.ContentType);
        Assert.False(controller.Response.HasStarted);
        credit.VerifyNoOtherCalls();
    }
}
