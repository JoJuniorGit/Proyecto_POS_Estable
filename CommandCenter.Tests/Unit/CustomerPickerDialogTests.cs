using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Core.DTOs;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Selección/cambio de cliente en caja: resumen del pie, acceso rápido a registrar
/// cuando la búsqueda no arroja coincidencias y validaciones inline de Nuevo Cliente.
/// </summary>
public sealed class CustomerPickerDialogTests
{
    [Fact]
    public async Task Search_WithResults_ReportsTheCountAndSelectionInTheFooterSummary()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(service => service.GetCustomersAsync(
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool?>()))
            .ReturnsAsync((new List<CustomerDto>
            {
                Customer(1, "V-11111111", "Ana Perez", "0412-1111111"),
                Customer(2, "V-22222222", "Luis Gomez", "0414-2222222"),
                Customer(3, "V-00000000", "CLIENTE GENERAL", string.Empty)
            }, 3));

        using var vm = new CustomerPickerViewModel(sales.Object);
        await vm.SearchAsync("cliente");

        Assert.Equal("3 clientes encontrados · Doble clic o Enter para confirmar", vm.FooterSummary);
        Assert.False(vm.CanConfirm);
        Assert.Equal("Confirmar Cliente", vm.PrimaryActionLabel);
        Assert.False(vm.CanExecutePrimaryAction);

        vm.SelectedCustomer = vm.Customers[1];

