using System;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.Common;
using Core.Entities;
using Core.Helpers;
using Core.Interfaces;
using Inventory.Module.Data;
using Inventory.Module.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class Phase6ArchitecturalHygieneTests
{
    private InventoryDbContext CreateInMemoryDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<InventoryDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;
        return new InventoryDbContext(options);
    }

    [Fact]
    public void AppVersionHelper_ReturnsCentralizedVersion()
    {
        var version = AppVersionHelper.CurrentVersion;
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.Equal("1.0.0", version);
    }

    [Fact]
    public void TimeZoneHelper_GetTimeZone_WithValidAndInvalidId_BehavesSafely()
    {
        // Null or empty falls back to Venezuela
        var tzNull = TimeZoneHelper.GetTimeZone(null);
        Assert.NotNull(tzNull);
        Assert.Equal(TimeSpan.FromHours(-4), tzNull.BaseUtcOffset);

        var tzEmpty = TimeZoneHelper.GetTimeZone("");
        Assert.NotNull(tzEmpty);
        Assert.Equal(TimeSpan.FromHours(-4), tzEmpty.BaseUtcOffset);

        // Unknown timezone fallback to Venezuela
        var tzUnknown = TimeZoneHelper.GetTimeZone("NonExistent/Timezone_123");
        Assert.NotNull(tzUnknown);
        Assert.Equal(TimeSpan.FromHours(-4), tzUnknown.BaseUtcOffset);
    }

    [Fact]
    public async Task SettingsExchangeRateController_SetExchangeRate_PersistsOnlyToExchangeRateHistory()
    {
        using var db = CreateInMemoryDb(Guid.NewGuid().ToString());
        var currentUserServiceMock = new Mock<ICurrentUserService>();
        currentUserServiceMock.Setup(c => c.CanMutateSettings).Returns(true);

        var controller = ControllerFactory.CreateSettingsExchangeRateController(db, currentUserServiceMock.Object, new SystemSettingsService(db));

        var request = new SetExchangeRateRequest { Value = 45.75m };
        var result = await controller.SetExchangeRateAsync(request);

        Assert.IsType<OkObjectResult>(result);

        // S2 (#12): the manual rate lives only in the history table — no SystemSettings row.
        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == "ExchangeRate");
        Assert.Null(setting);

        // Verify ExchangeRateHistory was synchronized (H-API-7)
        var today = TimeZoneHelper.GetVenezuelaDate();
        var historyRecord = await db.ExchangeRateHistory.FirstOrDefaultAsync(r => r.Date == today);
        Assert.NotNull(historyRecord);
        Assert.Equal(45.75m, historyRecord.Rate);

        // Verify GetExchangeRate returns authoritative history rate
        var getResult = await controller.GetExchangeRateAsync();
        var okResult = Assert.IsType<OkObjectResult>(getResult);
        Assert.NotNull(okResult.Value);
    }

    [Fact]
    public void TimeZoneHelper_TryGetValidTimeZone_RejectsInvalidAndAcceptsValidWithoutFallback()
    {
        Assert.False(TimeZoneHelper.TryGetValidTimeZone(null, out var tzNull));
        Assert.Null(tzNull);

        Assert.False(TimeZoneHelper.TryGetValidTimeZone("   ", out var tzBlank));
        Assert.Null(tzBlank);

        Assert.False(TimeZoneHelper.TryGetValidTimeZone("Europe/Nowhere", out var tzUnknown));
        Assert.Null(tzUnknown);

        Assert.True(TimeZoneHelper.TryGetValidTimeZone($" {TimeZoneInfo.Utc.Id} ", out var tzUtc));
        Assert.NotNull(tzUtc);
        Assert.Equal(TimeSpan.Zero, tzUtc!.BaseUtcOffset);

        // Legacy DB fallback in GetTimeZone remains intact.
        Assert.Equal(TimeSpan.FromHours(-4), TimeZoneHelper.GetTimeZone("Europe/Nowhere").BaseUtcOffset);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "   ")]
    [InlineData(true, "Europe/Nowhere")]
    public async Task SettingsController_SetTimeZone_RejectsInvalidPayload_With400ProblemDetails(bool sendBody, string? timeZoneId)
    {
        using var db = CreateInMemoryDb(Guid.NewGuid().ToString());
        var currentUserServiceMock = new Mock<ICurrentUserService>();
        currentUserServiceMock.Setup(c => c.CanMutateSettings).Returns(true);
        var controller = ControllerFactory.CreateSettingsExchangeRateController(db, currentUserServiceMock.Object, new SystemSettingsService(db));

        SetTimeZoneRequest? request = sendBody ? new SetTimeZoneRequest { Id = timeZoneId } : null;
        var result = await controller.SetTimeZoneAsync(request);

        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, objectResult.StatusCode);
        var problemDetails = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(400, problemDetails.Status);
        Assert.False(await db.SystemSettings.AnyAsync(s => s.Key == "SelectedTimeZoneId"));
    }

    [Fact]
    public async Task SettingsController_SetTimeZone_ValidId_Returns200AndPersistsTrimmedId()
    {
        using var db = CreateInMemoryDb(Guid.NewGuid().ToString());
        var currentUserServiceMock = new Mock<ICurrentUserService>();
        currentUserServiceMock.Setup(c => c.CanMutateSettings).Returns(true);
        var controller = ControllerFactory.CreateSettingsExchangeRateController(db, currentUserServiceMock.Object, new SystemSettingsService(db));

        var result = await controller.SetTimeZoneAsync(new SetTimeZoneRequest { Id = $"  {TimeZoneInfo.Utc.Id}  " });

        var okResult = Assert.IsType<OkObjectResult>(result);
        var payload = Assert.IsType<TimeZoneSettingResponseDto>(okResult.Value);
        Assert.Equal(TimeZoneInfo.Utc.Id, payload.Id);

        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == "SelectedTimeZoneId");
        Assert.NotNull(setting);
        Assert.Equal(TimeZoneInfo.Utc.Id, setting!.Value);
    }
}
