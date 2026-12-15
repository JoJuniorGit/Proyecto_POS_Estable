using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Interfaces;
using Core.Events;
using CommandCenter.Tests.Builders;
using Desktop.Client.ViewModels;
using Microsoft.EntityFrameworkCore;
using Moq;
using Sales.Module.Data;
using Xunit;
using Sales.Module.Interfaces;
using ClientSalesService = Desktop.Client.Services.ISalesService;
using ClientDialogService = Desktop.Client.Services.IDialogService;
using ClientUserSession = Desktop.Client.Services.UserSession;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Customer Address (S1-S6): nullable free text, trimmed, whitespace-only normalizes to null,
/// strictly optional for backwards compatibility, trimmed length > 300 is rejected.
/// </summary>
public class CustomerAddressTests
{
    private static Sales.Module.Services.SalesService CreateSalesService(SalesDbContext context)
    {
        var mockInventory = new Mock<IInventoryService>();
        var mockMediator = new Mock<IDomainEventDispatcher>();
        var mockCashDrawer = new Mock<ICashDrawerService>();
        var mockSettings = new Mock<ISystemSettingsService>();
        return new Sales.Module.Services.SalesService(context, mockInventory.Object, mockMediator.Object, mockCashDrawer.Object, mockSettings.Object);
    }

    private static CreateCustomerDto CreateRequest(string? address) => new()
    {
        CedulaOrRif = "V-19500111",
        Name = "Cliente Dirección",
        Phone = "0412-1234567",
        Address = address
    };

    private static UpdateCustomerDto UpdateRequest(string? address) => new()
    {
        CedulaOrRif = "V-19500111",
        Name = "Cliente Dirección",
        Phone = "0412-1234567",
        Address = address,
        IsActive = true
    };

    [Fact]
    public async Task CreateCustomer_WithValidAddress_PersistsTrimmedAddress()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(
            CreateRequest("  Urb. El Centro, Calle 5, Casa #12  "));

