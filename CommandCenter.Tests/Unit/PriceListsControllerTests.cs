using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.DTOs;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

// 06-E: contrato HTTP de las listas de precio (RBAC Admin/Manager, validación de archivo).
public class PriceListsControllerTests
{
    [Fact]
    public async Task Preview_WhenCashier_Returns403AndDoesNotParse()
    {
        var (controller, service) = CreateController(canMutateCatalog: false);

        var result = await controller.PreviewAsync(FileOf(1), null);

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, objectResult.StatusCode);
        service.Verify(
            candidate => candidate.PreviewAsync(
                It.IsAny<byte[]>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Apply_WhenCashier_Returns403AndDoesNotApply()
    {
        var (controller, service) = CreateController(canMutateCatalog: false);

        var result = await controller.ApplyAsync(
            new PriceListApplyRequestDto(Guid.CreateVersion7(), new[] { new PriceListApplyItemDto(1, 10m) }));

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, objectResult.StatusCode);
        service.Verify(
            candidate => candidate.ApplyAsync(It.IsAny<PriceListApplyRequestDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Preview_WhenXls_Returns400WithoutParsing()
    {
        var (controller, service) = CreateController();

        var result = await controller.PreviewAsync(FileOf(10, "lista.xls"), null);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result.Result);
        var problem = Assert.IsType<ProblemDetails>(badRequest.Value);
        Assert.Contains("xls", problem.Detail);
        service.Verify(
            candidate => candidate.PreviewAsync(
                It.IsAny<byte[]>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Preview_WhenFileTooLarge_Returns400WithoutParsing()
    {
        var (controller, service) = CreateController();
        var file = FileOf(PriceListsController.MaxFileBytes + 1);

        var result = await controller.PreviewAsync(file, null);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        service.Verify(
            candidate => candidate.PreviewAsync(
                It.IsAny<byte[]>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Preview_WhenValid_DelegatesAndReturnsPreview()
    {
        var (controller, service) = CreateController();
        var expected = PreviewDto();
        service.Setup(candidate => candidate.PreviewAsync(
                It.IsAny<byte[]>(),
                "lista.xlsx",
                7,
                false,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var result = await controller.PreviewAsync(FileOf(10), 7);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expected, ok.Value);
    }

    [Fact]
    public async Task Preview_WithAutoCreateMissing_PassesFlagToService()
    {
        var (controller, service) = CreateController();
        var expected = PreviewDto() with { WillCreateRows = 1 };
        service.Setup(candidate => candidate.PreviewAsync(
                It.IsAny<byte[]>(),
                "lista.xlsx",
                7,
                true,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var result = await controller.PreviewAsync(FileOf(10), 7, autoCreateMissing: true);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expected, ok.Value);
    }

    [Fact]
    public async Task Preview_WhenServiceThrowsInvalidData_Returns400()
    {
        var (controller, service) = CreateController();
        service.Setup(candidate => candidate.PreviewAsync(
                It.IsAny<byte[]>(),
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidDataException("No se pudo detectar el encabezado."));

        var result = await controller.PreviewAsync(FileOf(10), null);

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Apply_WhenServiceThrowsArgument_Returns400()
    {
        var (controller, service) = CreateController();
        service.Setup(candidate => candidate.ApplyAsync(
                It.IsAny<PriceListApplyRequestDto>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentException("La lista contiene precios inválidos."));

        var result = await controller.ApplyAsync(
            new PriceListApplyRequestDto(Guid.CreateVersion7(), new[] { new PriceListApplyItemDto(1, 10m) }));

        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    [Fact]
    public async Task Apply_WithCreateIfMissingAndMetadata_DelegatesToService()
    {
        var (controller, service) = CreateController();
        var request = new PriceListApplyRequestDto(
            Guid.CreateVersion7(),
            new[]
            {
                new PriceListApplyItemDto(
                    ProductId: 0,
                    PriceUsd: 20.96m,
                    Barcode: "733739001054",
                    Code: "011264",
                    Name: "5-HTP CAP X 60 NOW",
                    CreateIfMissing: true)
            },
            "DROMEGA.xlsx");
        var expected = new PriceListApplyResultDto(
            request.BatchId,
            false,
            1,
            0,
            new[]
            {
                new PriceListAppliedRowDto(
                    10,
                    "733739001054",
                    "5-HTP CAP X 60 NOW",
                    0m,
                    20.96m,
                    Guid.CreateVersion7(),
                    1,
                    null,
                    Created: true)
            },
            CreatedCount: 1);
        service.Setup(candidate => candidate.ApplyAsync(request, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var result = await controller.ApplyAsync(request);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expected, ok.Value);
    }

    private static (PriceListsController controller, Mock<IPriceListService> service) CreateController(
        bool canMutateCatalog = true)
    {
        var service = new Mock<IPriceListService>();
        var user = new Mock<ICurrentUserService>();
        user.SetupGet(current => current.CanMutateCatalog).Returns(canMutateCatalog);
        user.SetupGet(current => current.UserId).Returns("7");
        return (new PriceListsController(service.Object, user.Object), service);
    }

    private static IFormFile FileOf(long length, string fileName = "lista.xlsx")
    {
        var stream = new MemoryStream(new byte[length > int.MaxValue ? int.MaxValue : (int)length]);
        return new FormFile(stream, 0, length, "file", fileName);
    }

    private static PriceListPreviewDto PreviewDto() => new(
        "lista.xlsx",
        "HASH",
        "Hoja1",
        1,
        new[] { "CODIGO", "PRECIO" },
        "CODIGO",
        null,
        null,
        "PRECIO",
        "USD",
        1m,
        0,
        0,
        0,
        0,
        Array.Empty<PriceListRowDto>(),
        Array.Empty<string>());
}
