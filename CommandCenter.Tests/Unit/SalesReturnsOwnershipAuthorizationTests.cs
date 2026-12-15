using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.Entities;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// #8: Verifica autorización fail-closed por propiedad en SalesReturnsController:
/// - Cajero B recibe 403 uniforme tanto en IDs ajenos como inexistentes (sin enumeración 404);
/// - Cajero dueño de la venta o ejecutor de la devolución accede (200);
/// - Admin/Manager mantienen bypass elevado (200 en existentes, 404 en inexistentes).
/// </summary>
public class SalesReturnsOwnershipAuthorizationTests
{
    private static SalesReturnsController CreateController(
        ISalesReturnService returnService,
        int userId,
        UserRole role)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns(userId.ToString());
        currentUser.SetupGet(u => u.UserRole).Returns(role);

        var settings = new Mock<ISystemSettingsService>();
        settings.Setup(s => s.GetSettingAsync(It.IsAny<string>())).ReturnsAsync((string?)null);

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(ClaimTypes.Role, role.ToString())
            }, "TestAuth"))
        };

        return new SalesReturnsController(returnService, currentUser.Object, settings.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static Mock<ISalesReturnService> CreateMockService(int saleOwnerId, int returnCreatorId)
    {
        var service = new Mock<ISalesReturnService>();
        service.Setup(s => s.GetSaleOwnershipAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, saleOwnerId));
        service.Setup(s => s.GetSaleOwnershipAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, null));

        service.Setup(s => s.GetReturnOwnershipAsync(20, It.IsAny<CancellationToken>()))
            .ReturnsAsync((returnCreatorId, saleOwnerId));
        service.Setup(s => s.GetReturnOwnershipAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((int? CreatedByUserId, int? OriginalSaleCashierId)?)null);

        service.Setup(s => s.GetReturnableSaleAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReturnableSaleDto
            {
                SaleId = 10,
                Items = new List<ReturnableSaleItemDto>
                {
                    new() { OriginalOrderItemId = 1, ProductId = 1, ProductName = "Prod", UnitCostAtSaleUsd = 5m }
                }
            });
        service.Setup(s => s.GetReturnableSaleAsync(999, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Factura / Venta #999 no encontrada."));

        service.Setup(s => s.PreviewReturnAsync(10, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnPreviewDto
            {
                OriginalSaleId = 10,
                Lines = new List<SalesReturnItemDto> { new() { Id = 1, UnitCostAtSale = 5m } }
            });
        service.Setup(s => s.PreviewReturnAsync(999, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Factura / Venta #999 no encontrada."));

        service.Setup(s => s.GetReturnsForSaleAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SalesReturnSummaryDto>
            {
                new() { Id = 20, ReturnNumber = "DEV-00020", Items = new List<SalesReturnItemDto> { new() { UnitCostAtSale = 5m } } }
            });

        service.Setup(s => s.GetReturnByIdAsync(20, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesReturnResultDto
            {
                Id = 20,
                ReturnNumber = "DEV-00020",
                OriginalOrderId = 10,
                CreatedByUserId = returnCreatorId,
                Items = new List<SalesReturnItemDto> { new() { UnitCostAtSale = 5m } }
            });
        service.Setup(s => s.GetReturnByIdAsync(999, It.IsAny<CancellationToken>()))
            .ReturnsAsync((SalesReturnResultDto?)null);

        var ticket = new SalesReturnTicketDto
        {
            ReturnId = 20,
            ReturnNumber = "DEV-00020",
            OriginalOrderId = 10,
            CreatedAtUtc = DateTime.UtcNow,
            CashierName = "Cajero A",
            CustomerName = "Cliente",
            CustomerCedula = "V-12345678",
            ReasonLabel = "Defecto",
            ResolutionLabel = "Nota",
            Items = new List<SalesReturnTicketItemDto>
            {
                new() { ProductName = "Prod", GoodConditionQty = 1m, LineTotalBsS = 500m }
            }
        };
        service.Setup(s => s.GetReturnTicketDataAsync(20, It.IsAny<CancellationToken>())).ReturnsAsync(ticket);
        service.Setup(s => s.GetReturnTicketDataAsync(999, It.IsAny<CancellationToken>())).ReturnsAsync((SalesReturnTicketDto?)null);

        return service;
    }

    private static void AssertForbidden(IActionResult? actionResult)
    {
        var obj = Assert.IsAssignableFrom<ObjectResult>(actionResult);
        Assert.Equal(StatusCodes.Status403Forbidden, obj.StatusCode);
    }

    [Theory]
    [InlineData(10)]  // foreign ID belonging to Cashier A
    [InlineData(999)] // non-existent ID (must also return 403, never 404)
    public async Task ForeignOrNonExistentIds_ForCashierB_AllSixReadAndPreviewEndpointsReturn403(int targetId)
    {
        var service = CreateMockService(saleOwnerId: 7, returnCreatorId: 7);
        var cashierB = CreateController(service.Object, userId: 99, UserRole.Cashier);

        AssertForbidden((await cashierB.GetReturnableSaleAsync(targetId, CancellationToken.None)).Result);
        AssertForbidden((await cashierB.PreviewReturnAsync(targetId, new PreviewSalesReturnRequest(), CancellationToken.None)).Result);
        AssertForbidden((await cashierB.GetReturnsForSaleAsync(targetId, CancellationToken.None)).Result);
        AssertForbidden((await cashierB.GetReturnByIdAsync(targetId, CancellationToken.None)).Result);
        AssertForbidden((await cashierB.GetReturnTicketAsync(targetId, CancellationToken.None)).Result);
        AssertForbidden(await cashierB.GetReturnReceiptPdfAsync(targetId, CancellationToken.None));

        service.Verify(s => s.GetReturnableSaleAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.PreviewReturnAsync(It.IsAny<int>(), It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.GetReturnsForSaleAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.GetReturnByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.GetReturnTicketDataAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OwningCashier_AllSixEndpointsReturn200_AndStillMaskCosts()
    {
        var service = CreateMockService(saleOwnerId: 7, returnCreatorId: 7);
        var cashierA = CreateController(service.Object, userId: 7, UserRole.Cashier);

        var returnable = Assert.IsType<ReturnableSaleDto>(
            Assert.IsType<OkObjectResult>((await cashierA.GetReturnableSaleAsync(10)).Result).Value);
        Assert.Null(returnable.Items[0].UnitCostAtSaleUsd);

        var preview = Assert.IsType<SalesReturnPreviewDto>(
            Assert.IsType<OkObjectResult>((await cashierA.PreviewReturnAsync(10, new PreviewSalesReturnRequest())).Result).Value);
        Assert.Null(preview.Lines[0].UnitCostAtSale);

        var summaries = Assert.IsAssignableFrom<IReadOnlyList<SalesReturnSummaryDto>>(
            Assert.IsType<OkObjectResult>((await cashierA.GetReturnsForSaleAsync(10)).Result).Value);
        Assert.Null(summaries[0].Items[0].UnitCostAtSale);

        var detail = Assert.IsType<SalesReturnResultDto>(
            Assert.IsType<OkObjectResult>((await cashierA.GetReturnByIdAsync(20)).Result).Value);
        Assert.Null(detail.Items[0].UnitCostAtSale);

        Assert.IsType<OkObjectResult>((await cashierA.GetReturnTicketAsync(20)).Result);
        Assert.IsType<FileContentResult>(await cashierA.GetReturnReceiptPdfAsync(20));
    }

    [Fact]
    public async Task ExecutingCashierOnAdminSale_CanReadReturnTicketAndPdf_WhileThirdPartyCashierIsBlocked()
    {
        // Mirrors Criterio8: Admin (8205) created the original sale; Cashier (8206) executed the return.
        var service = CreateMockService(saleOwnerId: 8205, returnCreatorId: 8206);
        var executingCashier = CreateController(service.Object, userId: 8206, UserRole.Cashier);
        var thirdPartyCashier = CreateController(service.Object, userId: 8299, UserRole.Cashier);

        Assert.IsType<OkObjectResult>((await executingCashier.GetReturnByIdAsync(20)).Result);
        Assert.IsType<OkObjectResult>((await executingCashier.GetReturnTicketAsync(20)).Result);
        Assert.IsType<FileContentResult>(await executingCashier.GetReturnReceiptPdfAsync(20));

        // Sale-scoped endpoints remain restricted to originalSale.CashierId for non-elevated callers.
        AssertForbidden((await executingCashier.GetReturnableSaleAsync(10)).Result);

        AssertForbidden((await thirdPartyCashier.GetReturnByIdAsync(20)).Result);
        AssertForbidden((await thirdPartyCashier.GetReturnTicketAsync(20)).Result);
        AssertForbidden(await thirdPartyCashier.GetReturnReceiptPdfAsync(20));
    }

    [Fact]
    public async Task DriverRole_AllSixEndpointsReturn403()
    {
        var service = CreateMockService(saleOwnerId: 7, returnCreatorId: 7);
        var driver = CreateController(service.Object, userId: 7, UserRole.Driver);

        AssertForbidden((await driver.GetReturnableSaleAsync(10, CancellationToken.None)).Result);
        AssertForbidden((await driver.PreviewReturnAsync(10, new PreviewSalesReturnRequest(), CancellationToken.None)).Result);
        AssertForbidden((await driver.GetReturnsForSaleAsync(10, CancellationToken.None)).Result);
        AssertForbidden((await driver.GetReturnByIdAsync(20, CancellationToken.None)).Result);
        AssertForbidden((await driver.GetReturnTicketAsync(20, CancellationToken.None)).Result);
        AssertForbidden(await driver.GetReturnReceiptPdfAsync(20, CancellationToken.None));
    }

    [Theory]
    [InlineData(UserRole.Admin)]
    [InlineData(UserRole.Manager)]
    public async Task ElevatedRoles_SucceedOnForeignIds_AndReceive404OnMissingIds(UserRole role)
    {
        var service = CreateMockService(saleOwnerId: 7, returnCreatorId: 7);
        var elevated = CreateController(service.Object, userId: 1, role);

        Assert.IsType<OkObjectResult>((await elevated.GetReturnableSaleAsync(10)).Result);
        Assert.IsType<OkObjectResult>((await elevated.PreviewReturnAsync(10, new PreviewSalesReturnRequest())).Result);
        Assert.IsType<OkObjectResult>((await elevated.GetReturnsForSaleAsync(10)).Result);
        Assert.IsType<OkObjectResult>((await elevated.GetReturnByIdAsync(20)).Result);
        Assert.IsType<OkObjectResult>((await elevated.GetReturnTicketAsync(20)).Result);
        Assert.IsType<FileContentResult>(await elevated.GetReturnReceiptPdfAsync(20));

        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>((await elevated.GetReturnableSaleAsync(999)).Result).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>((await elevated.PreviewReturnAsync(999, new PreviewSalesReturnRequest())).Result).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>((await elevated.GetReturnByIdAsync(999)).Result).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>((await elevated.GetReturnTicketAsync(999)).Result).StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>(await elevated.GetReturnReceiptPdfAsync(999)).StatusCode);
    }

    [Fact]
    public async Task SalesReturnService_OwnershipLookups_ReturnAccurateMetadataFromDatabase()
    {
        var (db, conn) = TestDatabaseFactory.CreateSqliteSalesDbContext();
        using (conn)
        using (db)
        {
            db.Users.AddRange(
                new User { Id = 7, Name = "Cajero A", Cedula = "V-7000001", Username = "ca", Role = UserRole.Cashier, IsActive = true },
                new User { Id = 8, Name = "Cajero B", Cedula = "V-8000001", Username = "cb", Role = UserRole.Cashier, IsActive = true });
            db.Customers.Add(new Customer { Id = 1, CedulaOrRif = "V-11111111", Name = "Cliente", IsActive = true });
            db.Sales.Add(new Sale
            {
                Id = 55,
                CashierId = 7,
                CustomerId = 1,
                Status = SaleStatus.Completed,
                SaleType = SaleType.Merchandise,
                AppliedRate = 50m,
                PrimaryCurrencyCode = "USD",
                MonetaryMode = "Dual"
            });
            db.SalesReturns.Add(new SalesReturn
            {
                Id = 77,
                ReturnNumber = "DEV-00077",
                OriginalOrderId = 55,
                CreatedByUserId = 8,
                PrimaryCurrencyCode = "USD",
                MonetaryMode = "Dual"
            });
            await db.SaveChangesAsync();

            var settings = new Mock<ISystemSettingsService>();
            var service = new SalesReturnService(
                db,
                Mock.Of<IInventoryService>(),
                Mock.Of<ICashDrawerService>(),
                Mock.Of<ICustomerCreditService>(),
                settings.Object);

            var existingSale = await service.GetSaleOwnershipAsync(55, CancellationToken.None);
            Assert.True(existingSale.Exists);
            Assert.Equal(7, existingSale.CashierId);

            var missingSale = await service.GetSaleOwnershipAsync(999, CancellationToken.None);
            Assert.False(missingSale.Exists);
            Assert.Null(missingSale.CashierId);

            var existingReturn = await service.GetReturnOwnershipAsync(77, CancellationToken.None);
            Assert.NotNull(existingReturn);
            Assert.Equal(8, existingReturn!.Value.CreatedByUserId);
            Assert.Equal(7, existingReturn.Value.OriginalSaleCashierId);

            var missingReturn = await service.GetReturnOwnershipAsync(999, CancellationToken.None);
            Assert.Null(missingReturn);
        }
    }
}
