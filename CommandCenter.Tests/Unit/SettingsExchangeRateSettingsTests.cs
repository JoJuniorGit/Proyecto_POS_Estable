using System;
using System.Linq;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Entities;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S2 (#12): the manual exchange rate lives only in the history table. POST must not duplicate
/// the write into SystemSettings, and GET must not fall back to a SystemSettings row when the
/// history has no rate for today (history rate 0 => Value 0, same DTO shape).
/// </summary>
public class SettingsExchangeRateSettingsTests
{
    private static InventoryDbContext CreateInMemoryDb()
        => new(new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options);

    private static SettingsExchangeRateController CreateController(InventoryDbContext db)
    {
        var mockUser = new Mock<ICurrentUserService>();
        mockUser.Setup(u => u.CanMutateSettings).Returns(true);
        return ControllerFactory.CreateSettingsExchangeRateController(db, mockUser.Object, new SystemSettingsService(db));
    }

    [Fact]
    public async Task GetExchangeRate_WhenHistoryEmpty_IgnoresSettingsFallback_ReturnsZero()
    {
        using var db = CreateInMemoryDb();
        db.SystemSettings.Add(new SystemSetting { Key = "ExchangeRate", Value = "99.5", LastUpdated = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        var result = await controller.GetExchangeRateAsync();

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<SettingValueResponseDto>(ok.Value);
        Assert.Equal(0m, dto.Value);
        Assert.Null(dto.LastUpdated);
    }

    [Fact]
    public async Task SetExchangeRate_PersistsOnlyToHistory_NotToSettings()
    {
        using var db = CreateInMemoryDb();
        var controller = CreateController(db);

        var result = await controller.SetExchangeRateAsync(new SetExchangeRateRequest { Value = 45.75m });

        var ok = Assert.IsType<OkObjectResult>(result);
        var dto = Assert.IsType<SettingValueResponseDto>(ok.Value);
        Assert.Equal(45.75m, dto.Value);

        Assert.False(await db.SystemSettings.AnyAsync(s => s.Key == "ExchangeRate"));
        Assert.True(await db.ExchangeRateHistory.AnyAsync(r => r.Rate == 45.75m));
    }
}
