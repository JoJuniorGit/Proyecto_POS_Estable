using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contract for the Enterprise accordion that replaces the legacy credit profile
/// separator and default expander chrome in the customer editor.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
[Trait("Lane", "WpfUi")]
public sealed class CustomerEditorModalUiTests
{
    [Fact]
    public void CreditProfile_UsesAnExpandedEnterpriseAccordion()
    {
        var source = File.ReadAllText(ResolveViewPath());

        Assert.DoesNotContain("<Separator", source, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"Customers_CreditProfilePanel\"", source, StringComparison.Ordinal);
        Assert.Contains("IsExpanded=\"True\"", source, StringComparison.Ordinal);
        Assert.Contains("Style=\"{StaticResource CustomerCreditExpanderStyle}\"", source, StringComparison.Ordinal);
        Assert.Contains("<TextBlock Text=\"Perfil Crediticio\" FontSize=\"13\" FontWeight=\"SemiBold\" Foreground=\"#334155\"/>", source, StringComparison.Ordinal);

        var styleStart = source.IndexOf("x:Key=\"CustomerCreditExpanderStyle\"", StringComparison.Ordinal);
        Assert.True(styleStart >= 0, "Falta el estilo local del acordeón.");
        var styleEnd = source.IndexOf("</Style>", styleStart, StringComparison.Ordinal);
        Assert.True(styleEnd > styleStart);
        var style = source[styleStart..styleEnd];

        Assert.Contains("<Setter Property=\"Background\" Value=\"#F8FAFC\"/>", style, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"BorderBrush\" Value=\"#E2E8F0\"/>", style, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"BorderThickness\" Value=\"1\"/>", style, StringComparison.Ordinal);
        Assert.Contains("CornerRadius=\"10\"", style, StringComparison.Ordinal);
        Assert.Contains("Value=\"#F1F5F9\"", style, StringComparison.Ordinal);
        Assert.Contains("Padding=\"14,10\"", style, StringComparison.Ordinal);
        Assert.Contains("FocusVisualStyle=\"{x:Null}\"", style, StringComparison.Ordinal);

        var expanderStart = source.IndexOf("<Expander", StringComparison.Ordinal);
        var expanderEnd = source.IndexOf("</Expander>", expanderStart, StringComparison.Ordinal);
        Assert.True(expanderStart >= 0 && expanderEnd > expanderStart);
        var expander = source[expanderStart..expanderEnd];

        Assert.Contains("Customers_CreditLimit", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_PaymentTermDays", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_CreditGraceDays", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_CreditNotes", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_CreditDebt", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_CreditAvailable", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_CreditUtilization", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_SaveCreditProfile", expander, StringComparison.Ordinal);
        Assert.Contains("Customers_ToggleCreditBlock", expander, StringComparison.Ordinal);
        Assert.Contains("CanEditCreditProfile", expander, StringComparison.Ordinal);
        Assert.Contains("CanViewCreditProfile", expander, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomerModalSubtitle_EditMode_UsesFormalCopy_AndCreateModeKeepsItsOwn()
    {
        using var vm = new CustomerManagementViewModel(
            new Mock<ISalesService>().Object,
            new UserSession(),
            new Mock<IDialogService>().Object);

        vm.OpenNewCustomerCommand.Execute(null);
        Assert.Equal("Registra los datos fiscales y de contacto", vm.CustomerModalSubtitle);

        vm.OpenEditCustomerCommand.Execute(new CustomerDto
        {
            Id = 1,
            CedulaOrRif = "V-12345678",
            Name = "Cliente de prueba",
            Phone = "04141234567",
            IsActive = true
        });

        Assert.True(vm.IsEditing);
        Assert.Equal("Actualice los datos fiscales y de contacto", vm.CustomerModalSubtitle);
    }

    [Fact]
    public void CreditProfileHeader_RendersItsLabelNextToTheChevronAndStaysExpanded()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    var app = new Desktop.Client.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }

                var session = new UserSession
                {
                    CurrentUser = new UserDto { Id = 1, Name = "Admin", Role = UserRole.Admin }
                };
                var sales = new Mock<ISalesService>();
                sales.Setup(service => service.GetCreditProfileAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new CreditProfileClientDto
                    {
                        CustomerId = 1,
                        CustomerName = "María Rodríguez",
                        IsActive = true,
                        IsCreditEnabled = true,
                        Status = CreditStatus.Active,
                        CreditLimitUSD = 300m,
                        PaymentTermDays = 30
                    });

                using var vm = new CustomerManagementViewModel(
                    sales.Object,
                    session,
                    new Mock<IDialogService>().Object)
                {
                    SelectedCustomer = new CustomerDto
                    {
                        Id = 1,
                        CedulaOrRif = "V-12345678",
                        Name = "María Rodríguez",
                        Phone = "04141234567",
                        IsActive = true
                    }
                };

                var modal = new CustomerEditorModal { DataContext = vm };
                modal.Measure(new Size(480, 720));
                modal.Arrange(new Rect(0, 0, 480, 720));
                modal.UpdateLayout();

                var expander = FindByAutomationId<Expander>(modal, "Customers_CreditProfilePanel");
                Assert.True(expander.IsExpanded, "El acordeón no está expandido.");

                var headerToggle = Assert.IsType<ToggleButton>(FindAll<ToggleButton>(expander).First());
                var headerText = Assert.Single(FindAll<TextBlock>(headerToggle), text => text.Text == "Perfil Crediticio");
                var headerPresenter = Assert.IsType<ContentPresenter>(VisualTreeHelper.GetParent(headerText));

                Assert.Equal(Visibility.Visible, headerText.Visibility);
                Assert.True(
                    headerPresenter.ActualWidth + 0.5 >= headerText.ActualWidth,
                    $"El encabezado se recorta: presentador={headerPresenter.ActualWidth:0.#}, texto={headerText.ActualWidth:0.#}.");
                Assert.True(
                    headerToggle.ActualWidth >= expander.ActualWidth - 40,
                    $"El encabezado no ocupa el ancho del acordeón: toggle={headerToggle.ActualWidth:0.#}, expander={expander.ActualWidth:0.#}.");

                var creditContent = FindByAutomationId<CheckBox>(modal, "Customers_IsCreditEnabled");
                Assert.Equal(Visibility.Visible, creditContent.Visibility);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                WpfStaHelper.ShutdownDetachedDispatcher();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw failure;
        }
    }

    [Fact]
    public void View_KeepsZeroDropShadowEffects()
    {
        var source = File.ReadAllText(ResolveViewPath());
        var count = source.Split("DropShadowEffect", StringSplitOptions.None).Length - 1;
        Assert.Equal(0, count);
    }

    private static T FindByAutomationId<T>(DependencyObject root, string automationId) where T : DependencyObject
    {
        foreach (var candidate in FindAll<T>(root))
        {
            if (AutomationProperties.GetAutomationId(candidate) == automationId)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"No se encontró el control '{automationId}'.");
    }

    private static System.Collections.Generic.IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
        {
            yield return match;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var child in FindAll<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return child;
            }
        }
    }

    private static string ResolveViewPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", "CustomerEditorModal.xaml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("No se encontró Desktop.Client/Views/CustomerEditorModal.xaml.");
    }
}
