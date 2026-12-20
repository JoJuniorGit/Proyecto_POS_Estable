using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalesPaymentMethod = Sales.Module.Entities.PaymentMethod;
using SalesPaymentInfo = Sales.Module.Interfaces.PaymentInfo;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

public class PaymentReferenceMinimumLengthTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("    ", false)]
    [InlineData("1234", false)]
    [InlineData(" 1234 ", false)]
    [InlineData("12345", true)]
    [InlineData(" 12345 ", true)]
    [InlineData("ABCDE", false)]
    [InlineData("1234A", false)]
    [InlineData("12-345", false)]
    public void PaymentReferenceRules_RequireAtLeastFiveTrimmedDigits(string? reference, bool expected)
    {
        Assert.Equal(expected, PaymentReferenceRules.IsValidReference(reference));
    }

    [Fact]
    public void PaymentReferenceRules_DigitsOnly_RejectsLettersEvenWhenOptional()
    {
        Assert.True(PaymentReferenceRules.IsDigitsOnly("12345"));
        Assert.False(PaymentReferenceRules.IsDigitsOnly("12A45"));
        Assert.False(PaymentReferenceRules.IsDigitsOnly("REF-123"));

        Assert.True(PaymentReferenceRules.IsValidFor(requiresReference: false, reference: "1"));
        Assert.False(PaymentReferenceRules.IsValidFor(requiresReference: false, reference: "ABC"));
    }

    [Fact]
    public void BackendPaymentValidation_RequiresReferenceFlagAndRejectsShortOrMissingReferences()
    {
        var required = new SalesPaymentMethod { Name = "Pago Movil", RequiresReference = true };
        var optional = new SalesPaymentMethod { Name = "Efectivo", RequiresReference = false };

        var shortEx = Assert.Throws<ArgumentException>(() =>
            Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(required, "1234"));
        Assert.Contains("5", shortEx.Message);
        Assert.Contains("Pago Movil", shortEx.Message);

        var missingEx = Assert.Throws<ArgumentException>(() =>
            Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(required, "   "));
        Assert.Contains("Pago Movil", missingEx.Message);
        Assert.Contains("requiere un número de referencia", missingEx.Message);

        Assert.Equal("12345", Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(required, " 12345 "));
        Assert.Equal("1", Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(optional, " 1 "));
        Assert.Null(Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(optional, "  "));

        var lettersEx = Assert.Throws<ArgumentException>(() =>
            Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(optional, "AB-123"));
        Assert.Contains("solo números", lettersEx.Message);

        var card = new SalesPaymentMethod { Name = "Tarjeta (Punto de Venta)", RequiresReference = true };
        Assert.Throws<ArgumentException>(() =>
            Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(card, "1234"));

        var transferWithoutFlag = new SalesPaymentMethod { Name = "Transferencia", RequiresReference = false };
        Assert.Null(Record.Exception(() =>
            Sales.Module.Services.PaymentValidationHelper.NormalizeAndValidateReference(transferWithoutFlag, "1234")));
    }

    [Fact]
    public async Task CheckoutViewModel_AddPayment_RequiresAtLeastFiveCharactersForRequiredReference()
    {
        var sale = new SaleDto
        {
            Id = 1,
            Status = "Pending",
            TotalUSD = 100m,
            TotalBsS = 5000m,
            AppliedRate = 50m,
            CustomerId = 1,
            CustomerName = "CLIENTE GENERAL",
            CustomerCedula = "V-00000000"
        };
        var methods = new ObservableCollection<PaymentMethodDto>
        {
            new() { Id = 2, Name = "Pago Movil", IsCash = false, RequiresReference = true, Currency = "Bs.S", IsActive = true }
        };
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(
                1, It.IsAny<decimal>(), It.IsAny<IEnumerable<SalePaymentDto>>()))
            .ReturnsAsync(new CheckoutPreviewClientDto
            {
                TotalUSD = 100m,
                TotalBsS = 5000m,
                RemainingBalanceUSD = 100m,
                RemainingBalanceBsS = 5000m,
                IsFullyPaid = false
            });
        var dialog = new Mock<IDialogService>();

        using var vm = new CheckoutViewModel(
            sale, methods, sales.Object, currentExchangeRate: 50m, dialogService: dialog.Object);
        await (vm.PendingPreview ?? Task.CompletedTask);
        vm.SelectedMethod = methods[0];
        vm.AmountBsSText = "1000";
        vm.CurrentReference = "1234";

        vm.AddPaymentCommand.Execute(null);

        Assert.Empty(vm.Payments);
        dialog.Verify(d => d.ShowWarning(
            "Referencia Requerida",
            It.Is<string>(message => message.Contains("5", StringComparison.Ordinal))), Times.Once);

        vm.CurrentReference = "12345";
        vm.AddPaymentCommand.Execute(null);

        var payment = Assert.Single(vm.Payments);
        Assert.Equal("12345", payment.ReferenceDisplay);
    }
}
