using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Backend.API.Services;
using Core.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Audit Round 4 (#3): revocation-during-connect race. The filter captures the user revocation
/// epoch before DB stamp validation (Context.Items); each hub re-reads it after tracker
/// registration + group joins and aborts (removing groups/tracker) when it changed meanwhile.
/// </summary>
public class HubRevocationEpochTests
{
    private static Mock<HubCallerContext> CreateCallerContext(
        int userId, UserRole role, string connectionId, IDictionary<object, object?> items)
    {
        var identity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, $"Usuario {userId}"),
            new Claim(ClaimTypes.Role, role.ToString())
        }, "TestAuth");

        var context = new Mock<HubCallerContext>();
        context.SetupGet(caller => caller.ConnectionId).Returns(connectionId);
        context.SetupGet(caller => caller.User).Returns(new ClaimsPrincipal(identity));
        context.SetupGet(caller => caller.Items).Returns(items);
        return context;
    }

    [Fact]
    public async Task ExchangeRateHub_OnConnectedAsync_RevokedDuringConnect_RemovesGroupsAbortsAndUnregisters()
    {
        var tracker = new UserRevocationTracker();
        const int userId = 42;
        var items = new Dictionary<object, object?>();
        var caller = CreateCallerContext(userId, UserRole.Cashier, "conn-er-42", items);
        var groups = new Mock<IGroupManager>();
        groups.Setup(manager => manager.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => tracker.BumpEpoch(userId)); // revocation lands between capture and post-join check
        groups.Setup(manager => manager.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var hub = new ExchangeRateHub(tracker)
        {
            Context = caller.Object,
            Groups = groups.Object,
            Clients = new Mock<IHubCallerClients>().Object
        };

        await hub.OnConnectedAsync();

        groups.Verify(manager => manager.AddToGroupAsync("conn-er-42", "user:42", It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.AddToGroupAsync("conn-er-42", ExchangeRateHub.NonDriverGroup, It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.RemoveFromGroupAsync("conn-er-42", "user:42", It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.RemoveFromGroupAsync("conn-er-42", ExchangeRateHub.NonDriverGroup, It.IsAny<CancellationToken>()), Times.Once);
        caller.Verify(c => c.Abort(), Times.Once);
        Assert.DoesNotContain("conn-er-42", ExchangeRateHub.DrainUserConnections(userId));
    }

    [Fact]
    public async Task AuthorizationHub_OnConnectedAsync_RevokedDuringConnect_RemovesGroupsAbortsAndUnregisters()
    {
        var tracker = new UserRevocationTracker();
        const int userId = 43;
        var items = new Dictionary<object, object?>();
        var caller = CreateCallerContext(userId, UserRole.Admin, "conn-az-43", items);
        var groups = new Mock<IGroupManager>();
        groups.Setup(manager => manager.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .Callback(() => tracker.BumpEpoch(userId));
        groups.Setup(manager => manager.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var coordinator = new Mock<IAuthorizationCoordinator>();
        var hub = new AuthorizationHub(coordinator.Object, revocationTracker: tracker)
        {
            Context = caller.Object,
            Groups = groups.Object,
            Clients = new Mock<IHubCallerClients>().Object
        };

        await hub.OnConnectedAsync();

        groups.Verify(manager => manager.AddToGroupAsync("conn-az-43", "user:43", It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.AddToGroupAsync("conn-az-43", AuthorizationHub.ElevatedGroup, It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.AddToGroupAsync("conn-az-43", AuthorizationHub.AdminGroup, It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.RemoveFromGroupAsync("conn-az-43", "user:43", It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.RemoveFromGroupAsync("conn-az-43", AuthorizationHub.ElevatedGroup, It.IsAny<CancellationToken>()), Times.Once);
        groups.Verify(manager => manager.RemoveFromGroupAsync("conn-az-43", AuthorizationHub.AdminGroup, It.IsAny<CancellationToken>()), Times.Once);
        caller.Verify(c => c.Abort(), Times.Once);
        Assert.DoesNotContain("conn-az-43", AuthorizationHub.DrainUserConnections(userId));
    }

    [Fact]
    public async Task ExchangeRateHub_OnConnectedAsync_WithoutRevocation_KeepsConnection()
    {
        var tracker = new UserRevocationTracker();
        const int userId = 44;
        var caller = CreateCallerContext(userId, UserRole.Cashier, "conn-er-44", new Dictionary<object, object?>());
        var groups = new Mock<IGroupManager>();
        groups.Setup(manager => manager.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var hub = new ExchangeRateHub(tracker)
        {
            Context = caller.Object,
            Groups = groups.Object,
            Clients = new Mock<IHubCallerClients>().Object
        };

        await hub.OnConnectedAsync();

        caller.Verify(c => c.Abort(), Times.Never);
        groups.Verify(manager => manager.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("conn-er-44", ExchangeRateHub.DrainUserConnections(userId));
    }

    [Fact]
    public async Task StampValidationHubFilter_OnConnectedAsync_StoresPreValidationEpochInItems()
    {
        var tracker = new UserRevocationTracker();
        tracker.BumpEpoch(7);
        tracker.BumpEpoch(7);
        var validator = new Mock<ISecurityStampValidator>();
        validator.Setup(v => v.ValidateStampAsync(7, "stamp-vigente", true, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var filter = new StampValidationHubFilter(validator.Object, tracker);
        var items = new Dictionary<object, object?>();
        var caller = CreateCallerContext(7, UserRole.Cashier, "conn-filter-7", items);
        caller.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "7"),
            new Claim("security_stamp", "stamp-vigente")
        }, "TestAuth")));
        var lifetime = new HubLifetimeContext(caller.Object, Mock.Of<IServiceProvider>(), new Mock<Hub>().Object);

        await filter.OnConnectedAsync(lifetime, _ => Task.CompletedTask);

        Assert.Equal(2L, Assert.IsType<long>(items[UserRevocationTracker.EpochItemKey]));
    }

    [Fact]
    public async Task SecurityStampValidator_RevocationMethods_BumpUserEpoch()
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        using var db = new SalesDbContext(options);
        db.Users.Add(new User
        {
            Id = 42,
            Cedula = "V-00000042",
            Username = "usuario42",
            Name = "Usuario 42",
            FullName = "Usuario 42",
            Role = UserRole.Cashier,
            IsActive = true,
            SecurityStamp = "stamp-inicial"
        });
        await db.SaveChangesAsync();
        var tracker = new UserRevocationTracker();
        var validator = new SecurityStampValidator(db, new MemoryCache(new MemoryCacheOptions()), revocationTracker: tracker);

        await validator.InvalidateUserSessionsAsync(42);
        Assert.Equal(1L, tracker.GetEpoch(42));

        await validator.RevokeUserStampAsync(42);
        Assert.Equal(2L, tracker.GetEpoch(42));
    }
}
