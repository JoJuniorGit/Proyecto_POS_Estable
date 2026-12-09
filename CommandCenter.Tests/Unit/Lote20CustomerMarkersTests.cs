using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 20: el marcador genérico es exacto. "Comercial General C.A." (IsDefault=false,
/// J-12345678) es un cliente registrado; "Cliente General", "Consumidor Final" y V-00000000
/// siguen siendo el cliente genérico en checkout y anticipos.
/// </summary>
public class Lote20CustomerMarkersTests
{
    [Theory]
    [InlineData(false, "J-12345678", "Comercial General C.A.", false)]
    [InlineData(false, "J-12345678", "Comercial Generál C.A.", false)]
    [InlineData(false, "J-99999999", "Cliente General", true)]
    [InlineData(false, "J-99999999", "Cliente Generál", true)]
    [InlineData(false, "V-00000000", "Juan Perez", true)]
    [InlineData(true, "J-12345678", "Comercial General C.A.", true)]
    [InlineData(false, "J-12345678", "Consumidor Final", true)]
    [InlineData(false, "J-12345678", "Consumidór Final", true)]
    [InlineData(false, null, null, false)]
    public void DefaultCustomerMarkers_ClassifiesOnlyExactGenericMarkers(
        bool isDefault,
        string? documentId,
        string? fullName,
        bool expected)
    {
        Assert.Equal(expected, DefaultCustomerMarkers.IsDefaultCustomer(isDefault, documentId, fullName));
    }

    [Theory]
    [InlineData(15, "J-12345678", "Comercial General C.A.", false)]
    [InlineData(2, "J-99999999", "Cliente General", true)]
    [InlineData(3, "V-00000000", "Juan Perez", true)]
    [InlineData(4, "V-12345678", "Consumidor Final", true)]
    public async Task CheckoutViewModel_UsesExactGenericMarkers(
        int customerId,
        string documentId,
        string customerName,
        bool expected)
    {
        var sale = new SaleDto
        {
            Id = 1,
            TotalUSD = 10m,
            CustomerId = customerId,
            CustomerName = customerName,
            CustomerCedula = documentId
        };

        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                It.IsAny<int>(),
                It.IsAny<decimal>(),
                It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto { TotalUSD = 10m, TotalBsS = 7000m });

        var vm = new CheckoutViewModel(
            sale: sale,
            salesService: sales.Object,
            currentExchangeRate: 700m);
        WeakReferenceMessenger.Default.UnregisterAll(vm);
        var pendingPreview = vm.PendingPreview;
        if (pendingPreview != null)
        {
            await pendingPreview;
        }

        Assert.Equal(expected, vm.IsDefaultCustomer);
    }

    [Fact]
    public async Task RegisterCustomerAdvanceViewModel_FiltersOnlyExactGenericCustomers()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCustomersAsync(
                It.IsAny<string?>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<bool>(),
                It.IsAny<bool?>()))
            .ReturnsAsync((
                new[]
                {
                    new CustomerDto
                    {
                        Id = 15,
                        Name = "Comercial General C.A.",
                        CedulaOrRif = "J-12345678",
                        IsDefault = false,
                        IsActive = true
                    },
                    new CustomerDto
                    {
                        Id = 2,
                        Name = "Cliente General",
                        CedulaOrRif = "J-99999999",
                        IsDefault = false,
                        IsActive = true
                    },
                    new CustomerDto
                    {
                        Id = 3,
                        Name = "Juan Perez",
                        CedulaOrRif = "V-00000000",
                        IsDefault = false,
                        IsActive = true
                    }
                },
                3));

        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(new[]
        {
            new PaymentMethodDto { Id = 1, Name = "Efectivo USD", Currency = "USD", IsActive = true, IsCash = true }
        });

        using var vm = new RegisterCustomerAdvanceViewModel(
            sales.Object,
            payments.Object,
            new Mock<ICustomerCreditClientService>().Object,
            new Mock<IDialogService>().Object);

        await vm.InitializeAsync();
        vm.CustomerSearchText = "General";
        await vm.SearchCustomersCommand.ExecuteAsync(null);

        var eligible = Assert.Single(vm.Customers);
        Assert.Equal(15, eligible.Id);
        Assert.Equal("Comercial General C.A.", eligible.Name);
    }
}
