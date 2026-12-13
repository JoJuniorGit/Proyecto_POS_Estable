using System;
using System.IO;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Step 2 Wave 2 (S2/S3): the Step-1 two-option "Devolver" context menu collapses into ONE direct
/// "Devolver" button that routes straight to the unified RegisterReturnDialog via
/// ReturnReceivableSaleCommand (claim lease acquired there, cash-refund resolution inside the
/// dialog). The legacy dialog plumbing (ReturnCommand/CanManageCreditReturns) is gone.
/// </summary>
public class CreditReceivablesReturnMenuTests
{
    [Fact]
    public void RowReturnAction_IsOneDirectButtonToUnifiedFlowWithoutLegacyMenu()
    {
        var xaml = ReadView("CreditReceivablesView.xaml");

        // One direct button; the legacy automation hooks of the two menu options are gone.
        Assert.Contains("AutomationProperties.AutomationId=\"CreditReceivables_ReturnMenu\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Content=\"Devolver\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Data.ReturnReceivableSaleCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CreditReceivables_ReturnSale\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CreditReceivables_Return\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Click=\"ReturnButton_Click\"", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Tag.ReturnCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("CanManageCreditReturns", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Ajuste de crédito (reembolso en efectivo)", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Devolución de mercancía", xaml, StringComparison.Ordinal);

        // RBAC/lock visibility stays on the button itself, keyboard-operable as a normal Button.
        Assert.Contains("Data.CanRegisterMerchandiseReturn", xaml, StringComparison.Ordinal);
        Assert.Contains("CommandParameter=\"{Binding}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ReturnButton_IsFlatEnterpriseLight()
    {
        var xaml = ReadView("CreditReceivablesView.xaml");

        // shadow-none: no menu shadow resource; the button reuses the flat secondary compact style.
        Assert.DoesNotContain("CxcMenuShadow", xaml, StringComparison.Ordinal);
        Assert.Contains("BasedOn=\"{StaticResource CxcSecondaryCompactButtonStyle}\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MerchandiseReturnAvailability_RequiresSalesReturnServiceAndNonDriverRole()
    {
        Assert.True(CreateVm(UserRole.Cashier, withSalesReturnService: true).CanRegisterMerchandiseReturn);
        Assert.True(CreateVm(UserRole.Manager, withSalesReturnService: true).CanRegisterMerchandiseReturn);
        Assert.False(CreateVm(UserRole.Driver, withSalesReturnService: true).CanRegisterMerchandiseReturn);
        Assert.False(CreateVm(UserRole.Manager, withSalesReturnService: false).CanRegisterMerchandiseReturn);
    }

    [Fact]
    public void LegacyCreditReturnPlumbing_IsRemovedFromViewModel()
    {
        // ReturnCommand/CanManageCreditReturns existed only for the retired CreditReturnDialog.
        Assert.Null(typeof(CreditReceivablesViewModel).GetProperty("ReturnCommand"));
        Assert.Null(typeof(CreditReceivablesViewModel).GetProperty("CanManageCreditReturns"));
        Assert.NotNull(typeof(CreditReceivablesViewModel).GetProperty("ReturnReceivableSaleCommand"));
    }

    private static CreditReceivablesViewModel CreateVm(UserRole role, bool withSalesReturnService)
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 9, Name = "Operador", Role = role }, "token");
        return new CreditReceivablesViewModel(
            new Mock<ISalesService>().Object,
            new Mock<IPaymentService>().Object,
            new Mock<IDialogService>().Object,
            session,
            salesReturnService: withSalesReturnService ? new Mock<ISalesReturnClientService>().Object : null);
    }

    private static string ReadView(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", relativePath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{relativePath}.");
    }
}
