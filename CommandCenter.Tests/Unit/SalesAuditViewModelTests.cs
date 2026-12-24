using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommandCenter.Tests.Builders;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

[Collection(CurrencyDisplayStateCollection.Name)]
public sealed class SalesAuditViewModelTests
{
    private readonly Mock<IAuditClientService> _auditMock = new();

    private static SalesAuditResponseDto BuildResponse(
        int selectedClosureId,
        int latestClosureId = 12,
        int earlierClosureId = 11)
    {
        var closures = new[]
        {
            new SalesAuditClosureDto
            {
                Id = latestClosureId,
                BusinessDay = new DateOnly(2026, 12, 21),
                ClosedAtUtc = new DateTime(2026, 12, 21, 22, 0, 0, DateTimeKind.Utc),
                CashierName = "Luis Gómez"
            },
            new SalesAuditClosureDto
            {
                Id = earlierClosureId,
                BusinessDay = new DateOnly(2026, 12, 20),
                ClosedAtUtc = new DateTime(2026, 12, 20, 22, 0, 0, DateTimeKind.Utc),
                CashierName = "Ana Pérez"
            }
        };

        var selected = closures.First(closure => closure.Id == selectedClosureId);
        var isEarlier = selectedClosureId == earlierClosureId;
        var puntoItems = isEarlier
            ? new[]
            {
                new SalesAuditPaymentRowDto
                {
                    SaleId = 900,
                    InvoiceNumber = 900,
                    PaymentDateUtc = new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc),
                    CustomerName = "Cliente Anterior",
                    PaymentMethodName = "Tarjeta (Punto de Venta)",
                    ReferenceNumber = "ANT-1",
                    AmountUsd = 7m,
                    AmountBsS = 280m,
                    CurrencyCode = "Bs.S"
                }
            }
            : new[]
            {
                new SalesAuditPaymentRowDto
                {
                    SaleId = 1003,
                    InvoiceNumber = 1003,
                    PaymentDateUtc = new DateTime(2026, 12, 21, 12, 1, 0, DateTimeKind.Utc),
                    CustomerName = "Pedro Pérez",
                    PaymentMethodName = "Tarjeta de Débito (TDD)",
                    ReferenceNumber = "P-003",
                    AmountUsd = 1m,
                    AmountBsS = 40m,
                    CurrencyCode = "Bs.S"
                },
                new SalesAuditPaymentRowDto
                {
                    SaleId = 1002,
                    InvoiceNumber = 1002,
                    PaymentDateUtc = new DateTime(2026, 12, 21, 11, 0, 0, DateTimeKind.Utc),
                    CustomerName = "",
                    PaymentMethodName = "BIOpago",
                    ReferenceNumber = "B-001",
                    AmountUsd = 2m,
                    AmountBsS = 80m,
                    CurrencyCode = "Bs.S",
                    IsCashAdvance = true
                },
                new SalesAuditPaymentRowDto
                {
                    SaleId = 1001,
                    InvoiceNumber = null,
                    PaymentDateUtc = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc),
                    CustomerName = "María López",
                    PaymentMethodName = "Tarjeta (Punto de Venta)",
                    ReferenceNumber = "P-001",
                    AmountUsd = 10m,
                    AmountBsS = 400m,
                    CurrencyCode = "Bs.S"
                }
            };

        return new SalesAuditResponseDto
        {
            Closures = closures,
            SelectedClosure = selected,
            Groups = isEarlier
                ? new[]
                {
                    new SalesAuditGroupDto { Key = SalesAuditPaymentGroupKeys.Punto, Label = "Punto", Count = 1, TotalAmountUsd = 7m, TotalAmountBsS = 280m, Items = puntoItems },
                    new SalesAuditGroupDto { Key = SalesAuditPaymentGroupKeys.Biopago, Label = "Biopago", Count = 0 },
                    new SalesAuditGroupDto { Key = SalesAuditPaymentGroupKeys.TransferenciaPagoMovil, Label = "Transferencia / Pago Móvil", Count = 0 }
                }
                : new[]
                {
                    new SalesAuditGroupDto { Key = SalesAuditPaymentGroupKeys.Punto, Label = "Punto", Count = 3, TotalAmountUsd = 13m, TotalAmountBsS = 520m, Items = puntoItems },
                    new SalesAuditGroupDto { Key = SalesAuditPaymentGroupKeys.Biopago, Label = "Biopago", Count = 0 },
                    new SalesAuditGroupDto
                    {
                        Key = SalesAuditPaymentGroupKeys.TransferenciaPagoMovil,
                        Label = "Transferencia / Pago Móvil",
                        Count = 1,
                        TotalAmountUsd = 4m,
                        TotalAmountBsS = 160m,
                        Items = new[]
                        {
                            new SalesAuditPaymentRowDto
                            {
                                SaleId = 1004,
                                InvoiceNumber = 1004,
                                PaymentDateUtc = new DateTime(2026, 12, 21, 13, 0, 0, DateTimeKind.Utc),
                                CustomerName = "Ana Cliente",
                                PaymentMethodName = "Transferencia / Pago Móvil",
                                ReferenceNumber = "T-001",
                                AmountUsd = 4m,
                                AmountBsS = 160m,
                                CurrencyCode = "Bs.S"
                            }
                        }
                    }
                }
        };
    }

    private static UserSession CreateSession(UserRole role)
    {
        var session = new UserSession();
        session.CurrentUser = new UserDto { Id = 1, Name = "Usuario Test", Role = role };
        return session;
    }

    private SalesAuditViewModel CreateViewModel(UserSession? session = null)
        => new(_auditMock.Object, session);

    [Fact]
    public async Task EnsureLoadedAsync_LoadsLatestClosureAndSplitsThreeLists()
    {
        _auditMock
            .Setup(service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildResponse(selectedClosureId: 12));
        var vm = CreateViewModel();

        await vm.EnsureLoadedAsync();

        Assert.Equal(2, vm.Closures.Count);
        Assert.NotNull(vm.SelectedClosure);
        Assert.Equal(12, vm.SelectedClosure!.Id);
        Assert.Equal(12, vm.SelectedClosure.Id);
        Assert.Contains("21/12/2026", vm.SelectedClosure.DisplayText);
        Assert.Contains("Luis Gómez", vm.SelectedClosure.DisplayText);
        Assert.Contains("Caja del 21/12/2026", vm.SelectedClosureSummary);
        Assert.False(vm.IsEmpty);
        Assert.Null(vm.ErrorMessage);
        Assert.False(vm.HasError);

        Assert.Equal("Punto", vm.PuntoGroup.Label);
        Assert.Equal(3, vm.PuntoGroup.Count);
        Assert.Equal("3 pagos", vm.PuntoGroup.CountText);
        Assert.Equal(13m, vm.PuntoGroup.TotalAmountUsd);
        Assert.Equal(520m, vm.PuntoGroup.TotalAmountBsS);
        Assert.False(vm.PuntoGroup.IsEmpty);

        var firstRow = vm.PuntoGroup.Items[0];
        Assert.Equal("Factura N° 1003", firstRow.SaleDisplay);
        Assert.Equal("Pedro Pérez", firstRow.CustomerName);
        Assert.Equal("P-003", firstRow.ReferenceDisplay);
        Assert.Equal("Tarjeta de Débito (TDD)", firstRow.PaymentMethodName);
        Assert.False(firstRow.IsCashAdvance);

        var secondRow = vm.PuntoGroup.Items[1];
        Assert.Equal("Consumidor Final", secondRow.CustomerName);
        Assert.True(secondRow.IsCashAdvance);

        var thirdRow = vm.PuntoGroup.Items[2];
        Assert.Equal("Venta #1001", thirdRow.SaleDisplay);

        Assert.True(vm.BiopagoGroup.IsEmpty);
        Assert.Equal("Sin pagos en esta caja.", vm.BiopagoGroup.EmptyText);
        Assert.Equal(0, vm.BiopagoGroup.Count);

        Assert.Equal("Transferencia / Pago Móvil", vm.TransferenciaGroup.Label);
        Assert.Equal(1, vm.TransferenciaGroup.Count);
        Assert.Equal(4m, vm.TransferenciaGroup.TotalAmountUsd);
        Assert.Equal(160m, vm.TransferenciaGroup.TotalAmountBsS);
    }

    [Fact]
    public async Task SelectingEarlierClosure_ReloadsWithThatClosureId()
    {
        _auditMock
            .Setup(service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int? closureId, CancellationToken _) =>
                BuildResponse(closureId == 11 ? 11 : 12));
        var vm = CreateViewModel();
        await vm.EnsureLoadedAsync();

        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SalesAuditViewModel.PuntoGroup))
            {
                reloaded.TrySetResult();
            }
        };

        vm.SelectedClosure = vm.Closures[1];
        await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(11, vm.SelectedClosure!.Id);
        Assert.Equal(1, vm.PuntoGroup.Count);
        Assert.Equal("Factura N° 900", vm.PuntoGroup.Items[0].SaleDisplay);
        Assert.Equal("ANT-1", vm.PuntoGroup.Items[0].ReferenceDisplay);
        Assert.Contains("20/12/2026", vm.SelectedClosureSummary);
        _auditMock.Verify(service => service.GetSalesAuditAsync(11, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefreshCommand_ReloadsSelectedClosure()
    {
        int? latestRequested = -1;
        _auditMock
            .Setup(service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<int?, CancellationToken>((closureId, _) => latestRequested = closureId)
            .ReturnsAsync((int? closureId, CancellationToken _) =>
                BuildResponse(closureId == 11 ? 11 : 12));
        var vm = CreateViewModel();
        await vm.EnsureLoadedAsync();

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(12, latestRequested);
        _auditMock.Verify(service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task EnsureLoadedAsync_ServiceFailure_ShowsReadableError()
    {
        _auditMock
            .Setup(service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("No se pudo conectar con el hub."));
        var vm = CreateViewModel();

        await vm.EnsureLoadedAsync();

        Assert.True(vm.HasError);
        Assert.Contains("No se pudo cargar la Auditoría", vm.ErrorMessage);
        Assert.Contains("No se pudo conectar con el hub.", vm.ErrorMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task EnsureLoadedAsync_WithoutAccess_BlocksWithoutCallingService()
    {
        var vm = CreateViewModel(CreateSession(UserRole.Cashier));

        await vm.EnsureLoadedAsync();

        Assert.Equal(SalesAuditViewModel.AccessDeniedMessage, vm.ErrorMessage);
        _auditMock.Verify(
            service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnsureLoadedAsync_WithoutClosures_MarksEmptyState()
    {
        _auditMock
            .Setup(service => service.GetSalesAuditAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SalesAuditResponseDto());
        var vm = CreateViewModel();

        await vm.EnsureLoadedAsync();

        Assert.True(vm.IsEmpty);
        Assert.Empty(vm.Closures);
        Assert.Null(vm.SelectedClosure);
        Assert.Equal("Sin caja cerrada seleccionada.", vm.SelectedClosureSummary);
        Assert.True(vm.PuntoGroup.IsEmpty);
        Assert.True(vm.BiopagoGroup.IsEmpty);
        Assert.True(vm.TransferenciaGroup.IsEmpty);
    }
}
