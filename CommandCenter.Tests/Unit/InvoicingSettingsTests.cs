using System;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class InvoicingSettingsTests
{
    private static InventoryDbContext CreateInMemoryDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;
        return new InventoryDbContext(options);
    }

    private static InvoicingSettingsController CreateController(
        InventoryDbContext db,
        bool canMutateSettings,
        string userId = "1")
    {
        var mockUser = new Mock<ICurrentUserService>();
        mockUser.Setup(u => u.CanMutateSettings).Returns(canMutateSettings);
        mockUser.Setup(u => u.UserId).Returns(userId);
        return new InvoicingSettingsController(new SystemSettingsService(db), mockUser.Object);
    }

    [Fact]
    public async Task Get_WhenNotConfigured_ReturnsFalseDefault()
    {
        using var db = CreateInMemoryDb(Guid.NewGuid().ToString());
        var controller = CreateController(db, canMutateSettings: false);

        var result = await controller.GetAsync();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<InvoicingSettingsDto>(ok.Value);
        Assert.False(dto.Enabled);
    }

    [Fact]
    public async Task Set_AsAdmin_ThenGet_PersistsTrue()
    {
        using var db = CreateInMemoryDb(Guid.NewGuid().ToString());
        var controller = CreateController(db, canMutateSettings: true);

        await controller.SetAsync(new InvoicingSettingsDto { Enabled = true });

        var result = await controller.GetAsync();
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<InvoicingSettingsDto>(ok.Value);
        Assert.True(dto.Enabled);
    }

    [Fact]
    public async Task Set_WithoutMutationPermission_ReturnsForbidden()
    {
        using var db = CreateInMemoryDb(Guid.NewGuid().ToString());
        var controller = CreateController(db, canMutateSettings: false);

        var result = await controller.SetAsync(new InvoicingSettingsDto { Enabled = true });

        var objectResult = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(Microsoft.AspNetCore.Http.StatusCodes.Status403Forbidden, objectResult.StatusCode);
    }
}
