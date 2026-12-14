using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Core.Events;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Sales.Module.Interfaces;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// LOTE 22B (S1): la edición de contacto de clientes no administra el estado activo salvo para
/// Admin/Manager, y el servicio solo aplica <c>IsActive</c> cuando el DTO lo trae explícito.
/// </summary>
public class Lote22BCustomerRbacTests
{
    private static SalesController CreateController(UserRole role, Mock<ISalesService> sales)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(u => u.UserId).Returns("7");
        currentUser.SetupGet(u => u.UserRole).Returns(role);

        var httpContext = new DefaultHttpContext();
        httpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "7"),
            new Claim(ClaimTypes.Role, role.ToString())
        }, "Test"));

        return new SalesController(sales.Object, currentUser.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static CustomerDto Customer(bool isActive = true) => new()
    {
        Id = 4,
        CedulaOrRif = "V-12345678",
        Name = "Ana Pérez",
        Phone = "0412-1234567",
        IsActive = isActive
    };

    [Fact]
    public async Task Cashier_ExplicitIsActiveFalse_IsDroppedBeforeService()
    {
        var sales = new Mock<ISalesService>();
        UpdateCustomerDto? captured = null;
        sales.Setup(s => s.UpdateCustomerAsync(4, It.IsAny<UpdateCustomerDto>(), It.IsAny<CancellationToken>()))
            .Callback<int, UpdateCustomerDto, CancellationToken>((_, dto, _) => captured = dto)
            .ReturnsAsync(Customer());
        var controller = CreateController(UserRole.Cashier, sales);

        var result = await controller.UpdateCustomerAsync(4, new UpdateCustomerDto
        {
            CedulaOrRif = "V-12345678",
            Name = "Ana Pérez",
            IsActive = false
        });

        Assert.IsType<OkObjectResult>(result.Result);
        Assert.NotNull(captured);
        Assert.Null(captured!.IsActive);
    }

    [Fact]
    public async Task Cashier_OmittedIsActive_StaysOmittedBeforeService()
    {
        var sales = new Mock<ISalesService>();
        UpdateCustomerDto? captured = null;
        sales.Setup(s => s.UpdateCustomerAsync(4, It.IsAny<UpdateCustomerDto>(), It.IsAny<CancellationToken>()))
            .Callback<int, UpdateCustomerDto, CancellationToken>((_, dto, _) => captured = dto)
            .ReturnsAsync(Customer());
        var controller = CreateController(UserRole.Cashier, sales);

        await controller.UpdateCustomerAsync(4, new UpdateCustomerDto
        {
            CedulaOrRif = "V-12345678",
            Name = "Ana Pérez"
        });

        Assert.NotNull(captured);
        Assert.Null(captured!.IsActive);
    }

    [Fact]
    public async Task Admin_CanDeactivateThroughContactUpdate()
    {
        var sales = new Mock<ISalesService>();
        UpdateCustomerDto? captured = null;
        sales.Setup(s => s.UpdateCustomerAsync(4, It.IsAny<UpdateCustomerDto>(), It.IsAny<CancellationToken>()))
            .Callback<int, UpdateCustomerDto, CancellationToken>((_, dto, _) => captured = dto)
            .ReturnsAsync(Customer(isActive: false));
        var controller = CreateController(UserRole.Admin, sales);

        var result = await controller.UpdateCustomerAsync(4, new UpdateCustomerDto
        {
            CedulaOrRif = "V-12345678",
            Name = "Ana Pérez",
            IsActive = false
        });

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.NotNull(captured);
        Assert.False(captured!.IsActive ?? true);
        Assert.False(Assert.IsType<CustomerDto>(ok.Value).IsActive);
    }

    [Fact]
    public async Task Manager_CanReactivateThroughContactUpdate()
    {
        var sales = new Mock<ISalesService>();
        UpdateCustomerDto? captured = null;
        sales.Setup(s => s.UpdateCustomerAsync(4, It.IsAny<UpdateCustomerDto>(), It.IsAny<CancellationToken>()))
            .Callback<int, UpdateCustomerDto, CancellationToken>((_, dto, _) => captured = dto)
            .ReturnsAsync(Customer(isActive: true));
        var controller = CreateController(UserRole.Manager, sales);

        await controller.UpdateCustomerAsync(4, new UpdateCustomerDto
        {
            CedulaOrRif = "V-12345678",
            Name = "Ana Pérez",
            IsActive = true
        });

        Assert.NotNull(captured);
        Assert.True(captured!.IsActive ?? false);
    }

    [Fact]
    public async Task Service_OmittedIsActive_LeavesBlockedCustomerBlocked()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = new Customer
        {
            CedulaOrRif = "V-22000111",
            Name = "Cliente Bloqueado",
            IsActive = false
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        await CreateSalesService(context).UpdateCustomerAsync(customer.Id, new UpdateCustomerDto
        {
            CedulaOrRif = "V-22000111",
            Name = "Cliente Bloqueado Editado"
        });

        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == customer.Id);
        Assert.False(persisted.IsActive);
        Assert.Equal("Cliente Bloqueado Editado", persisted.Name);
    }

    [Fact]
    public async Task Service_ExplicitIsActive_AppliesTheNewState()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var customer = new Customer
        {
            CedulaOrRif = "V-22000222",
            Name = "Cliente Activo",
            IsActive = true
        };
        context.Customers.Add(customer);
        await context.SaveChangesAsync();

        await CreateSalesService(context).UpdateCustomerAsync(customer.Id, new UpdateCustomerDto
        {
            CedulaOrRif = "V-22000222",
            Name = "Cliente Activo",
            IsActive = false
        });

        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == customer.Id);
        Assert.False(persisted.IsActive);
    }

    private static SalesService CreateSalesService(SalesDbContext context)
    {
        var inventory = new Mock<IInventoryService>();
        var mediator = new Mock<IDomainEventDispatcher>();
        var cashDrawer = new Mock<ICashDrawerService>();
        var settings = new Mock<ISystemSettingsService>();
        return new SalesService(context, inventory.Object, mediator.Object, cashDrawer.Object, settings.Object);
    }
}