        Assert.True(vm.CanConfirm);
        Assert.True(vm.CanExecutePrimaryAction);
        Assert.Contains("Luis Gomez", vm.FooterSummary);
    }

    [Fact]
    public async Task Search_WithoutResults_OffersQuickCreateAndPrefillsTheDocument()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(service => service.GetCustomersAsync(
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool?>()))
            .ReturnsAsync((new List<CustomerDto>(), 0));

        using var vm = new CustomerPickerViewModel(sales.Object);
        vm.SearchQuery = "12345678";
        await vm.SearchAsync("12345678");

        Assert.True(vm.ShowQuickCreate);
        Assert.False(vm.CanConfirm);
        Assert.Contains("12345678", vm.QuickCreateLabel);

        vm.StartCreateFromSearchCommand.Execute(null);

        Assert.True(vm.IsCreateTab);
        Assert.Equal("V", vm.RifPrefix);
        Assert.Equal("12345678", vm.CedulaDigits);
        Assert.Equal("V-12345678", vm.NewCedula);
        Assert.Equal(string.Empty, vm.NewName);
        Assert.Equal("Guardar y Seleccionar", vm.PrimaryActionLabel);
    }

    [Fact]
    public void QuickCreate_WithLetters_PrefillsTheNameAndKeepsTheDocumentEmpty()
    {
        using var vm = new CustomerPickerViewModel(new Mock<ISalesService>().Object);
        vm.SearchQuery = "Ana Torres";

        vm.StartCreateFromSearchCommand.Execute(null);

        Assert.True(vm.IsCreateTab);
        Assert.Equal("Ana Torres", vm.NewName);
        Assert.Equal(string.Empty, vm.CedulaDigits);
        Assert.Equal(string.Empty, vm.NewCedula);
    }

    [Fact]
    public void QuickCreate_WithPrefixedDocument_PreservesThePrefix()
    {
        using var vm = new CustomerPickerViewModel(new Mock<ISalesService>().Object);
        vm.SearchQuery = "J-12345678";

        vm.StartCreateFromSearchCommand.Execute(null);

        Assert.Equal("J", vm.RifPrefix);
        Assert.Equal("12345678", vm.CedulaDigits);
        Assert.Equal("J-12345678", vm.NewCedula);
        Assert.Equal(string.Empty, vm.NewName);
    }

    [Fact]
    public async Task Create_WithoutDocument_ReportsInlineErrorsAndKeepsTheDraft()
    {
        var sales = new Mock<ISalesService>();
        using var vm = new CustomerPickerViewModel(sales.Object);
        vm.SwitchToCreate();
        vm.NewName = "Borrador sin cédula";

        await vm.CreateCustomerCommand.ExecuteAsync(null);

        Assert.True(vm.IsCreateTab);
        Assert.Equal("La Cédula o RIF es obligatoria.", vm.CedulaError);
        Assert.Null(vm.NameError);
        Assert.Null(vm.PhoneError);
        Assert.Equal("Borrador sin cédula", vm.NewName);
        sales.Verify(service => service.CreateCustomerAsync(It.IsAny<CreateCustomerDto>()), Times.Never);
    }

    [Fact]
    public async Task Create_WithInvalidPhone_ReportsInlinePhoneErrorAndClearsItWhenFixed()
    {
        using var vm = new CustomerPickerViewModel(new Mock<ISalesService>().Object);
        vm.SwitchToCreate();
        vm.CedulaDigits = "12345678";
        vm.NewName = "Cliente Prueba";
        vm.NewPhone = "0999";

        await vm.CreateCustomerCommand.ExecuteAsync(null);

        Assert.Equal("El teléfono debe tener 11 dígitos y una operadora válida (ej. 0412-1234567).", vm.PhoneError);

        vm.NewPhone = "04121234567";

        Assert.Equal("0412-1234567", vm.NewPhone);
        Assert.Null(vm.PhoneError);
        Assert.True(vm.IsNewPhoneValid);
    }

    [Fact]
    public async Task Create_OnSuccess_SelectsTheCreatedCustomerAndReturnsToSearch()
    {
        var created = Customer(9, "J-12345678", "Nuevo Cliente", "0412-1234567");
        var sales = new Mock<ISalesService>();
        sales.Setup(service => service.CreateCustomerAsync(It.IsAny<CreateCustomerDto>()))
            .ReturnsAsync(created);
        sales.Setup(service => service.GetCustomersAsync(
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool?>()))
            .ReturnsAsync((new List<CustomerDto>
            {
                Customer(9, "J-12345678", "Nuevo Cliente", "0412-1234567")
            }, 1));

        using var vm = new CustomerPickerViewModel(sales.Object);
        vm.SwitchToCreate();
        vm.RifPrefix = "J";
        vm.CedulaDigits = "12345678";
        vm.NewName = "Nuevo Cliente";
        vm.NewPhone = "04121234567";

        await vm.CreateCustomerCommand.ExecuteAsync(null);

        Assert.True(vm.IsSearchTab);
        Assert.NotNull(vm.SelectedCustomer);
        Assert.Equal(9, vm.SelectedCustomer!.Id);
        Assert.Null(vm.CedulaError);
        Assert.Null(vm.NameError);
        Assert.Null(vm.PhoneError);
        sales.Verify(service => service.CreateCustomerAsync(It.Is<CreateCustomerDto>(dto =>
            dto.CedulaOrRif == "J-12345678" &&
            dto.Name == "Nuevo Cliente" &&
            dto.Phone == "0412-1234567")), Times.Once);
    }

    [Fact]
    public void ClearSearch_ResetsTheQueryAndHidesTheQuickCreateEntry()
    {
        using var vm = new CustomerPickerViewModel(new Mock<ISalesService>().Object);
        vm.SearchQuery = "0414";

        Assert.True(vm.HasSearchQuery);

        vm.ClearSearchCommand.Execute(null);

        Assert.Equal(string.Empty, vm.SearchQuery);
        Assert.False(vm.HasSearchQuery);
    }

    [Fact]
    public void View_DeclaresTheThreeBandEnterpriseStructureAndCanonicalCopy()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.Contains("Text=\"Busca un cliente existente o registra uno nuevo para asignar a la operación.\"", source);
        Assert.DoesNotContain("con entradas controladas", source);
        Assert.Contains("Text=\"No se encontró ningún cliente\"", source);
        Assert.Contains("Sin teléfono registrado", source);
        Assert.Contains("Text=\"Actual\"", source);
        Assert.Contains("Content=\"Cancelar\"", source);
        Assert.Contains("Property=\"MinWidth\" Value=\"112\"", source);
        Assert.Contains("Property=\"MinWidth\" Value=\"175\"", source);
        Assert.Contains("Property=\"Height\" Value=\"42\"", source);
        Assert.Contains("Property=\"MinHeight\" Value=\"62\"", source);
        Assert.Contains("Property=\"FocusVisualStyle\" Value=\"{x:Null}\"", source);
        Assert.Contains("FooterSummary", source);
        Assert.Contains("PrimaryActionLabel", source);
        Assert.Contains("CanExecutePrimaryAction", source);
        Assert.Contains("ShowQuickCreate", source);
        Assert.Contains("InitialsConverter", source);
        Assert.Contains("AreEqualMultiValueConverter", source);
        Assert.Contains("SettingsThinScrollBarStyle", source);
        Assert.Contains("#6D28D9", source);
        Assert.Contains("#94A3B8", source);
        Assert.Contains("#F5F3FF", source);
        Assert.Contains("#EDE9FE", source);
        Assert.DoesNotContain("materialDesign:HintAssist.Hint=\"Buscar", source);
    }

    private static CustomerDto Customer(int id, string cedula, string name, string phone) => new()
    {
        Id = id,
        CedulaOrRif = cedula,
        Name = name,
        Phone = phone,
        IsActive = true
    };

    private static string ResolveViewPath()
    {
        var current = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "CustomerPickerDialog.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/CustomerPickerDialog.xaml.");
    }
}
