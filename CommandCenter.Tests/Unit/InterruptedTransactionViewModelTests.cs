using Desktop.Client.ViewModels;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class InterruptedTransactionViewModelTests
{
    [Fact]
    public void Constructor_WithoutCustomMessage_KeepsDefaultMessage()
    {
        var vm = new InterruptedTransactionViewModel("Cobro");

        Assert.StartsWith("La conexión con el servidor se interrumpió", vm.Message);
        Assert.Equal("Cobro", vm.OperationName);
    }

    [Fact]
    public void Constructor_WithCustomMessage_UsesIt()
    {
        var vm = new InterruptedTransactionViewModel("Cobro", "Mensaje propio");

        Assert.Equal("Mensaje propio", vm.Message);
    }
}