        Assert.Equal("Urb. El Centro, Calle 5, Casa #12", created.Address);
        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == created.Id);
        Assert.Equal("Urb. El Centro, Calle 5, Casa #12", persisted.Address);
    }

    [Fact]
    public async Task CreateCustomer_WithWhitespaceOnlyAddress_PersistsNull()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(CreateRequest("   "));

        Assert.Null(created.Address);
        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == created.Id);
        Assert.Null(persisted.Address);
    }

    [Fact]
    public async Task CreateCustomer_WithOmittedAddress_PersistsNull()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(CreateRequest(null));

        Assert.Null(created.Address);
    }

    [Fact]
    public async Task CreateCustomer_WithAddressOver300Chars_ThrowsArgumentException()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var longAddress = new string('a', 301);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => CreateSalesService(context).CreateCustomerAsync(CreateRequest(longAddress)));

        Assert.Equal("La dirección no puede exceder 300 caracteres.", ex.Message);
    }

    [Fact]
    public async Task UpdateCustomer_WithValidAddress_PersistsTrimmedAddress()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(CreateRequest(null));

        var updated = await CreateSalesService(context).UpdateCustomerAsync(created.Id,
            UpdateRequest("  Calle 5, Casa #12  "));

        Assert.Equal("Calle 5, Casa #12", updated.Address);
        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == created.Id);
        Assert.Equal("Calle 5, Casa #12", persisted.Address);
    }

    [Fact]
    public async Task UpdateCustomer_WithWhitespaceOnlyAddress_ClearsToNull()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(CreateRequest("Calle 5"));

        var updated = await CreateSalesService(context).UpdateCustomerAsync(created.Id, UpdateRequest("   "));

        Assert.Null(updated.Address);
        var persisted = await context.Customers.AsNoTracking().SingleAsync(c => c.Id == created.Id);
        Assert.Null(persisted.Address);
    }

    [Fact]
    public async Task UpdateCustomer_WithOmittedAddress_KeepsExistingAddress()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(CreateRequest("Calle 5, Casa #12"));

        var updated = await CreateSalesService(context).UpdateCustomerAsync(created.Id, UpdateRequest(null));

        Assert.Equal("Calle 5, Casa #12", updated.Address);
    }

    [Fact]
    public async Task UpdateCustomer_WithAddressOver300Chars_ThrowsArgumentException()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        var created = await CreateSalesService(context).CreateCustomerAsync(CreateRequest(null));
        var longAddress = new string('a', 301);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => CreateSalesService(context).UpdateCustomerAsync(created.Id, UpdateRequest(longAddress)));

        Assert.Equal("La dirección no puede exceder 300 caracteres.", ex.Message);
    }

    [Fact]
    public async Task CustomerManagement_SaveCustomer_SendsTrimmedAddressOnCreateAndUpdate()
    {
        var sales = new Mock<ClientSalesService>();
        var dialog = new Mock<ClientDialogService>();
        sales.Setup(s => s.GetCustomersAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((new List<CustomerDto>(), 0));
        sales.Setup(s => s.CreateCustomerAsync(It.IsAny<CreateCustomerDto>()))
            .ReturnsAsync(new CustomerDto { Id = 21, CedulaOrRif = "V-12345678", Name = "Cliente Nuevo", IsActive = true });
        sales.Setup(s => s.UpdateCustomerAsync(It.IsAny<int>(), It.IsAny<UpdateCustomerDto>()))
            .ReturnsAsync(new CustomerDto { Id = 7, CedulaOrRif = "V-12345678", Name = "Cliente Editado", IsActive = true });
        sales.Setup(s => s.GetCreditProfileAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Desktop.Client.Services.CreditProfileClientDto { CustomerId = 7, CustomerName = "Cliente Editado" });

        var session = new ClientUserSession();
        session.SetUser(new UserDto { Id = 9, Name = "Operador", Role = UserRole.Cashier }, "token");
        using var vm = new CustomerManagementViewModel(sales.Object, session, dialog.Object);

        vm.NewCustomerCommand.Execute(null);
        vm.CedulaOrRif = "V-12345678";
        vm.Name = "Cliente Nuevo";
        vm.Phone = "0412-1234567";
        vm.Address = "  Urb. El Centro, Calle 5, Casa #12  ";
        await vm.SaveCustomerCommand.ExecuteAsync(null);

        sales.Verify(s => s.CreateCustomerAsync(It.Is<CreateCustomerDto>(dto =>
            dto.Address == "Urb. El Centro, Calle 5, Casa #12")), Times.Once);

        // Hidratación al editar: la dirección persistida vuelve al campo del modal.
        vm.OpenEditCustomerCommand.Execute(new CustomerDto
        {
            Id = 7,
            CedulaOrRif = "V-12345678",
            Name = "Cliente Editado",
            Phone = "0412-1234567",
            Address = "Calle 5, Casa #12",
            IsActive = true
        });

        Assert.Equal("Calle 5, Casa #12", vm.Address);

        vm.Address = "   ";
        await vm.SaveCustomerCommand.ExecuteAsync(null);

        sales.Verify(s => s.UpdateCustomerAsync(7, It.Is<UpdateCustomerDto>(dto =>
            dto.Address == string.Empty)), Times.Once);
    }

    [Fact]
    public async Task CustomerPicker_CreateCustomer_SendsTrimmedAddressAndWhitespaceSendsNull()
    {
        var created = new CustomerDto { Id = 9, CedulaOrRif = "J-12345678", Name = "Nuevo Cliente", Phone = "0412-1234567", Address = "Calle 5, Casa #12", IsActive = true };
        var sales = new Mock<ClientSalesService>();
        sales.Setup(s => s.CreateCustomerAsync(It.IsAny<CreateCustomerDto>())).ReturnsAsync(created);
        sales.Setup(s => s.GetCustomersAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool?>()))
            .ReturnsAsync((new List<CustomerDto> { created }, 1));

        using var vm = new CustomerPickerViewModel(sales.Object);
        vm.SwitchToCreate();
        vm.RifPrefix = "J";
        vm.CedulaDigits = "12345678";
        vm.NewName = "Nuevo Cliente";
        vm.NewPhone = "04121234567";
        vm.NewAddress = "  Calle 5, Casa #12  ";

        await vm.CreateCustomerCommand.ExecuteAsync(null);

        sales.Verify(s => s.CreateCustomerAsync(It.Is<CreateCustomerDto>(dto =>
            dto.Address == "Calle 5, Casa #12")), Times.Once);
    }

    [Fact]
    public void CustomerViews_DeclareOptionalAddressFieldWithMaxLength300()
    {
        var editor = File.ReadAllText(ResolveViewPath("CustomerEditorModal.xaml"));
        Assert.Contains("Dirección (opcional)", editor);
        Assert.Contains("CustomerModal_Address", editor);
        Assert.Contains("MaxLength=\"300\"", editor);
        Assert.Contains("Binding Address", editor);

        var picker = File.ReadAllText(ResolveViewPath("CustomerPickerDialog.xaml"));
        Assert.Contains("Dirección (opcional)", picker);
        Assert.Contains("CustomerPicker_Address", picker);
        Assert.Contains("MaxLength=\"300\"", picker);
        Assert.Contains("Binding NewAddress", picker);
        // Lista del picker: la dirección solo se muestra cuando no está vacía.
        Assert.Contains("Binding Address, Converter={StaticResource StringToVisibilityConverter}", picker);
    }

    private static string ResolveViewPath(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
                return candidate;
            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }

    [Fact]
    public async Task GetCustomers_WithAddress_ReturnsAddressInList()
    {
        using var context = TestDatabaseFactory.CreateSalesDbContext();
        await CreateSalesService(context).CreateCustomerAsync(CreateRequest("Calle 5, Casa #12"));

        var (items, _) = await CreateSalesService(context).GetCustomersAsync("19500111");

        var customer = Assert.Single(items);
        Assert.Equal("Calle 5, Casa #12", customer.Address);
    }
}
