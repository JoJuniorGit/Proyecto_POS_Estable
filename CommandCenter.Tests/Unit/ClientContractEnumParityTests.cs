using System;
using System.Linq;
using Xunit;
using ClientReceivableStatus = Desktop.Client.Services.Contracts.ReceivableStatus;
using ClientSaleStatus = Desktop.Client.Services.Contracts.SaleStatus;
using ServerReceivableStatus = Sales.Module.Entities.ReceivableStatus;
using ServerSaleStatus = Sales.Module.Entities.SaleStatus;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Verifica paridad 1:1 en nombres y valores numéricos entre los enums de dominio del backend
/// y los enums espejo wire del cliente WPF en Desktop.Client.Services.Contracts.
/// </summary>
public class ClientContractEnumParityTests
{
    [Fact]
    public void ReceivableStatus_ClientMirrorMatchesServerEnumNamesAndValues()
    {
        AssertEnumParity<ServerReceivableStatus, ClientReceivableStatus>();
    }

    [Fact]
    public void SaleStatus_ClientMirrorMatchesServerEnumNamesAndValues()
    {
        AssertEnumParity<ServerSaleStatus, ClientSaleStatus>();
    }

    private static void AssertEnumParity<TServer, TClient>()
        where TServer : struct, Enum
        where TClient : struct, Enum
    {
        var serverMembers = Enum.GetValues<TServer>()
            .Select(v => (Name: v.ToString(), Value: Convert.ToInt32(v)))
            .OrderBy(x => x.Value)
            .ToArray();

        var clientMembers = Enum.GetValues<TClient>()
            .Select(v => (Name: v.ToString(), Value: Convert.ToInt32(v)))
            .OrderBy(x => x.Value)
            .ToArray();

        Assert.Equal(serverMembers, clientMembers);
    }
}
