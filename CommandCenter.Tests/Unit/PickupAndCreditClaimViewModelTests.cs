using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class PickupAndCreditClaimViewModelTests
{
    private static UserSession CreateSession(int id, UserRole role)
    {
        var session = new UserSession();
        session.SetUser(new UserDto { Id = id, Name = $"User {id}", Cedula = "123", Role = role }, "tok");
        return session;
    }

    [Fact]
    public async Task PendingPickups_OpenDetailClaimsAndConflictSwitchesToReadOnlyMode()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var pickup1 = new PendingPickupClientDto { SaleId = 10, InvoiceNumber = 101, CustomerName = "Luis", TotalUnits = 2m };
        var pickup2 = new PendingPickupClientDto { SaleId = 11, InvoiceNumber = 102, CustomerName = "María", TotalUnits = 3m };

        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, null, null, null))
            .ReturnsAsync((new[] { pickup1, pickup2 }, 2, 2, 0));

        var token1 = Guid.NewGuid();
        sales.Setup(s => s.ClaimPendingPickupAsync(10, "Management", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceClaimClientDto
            {
                ResourceType = "PendingPickup",
                ResourceId = 10,
                ClaimToken = token1,
                IsActive = true,
                IsOwnedByCurrentSession = true
            });
        sales.Setup(s => s.ClaimPendingPickupAsync(11, "Management", false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ClaimConflictException(
                "Gestionado por Ana (CAJA-02)",
                new ResourceClaimClientDto
                {
                    ClaimedByUser = "Ana",
                    ClaimedByTerminal = "CAJA-02",
                    IsActive = true,
                    IsOwnedByCurrentSession = false
                }));
        sales.Setup(s => s.ReleasePendingPickupAsync(10, token1, false, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        using var vm = new PendingPickupsViewModel(sales.Object, dialog.Object, userSession: CreateSession(1, UserRole.Admin));
        await vm.EnsureLoadedAsync();

        // Abrir detalle #10 adquiere reclamo activo y habilita acciones
        await vm.OpenDetailCommand.ExecuteAsync(pickup1);
        Assert.True(vm.IsDetailOpen);
        Assert.False(vm.IsDetailReadOnlyByLock);
        Assert.True(vm.DetailDeliverAllCommand.CanExecute(null));

        // Navegar con '>' libera #10 y al encontrar conflicto en #11 entra en solo lectura
        await vm.NextDetailCommand.ExecuteAsync(null);
        sales.Verify(s => s.ReleasePendingPickupAsync(10, token1, false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(vm.IsDetailReadOnlyByLock);
        Assert.True(vm.CanForceReleaseDetail);
        Assert.False(vm.DetailDeliverAllCommand.CanExecute(null));
        Assert.False(vm.DetailPartialDeliveryCommand.CanExecute(null));
    }

    [Fact]
    public async Task PendingPickups_ForceReleaseCallsServiceWithForceTrue()
    {
        var sales = new Mock<ISalesService>();
        var dialog = new Mock<IDialogService>();
        var pickup = new PendingPickupClientDto
        {
            SaleId = 25,
            InvoiceNumber = 505,
            CustomerName = "Carlos",
            TotalUnits = 1m,
            ActiveClaim = new ResourceClaimClientDto
            {
                ClaimedByUser = "Otro",
                ClaimedByTerminal = "CAJA-09",
                IsActive = true,
                IsOwnedByCurrentSession = false
            }
        };

        sales.Setup(s => s.GetPendingPickupsPagedAsync(25, 0, null, null, null))
            .ReturnsAsync((new[] { pickup }, 1, 1, 0));
        sales.Setup(s => s.ReleasePendingPickupAsync(25, null, true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        dialog.Setup(d => d.ShowConfirm(It.IsAny<string>(), It.IsAny<string>())).Returns(true);

        using var vm = new PendingPickupsViewModel(sales.Object, dialog.Object, userSession: CreateSession(1, UserRole.Manager));
        await vm.EnsureLoadedAsync();

        await vm.ForceReleasePickupClaimCommand.ExecuteAsync(pickup);
        sales.Verify(s => s.ReleasePendingPickupAsync(25, null, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreditReceivables_ForeignLockBlocksPaymentAndAcquireReleasesOnModalCancel()
    {
        var sales = new Mock<ISalesService>();
        var payments = new Mock<IPaymentService>();
        var dialog = new Mock<IDialogService>();

        var lockedRow = new CreditReceivableClientItemDto
        {
            ReceivableId = 1,
            CustomerId = 77,
            CustomerName = "Empresa Bloqueada",
            SaleId = 500,
            OriginalUSD = 100m,
            BalanceUSD = 100m,
            Status = "Vigente",
            ActiveClaim = new ResourceClaimClientDto
            {
                ClaimedByUser = "Caja 2",
                ClaimedByTerminal = "CAJA-02",
                IsActive = true,
                IsOwnedByCurrentSession = false
            }
        };

        var freeRow = new CreditReceivableClientItemDto
        {
            ReceivableId = 2,
            CustomerId = 88,
            CustomerName = "Cliente Libre",
            SaleId = 501,
            OriginalUSD = 50m,
            BalanceUSD = 50m,
            Status = "Vigente"
        };

        var tokenFree = Guid.NewGuid();
        sales.Setup(s => s.GetCreditReceivablesAsync(It.IsAny<CreditReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreditReceivablesClientDto
            {
                Items = new List<CreditReceivableClientItemDto> { lockedRow, freeRow },
                TotalCount = 2,
                OpenCount = 2,
                TodayRate = 50m
            });
        sales.Setup(s => s.GetPaidReceivablesAsync(It.IsAny<PaidReceivablesFilterClientDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaidReceivablesClientDto());
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(new List<PaymentMethodDto>());
        sales.Setup(s => s.ClaimCustomerCreditAsync(88, "Management", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceClaimClientDto
            {
                ResourceType = "CreditCustomer",
                ResourceId = 88,
                ClaimToken = tokenFree,
                IsActive = true,
                IsOwnedByCurrentSession = true
            });
        sales.Setup(s => s.ReleaseCustomerCreditAsync(88, tokenFree, false, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        dialog.Setup(d => d.ShowModalAsync(It.IsAny<object>(), "RootDialog")).ReturnsAsync((object?)null);

        using var vm = new CreditReceivablesViewModel(sales.Object, payments.Object, dialog.Object, CreateSession(1, UserRole.Cashier));
        await vm.EnsureLoadedAsync();

        // Fila bloqueada advierte y NO reclama
        await vm.RegisterPaymentCommand.ExecuteAsync(lockedRow);
        dialog.Verify(d => d.ShowWarning("Cartera en gestión", It.IsAny<string>()), Times.Once);
        sales.Verify(s => s.ClaimCustomerCreditAsync(77, It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        // Fila libre reclama CustomerId, abre modal, y al cancelar (null) libera el reclamo
        await vm.RegisterPaymentCommand.ExecuteAsync(freeRow);
        sales.Verify(s => s.ClaimCustomerCreditAsync(88, "Management", false, It.IsAny<CancellationToken>()), Times.Once);
        sales.Verify(s => s.ReleaseCustomerCreditAsync(88, tokenFree, false, It.IsAny<CancellationToken>()), Times.Once);
    }
}
