using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Controllers;
using Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Sales.Module.DTOs;
using Sales.Module.Interfaces;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// El formulario web de cierre solo debe ofrecer los métodos con movimiento en el turno actual
/// (mismo criterio que WPF: esperado distinto de cero). La respuesta publica únicamente
/// identidad y moneda, nunca montos esperados, para preservar el cierre ciego previo.
/// </summary>
public class ShiftsControllerPaymentMethodsTests
{
    private static ExpectedTotalDto Total(
        int id,
        string name,
        string currency,
        decimal expectedBsS,
        decimal? expectedUsd = null) => new()
    {
        PaymentMethodId = id,
        PaymentMethodName = name,
        PaymentMethodCurrency = currency,
        ExpectedAmountBsS = expectedBsS,
        ExpectedAmountUsd = expectedUsd
    };

    private static ShiftsController CreateController(IDailyClosureService service, string role)
    {
        return new ShiftsController(service, Mock.Of<ICurrentUserService>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, "2"),
                        new Claim(ClaimTypes.Role, role)
                    }, "TestAuth"))
                }
            }
        };
    }

    [Fact]
    public async Task GetCurrentPaymentMethodsAsync_OnlyMethodsWithMovement_ReturnsIdentityAndCurrency()
    {
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.GetExpectedTotalsByPaymentMethodAsync(
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExpectedTotalDto>
            {
                Total(1, "Efectivo Bs.S", "Bs.S", 500m),
                Total(2, "Tarjeta (Punto de Venta)", "Bs.S", 0m),
                Total(3, "Efectivo USD", "USD", 0m, 3m)
            });

        var controller = CreateController(service.Object, "Cashier");

        var result = await controller.GetCurrentPaymentMethodsAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        var methods = Assert.IsAssignableFrom<IReadOnlyList<ShiftPaymentMethodDto>>(ok.Value);
        Assert.Equal(new[] { 1, 3 }, methods.Select(m => m.Id));
        Assert.Equal("Efectivo Bs.S", methods[0].Name);
        Assert.Equal("Bs.S", methods[0].Currency);
        Assert.Equal("USD", methods[1].Currency);

        // Contrato de seguridad: el formulario previo nunca recibe montos esperados.
        var properties = typeof(ShiftPaymentMethodDto)
            .GetProperties()
            .Select(p => p.Name)
            .OrderBy(name => name)
            .ToArray();
        Assert.Equal(new[] { "Currency", "Id", "Name" }, properties);
    }

    [Fact]
    public async Task GetCurrentPaymentMethodsAsync_ForwardsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        var service = new Mock<IDailyClosureService>();
        service.Setup(s => s.GetExpectedTotalsByPaymentMethodAsync(It.IsAny<DateTime>(), cts.Token))
            .ReturnsAsync(new List<ExpectedTotalDto>());

        var controller = CreateController(service.Object, "Admin");

        var result = await controller.GetCurrentPaymentMethodsAsync(cts.Token);

        Assert.IsType<OkObjectResult>(result);
        service.Verify(s => s.GetExpectedTotalsByPaymentMethodAsync(It.IsAny<DateTime>(), cts.Token), Times.Once);
    }
}
