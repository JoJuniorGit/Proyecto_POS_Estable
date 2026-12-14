using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Desktop.Client.ViewModels;
using Desktop.Client.Views;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Contrato visual del modal WPF "Guardar Pedido en Espera": cliente + total + confirmación,
/// sin ningún capturador de abonos.
/// </summary>
[Collection(WpfUiSerialCollection.Name)]
public class HoldSaleDialogUiTests
{
    [Fact]
    public void Dialog_DeclaresCustomerTotalAndConfirmationBands()
    {
        var source = File.ReadAllText(ResolveFile("HoldSaleDialog.xaml"));

        Assert.Contains("Title=\"Guardar Pedido en Espera\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"CLIENTE ASIGNADO\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding CustomerName}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"{Binding CustomerDocument}\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"{Binding CustomerActionLabel}\"", source, StringComparison.Ordinal);
        Assert.Contains("Text=\"TOTAL DEL PEDIDO\"", source, StringComparison.Ordinal);
        Assert.Contains("Converter={StaticResource LocalAmountConverter}", source, StringComparison.Ordinal);
        Assert.Contains("Converter={StaticResource PrimaryAmountConverter}", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Cancelar\"", source, StringComparison.Ordinal);
        Assert.Contains("Content=\"Guardar Pedido\"", source, StringComparison.Ordinal);
        Assert.Contains("IsEnabled=\"{Binding CanConfirm}\"", source, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.AutomationId=\"HoldSale_ConfirmButton\"", source, StringComparison.Ordinal);
        Assert.Contains("no se registrará ningún abono", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_HasNoInitialPaymentCapture()
    {
        var source = File.ReadAllText(ResolveFile("HoldSaleDialog.xaml"));

        Assert.DoesNotContain("Registrar Abono", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Monto de Abono", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Método de Pago", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Número de Referencia", source, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Lane", "WpfUi")]
    public void Dialog_InstantiatesAndMeasuresOffscreen()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var viewModel = new HoldSaleDialogViewModel(
                    new CustomerDto
                    {
                        Id = 7,
                        Name = "DIO ni",
                        CedulaOrRif = "V-1213132",
                        IsActive = true
                    },
                    500m,
                    10m,
                    _ => Task.FromResult<CustomerDto?>(null));

                var dialog = new HoldSaleDialog(viewModel);
                try
                {
                    var root = (FrameworkElement)dialog.Content;
                    dialog.Content = null;
                    root.DataContext = viewModel;
                    root.Measure(new Size(620, 540));
                    root.Arrange(new Rect(0, 0, root.DesiredSize.Width, root.DesiredSize.Height));
                    root.UpdateLayout();

                    Assert.True(root.DesiredSize.Width > 0);
                    Assert.True(root.DesiredSize.Height > 0);
                }
                finally
                {
                    dialog.Close();
                }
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
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static string ResolveFile(string fileName)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "Desktop.Client", "Views", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"No se encontró Desktop.Client/Views/{fileName}.");
    }
}
