using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Editar Cliente (WPF): guarda el contacto con el payload normalizado que acepta el backend y,
/// ante un 400 ValidationProblemDetails, muestra el error de campo real en vez del title genérico.
/// </summary>
public class CustomerContactEditViewModelTests
{
    private static CustomerManagementViewModel CreateViewModel(
        ISalesService sales,
        UserRole role = UserRole.Admin)
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 9, Name = "Operador", Role = role }, "token");
        return new CustomerManagementViewModel(sales, session, new Mock<IDialogService>().Object);
    }

    private static CustomerDto Customer() => new()
    {
        Id = 7,
        CedulaOrRif = "V-12345678",
        Name = "Cliente Original",
        Phone = "0412-1234567",
        Address = null,
        IsActive = true,
        CreditLimitUSD = 500m
    };

    private static CreditProfileClientDto Profile() => new()
    {
        CustomerId = 7,
        CustomerName = "Cliente Original",
        IsActive = true,
        IsCreditEnabled = true,
        Status = CreditStatus.Active,
        CreditLimitUSD = 500m,
        CurrentDebtUSD = 0m,
        AvailableCreditUSD = 500m,
        UtilizationPercent = 0m,
        PaymentTermDays = 45,
        CreditGraceDays = 5
    };

    [Fact]
    public async Task SaveCustomer_EditModal_SendsNormalizedPayloadAndNeverTouchesCreditProfile()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(instance => instance.GetCreditProfileAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Profile());
        sales.Setup(instance => instance.GetCustomersAsync(
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), false, It.IsAny<bool?>()))
            .ReturnsAsync((new List<CustomerDto>(), 0));
        sales.Setup(instance => instance.UpdateCustomerAsync(7, It.IsAny<UpdateCustomerDto>()))
            .ReturnsAsync(new CustomerDto
            {
                Id = 7,
                CedulaOrRif = "J-53165465",
                Name = "Comercial Los Andes, C.A. & Hnos - 50 chars!!!!!!!",
                Phone = "0426-8888888",
                IsActive = false
            });

        using var vm = CreateViewModel(sales.Object);
        vm.OpenEditCustomerCommand.Execute(Customer());
        await (vm.PendingCreditProfile ?? Task.CompletedTask);

        var name50 = ("Comercial Los Andes, C.A. & Hnos - " + new string('X', 50)).Substring(0, 50);
        vm.CedulaOrRif = "J-53165465";
        vm.Name = name50;
        vm.Phone = "0426-8888888";
        vm.Address = "   ";
        vm.IsActive = false;

        await vm.SaveCustomerCommand.ExecuteAsync(null);

        sales.Verify(instance => instance.UpdateCustomerAsync(
            7,
            It.Is<UpdateCustomerDto>(request =>
                request.CedulaOrRif == "J-53165465"
                && request.Name == name50
                && request.Phone == "0426-8888888"
                && request.Address == null
                && request.IsActive == false
                && request.CreditLimitUSD == 500m)),
            Times.Once);
        sales.Verify(instance => instance.UpdateCreditProfileAsync(
            It.IsAny<int>(), It.IsAny<CreditProfileUpdateClientDto>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(vm.CustomerModalError);
        Assert.False(vm.IsCustomerModalOpen);
    }

    [Fact]
    public async Task SaveCustomer_WhenApiReturnsValidationProblemDetails_ShowsPhoneFieldErrorNotGenericTitle()
    {
        const string fieldError = "Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567.";
        const string body = "{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.1\",\"title\":\"One or more validation errors occurred.\",\"status\":400,\"errors\":{\"Phone\":[\"Formato de teléfono inválido. Use 11 dígitos, por ejemplo 0412-1234567.\"]}}";
        string? capturedBody = null;
        var handler = new RouteHandler(request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                capturedBody = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://localhost:5001/") };
        using var vm = CreateViewModel(new SalesService(httpClient));

        vm.OpenEditCustomerCommand.Execute(Customer());
        await (vm.PendingCreditProfile ?? Task.CompletedTask);

        var name50 = ("Comercial Los Andes, C.A. & Hnos - " + new string('X', 50)).Substring(0, 50);
        vm.CedulaOrRif = "J-53165465";
        vm.Name = name50;
        vm.Phone = "0426-8888888";
        vm.Address = "   ";

        await vm.SaveCustomerCommand.ExecuteAsync(null);

        Assert.True(vm.IsCustomerModalOpen);
        Assert.NotNull(vm.CustomerModalError);
        Assert.Contains(fieldError, vm.CustomerModalError);
        Assert.DoesNotContain("One or more validation errors occurred.", vm.CustomerModalError);

        Assert.NotNull(capturedBody);
        using var requestDoc = JsonDocument.Parse(capturedBody!);
        var requestRoot = requestDoc.RootElement;
        Assert.Equal("J-53165465", requestRoot.GetProperty("cedulaOrRif").GetString());
        Assert.Equal(name50, requestRoot.GetProperty("name").GetString());
        Assert.Equal("0426-8888888", requestRoot.GetProperty("phone").GetString());
        Assert.Equal(JsonValueKind.Null, requestRoot.GetProperty("address").ValueKind);
    }

    [Fact]
    public void EditValidators_MatchBackendFormatsForRifPhoneAndName()
    {
        using var vm = CreateViewModel(new Mock<ISalesService>().Object);

        foreach (var rif in new[] { "J-53165465", "J-12345678-9", "G-1234567", "P-1234567", "V-12345678", "E-1234567" })
        {
            vm.CedulaOrRif = rif;
            Assert.True(vm.IsCedulaValid, $"El RIF {rif} debe ser válido.");
        }

        foreach (var phone in new[] { "0426-8888888", "0212-1234567" })
        {
            vm.Phone = phone;
            Assert.True(vm.IsPhoneValid, $"El teléfono {phone} debe ser válido.");
        }
    }

    private sealed class RouteHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
