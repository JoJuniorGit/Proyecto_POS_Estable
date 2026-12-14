using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Entities;
using Core.Helpers;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Xunit;
using SalePaymentDto = Desktop.Client.Services.SalePaymentDto;

namespace CommandCenter.Tests.Unit;

[Collection(CurrencyDisplayStateCollection.Name)]
public class WpfMultiProfileCreditAndReturnTests
{
    private static MonetaryProfileDto SingleCopProfile() => new()
    {
        Mode = MonetaryMode.Single,
        PrimaryCurrencyCode = "COP",
        PrimaryCurrencySymbol = "COL$",
        SecondaryCurrencyCode = null,
        SecondaryCurrencySymbol = null,
        IsConfigured = true
    };

    private static MonetaryProfileDto SingleUsdProfile() => new()
    {
        Mode = MonetaryMode.Single,
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        SecondaryCurrencyCode = null,
        SecondaryCurrencySymbol = null,
        IsConfigured = true
    };

    private static MonetaryProfileDto DualUsdCopProfile() => new()
    {
        Mode = MonetaryMode.Dual,
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        SecondaryCurrencyCode = "COP",
        SecondaryCurrencySymbol = "COL$",
        IsConfigured = true
    };

    private static MonetaryProfileDto DualUsdVesProfile() => new()
    {
        Mode = MonetaryMode.Dual,
        PrimaryCurrencyCode = "USD",
        PrimaryCurrencySymbol = "$",
        SecondaryCurrencyCode = "VES",
        SecondaryCurrencySymbol = "Bs.S",
        IsConfigured = true
    };

    private static async Task RunWithMonetaryProfileAsync(MonetaryProfileDto? profile, Func<Task> action)
    {
        var previousFormat = CurrencyDisplay.Current;
        try
        {
            CurrencyDisplay.Current = MoneyDisplayFormat.Venezuelan;
            CurrencyDisplay.SetMonetaryProfile(profile);
            await action();
        }
        finally
        {
            CurrencyDisplay.Current = previousFormat;
            CurrencyDisplay.SetMonetaryProfile(null);
        }
    }

    [Fact]
    public Task CheckoutViewModel_SingleCop_ShowsBannerEnablesLocalAndAppliesCopCredit()
        => RunWithMonetaryProfileAsync(SingleCopProfile(), async () =>
        {
            var sales = new Mock<ISalesService>();
            sales.Setup(s => s.GetCheckoutPreviewAsync(
                    It.IsAny<int>(),
                    It.IsAny<decimal>(),
                    It.IsAny<IEnumerable<SalePaymentDto>>()))
                .ReturnsAsync((int _, decimal _, IEnumerable<SalePaymentDto> payments) =>
                {
                    decimal paidLocal = payments.Sum(x => x.AmountBsS);
                    decimal remaining = Math.Max(0m, 50000m - paidLocal);
                    return new CheckoutPreviewClientDto
                    {
                        TotalBsS = 50000m,
                        RemainingBalanceUSD = remaining,
                        RemainingBalanceBsS = remaining,
                        IsFullyPaid = remaining <= 0.01m
                    };
                });

            var credit = new Mock<ICustomerCreditClientService>();
            credit.Setup(c => c.GetCustomerBalancesAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CustomerCreditBalancesDto
                {
                    CustomerId = 42,
                    IsEligible = true,
                    IsDual = false,
                    LocalCurrencyCode = "COP",
                    LocalCurrencySymbol = "COL$",
                    PrimaryCurrencyCode = "COP",
                    PrimaryCurrencySymbol = "COL$",
                    BalanceUsd = 0m,
                    BalanceLocal = 20000m,
                    NextExpirationLocalUtc = DateTime.UtcNow.AddDays(10)
                });

            var sale = new Core.DTOs.SaleDto
            {
                Id = 10,
                TotalUSD = 50000m,
                TotalBsS = 50000m,
                AppliedRate = 1m,
                CustomerId = 42,
                CustomerName = "Ana Gomez"
            };

            using var vm = new CheckoutViewModel(
                sale,
                new ObservableCollection<PaymentMethodDto>(),
                sales.Object,
                currentExchangeRate: 1m,
                customerCreditService: credit.Object);

            await (vm.PendingPreview ?? Task.CompletedTask);
            await (vm.PendingCreditBalances ?? Task.CompletedTask);

            Assert.False(vm.IsDualCreditMode);
            Assert.True(vm.HasLocalCreditPocket);
            Assert.Equal("COP", vm.LocalCreditCurrencyCode);
            Assert.Equal("COL$", vm.LocalCreditCurrencySymbol);
            Assert.True(vm.HasAnyAvailableCustomerCredit);
            Assert.True(vm.ShowCustomerCreditBanner);
            Assert.True(vm.CanApplyCreditLocal);
            Assert.False(vm.CanApplyCreditUsd);
            Assert.StartsWith("COL$", vm.AvailableCreditLocalLabel, StringComparison.Ordinal);
            Assert.NotNull(vm.NextCreditExpirationHint);

            vm.ApplyCreditLocalCommand.Execute(null);
            await (vm.PendingPreview ?? Task.CompletedTask);

            var payment = Assert.Single(vm.Payments);
            Assert.True(payment.IsCustomerCredit);
            Assert.Equal("COP", payment.CustomerCreditCurrency);
            Assert.Equal("Saldo a Favor (COL$)", payment.MethodName);
            Assert.Contains("COL$", payment.MethodName, StringComparison.Ordinal);
            Assert.Equal(20000m, payment.AmountBsS);
            Assert.Equal(20000m, vm.AppliedCreditLocalAmount);
            Assert.Equal(0m, vm.AvailableCreditPocketLocal);
            Assert.False(vm.CanApplyCreditLocal);
        });

    [Fact]
    public Task CheckoutViewModel_DualUsdCop_FiltersAppliedLocalAndEmitsCopCurrency()
        => RunWithMonetaryProfileAsync(DualUsdCopProfile(), async () =>
        {
            var sales = new Mock<ISalesService>();
            sales.Setup(s => s.GetCheckoutPreviewAsync(
                    It.IsAny<int>(),
                    It.IsAny<decimal>(),
                    It.IsAny<IEnumerable<SalePaymentDto>>()))
                .ReturnsAsync((int _, decimal _, IEnumerable<SalePaymentDto> payments) =>
                {
                    decimal paidUsd = payments.Sum(x => x.Amount);
                    decimal paidLocal = payments.Sum(x => x.AmountBsS);
                    decimal remainingLocal = Math.Max(0m, 40000m - paidLocal - (paidUsd * 4000m));
                    decimal remainingUsd = Math.Max(0m, 10m - paidUsd - (paidLocal / 4000m));
                    return new CheckoutPreviewClientDto
                    {
                        TotalBsS = 40000m,
                        RemainingBalanceUSD = remainingUsd,
                        RemainingBalanceBsS = remainingLocal,
                        IsFullyPaid = remainingLocal <= 0.01m
                    };
                });

            var credit = new Mock<ICustomerCreditClientService>();
            credit.Setup(c => c.GetCustomerBalancesAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CustomerCreditBalancesDto
                {
                    CustomerId = 42,
                    IsEligible = true,
                    IsDual = true,
                    LocalCurrencyCode = "COP",
                    LocalCurrencySymbol = "COL$",
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    BalanceUsd = 4m,
                    BalanceLocal = 12000m
                });

            var sale = new Core.DTOs.SaleDto
            {
                Id = 11,
                TotalUSD = 10m,
                TotalBsS = 40000m,
                AppliedRate = 4000m,
                CustomerId = 42,
                CustomerName = "Ana Gomez"
            };

            using var vm = new CheckoutViewModel(
                sale,
                new ObservableCollection<PaymentMethodDto>(),
                sales.Object,
                currentExchangeRate: 4000m,
                customerCreditService: credit.Object);

            await (vm.PendingPreview ?? Task.CompletedTask);
            await (vm.PendingCreditBalances ?? Task.CompletedTask);

            Assert.True(vm.IsDualCreditMode);
            Assert.True(vm.HasLocalCreditPocket);
            Assert.Equal("COP", vm.LocalCreditCurrencyCode);
            Assert.Equal("COL$", vm.LocalCreditCurrencySymbol);
            Assert.StartsWith("COL$", vm.AvailableCreditLocalLabel, StringComparison.Ordinal);
            Assert.True(vm.CanApplyCreditLocal);

            vm.ApplyCreditLocalCommand.Execute(null);
            await (vm.PendingPreview ?? Task.CompletedTask);

            Assert.Equal(12000m, vm.AppliedCreditLocalAmount);
            Assert.Equal(0m, vm.AvailableCreditPocketLocal);
            Assert.Contains(
                vm.Payments,
                p => p.IsCustomerCredit
                    && p.CustomerCreditCurrency == "COP"
                    && p.MethodName == "Saldo a Favor (COL$)"
                    && p.AmountBsS == 12000m);
        });

    [Fact]
    public Task CheckoutViewModel_SingleUsd_DisablesLocalCreditPocket()
        => RunWithMonetaryProfileAsync(SingleUsdProfile(), async () =>
        {
            var sales = new Mock<ISalesService>();
            sales.Setup(s => s.GetCheckoutPreviewAsync(
                    It.IsAny<int>(),
                    It.IsAny<decimal>(),
                    It.IsAny<IEnumerable<SalePaymentDto>>()))
                .ReturnsAsync(new CheckoutPreviewClientDto
                {
                    TotalBsS = 20m,
                    RemainingBalanceUSD = 20m,
                    RemainingBalanceBsS = 20m,
                    IsFullyPaid = false
                });

            var credit = new Mock<ICustomerCreditClientService>();
            credit.Setup(c => c.GetCustomerBalancesAsync(42, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CustomerCreditBalancesDto
                {
                    CustomerId = 42,
                    IsEligible = true,
                    IsDual = false,
                    LocalCurrencyCode = "USD",
                    LocalCurrencySymbol = "$",
                    PrimaryCurrencyCode = "USD",
                    PrimaryCurrencySymbol = "$",
                    BalanceUsd = 5m,
                    BalanceLocal = 0m
                });

            var sale = new Core.DTOs.SaleDto
            {
                Id = 12,
                TotalUSD = 20m,
                TotalBsS = 20m,
                AppliedRate = 1m,
                CustomerId = 42,
                CustomerName = "Ana Gomez"
            };

            using var vm = new CheckoutViewModel(
                sale,
                new ObservableCollection<PaymentMethodDto>(),
                sales.Object,
                currentExchangeRate: 1m,
                customerCreditService: credit.Object);

            await (vm.PendingPreview ?? Task.CompletedTask);
            await (vm.PendingCreditBalances ?? Task.CompletedTask);

            Assert.False(vm.IsDualCreditMode);
            Assert.False(vm.HasLocalCreditPocket);
            Assert.False(vm.CanApplyCreditLocal);
            Assert.True(vm.ShowCustomerCreditBanner);
            Assert.True(vm.CanApplyCreditUsd);
        });

    [Fact]
    public Task CreditReceivablesViewModel_AdvancesDualUsdCop_BuildsCopFilterAndSendsCopCurrency()
        => RunWithMonetaryProfileAsync(DualUsdCopProfile(), async () =>
        {
            var sales = new Mock<ISalesService>();
            var payments = new Mock<IPaymentService>();
            payments.Setup(p => p.GetAllMethodsAsync()).ReturnsAsync(Array.Empty<PaymentMethodDto>());
            var dialogs = new Mock<IDialogService>();

            CustomerCreditFilterDto? capturedFilter = null;
            var credit = new Mock<ICustomerCreditClientService>();
            credit.Setup(c => c.GetCustomerCreditsAsync(It.IsAny<CustomerCreditFilterDto>(), It.IsAny<CancellationToken>()))
                .Callback<CustomerCreditFilterDto, CancellationToken>((f, _) => capturedFilter = f)
                .ReturnsAsync(new CustomerCreditSummaryListDto
                {
                    TotalCount = 1,
                    Page = 1,
                    PageSize = 25,
                    Kpis = new CustomerCreditKpiDto
                    {
                        TotalUsdActive = 10m,
                        TotalLocalActive = 40000m,
                        CustomersWithBalanceCount = 1,
                        AdvanceExpirationDays = 30,
                        IsDual = true,
                        LocalCurrencyCode = "COP",
                        LocalCurrencySymbol = "COL$",
                        PrimaryCurrencyCode = "USD",
                        PrimaryCurrencySymbol = "$"
                    },
                    Items = new List<CustomerCreditSummaryItemDto>
                    {
                        new() { CustomerId = 8, CustomerName = "Ana Gomez", BalanceUsd = 10m, BalanceLocal = 40000m, ActiveLotCount = 1 }
                    }
                });

            var session = new UserSession();
            session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });

            using var vm = new CreditReceivablesViewModel(sales.Object, payments.Object, dialogs.Object, session, credit.Object);

            Assert.Contains(vm.AdvancesCurrencyOptions, o => o.Code == "ALL");
            Assert.Contains(vm.AdvancesCurrencyOptions, o => o.Code == "COP" && o.Label == "COL$ (Local)");
            Assert.Contains(vm.AdvancesCurrencyOptions, o => o.Code == "USD" && o.Label == "$ (Divisas)");
            Assert.DoesNotContain(vm.AdvancesCurrencyOptions, o => o.Code == "VES");

            var localChoice = vm.AdvancesCurrencyOptions.Single(o => o.Code == "COP");
            vm.AdvancesCurrencyFilter = localChoice.Code;

            await vm.ApplyAdvancesFiltersCommand.ExecuteAsync(null);

            Assert.NotNull(capturedFilter);
            Assert.Equal("COP", capturedFilter!.Currency);
            Assert.StartsWith("COL$", vm.AdvancesTotalLocalDisplay, StringComparison.Ordinal);
            Assert.DoesNotContain("Bs.S", vm.AdvancesTotalLocalDisplay, StringComparison.Ordinal);
            Assert.DoesNotContain(vm.AdvancesCurrencyOptions, o => o.Code == "VES");
        });

    [Fact]
    public Task CreditReceivablesViewModel_Advances_RefreshesCurrencyOptionsWhenKpisLoadNewProfile()
        => RunWithMonetaryProfileAsync(DualUsdVesProfile(), async () =>
        {
            var sales = new Mock<ISalesService>();
            var payments = new Mock<IPaymentService>();
            payments.Setup(p => p.GetAllMethodsAsync()).ReturnsAsync(Array.Empty<PaymentMethodDto>());
            var dialogs = new Mock<IDialogService>();

            var credit = new Mock<ICustomerCreditClientService>();
            credit.Setup(c => c.GetCustomerCreditsAsync(It.IsAny<CustomerCreditFilterDto>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CustomerCreditSummaryListDto
                {
                    TotalCount = 0,
                    Page = 1,
                    PageSize = 25,
                    Kpis = new CustomerCreditKpiDto
                    {
                        IsDual = true,
                        LocalCurrencyCode = "COP",
                        LocalCurrencySymbol = "COL$",
                        PrimaryCurrencyCode = "USD",
                        PrimaryCurrencySymbol = "$"
                    }
                });

            var session = new UserSession();
            session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });

            using var vm = new CreditReceivablesViewModel(sales.Object, payments.Object, dialogs.Object, session, credit.Object);
            Assert.Contains(vm.AdvancesCurrencyOptions, o => o.Code == "VES");

            vm.AdvancesCurrencyFilter = "VES";
            await vm.EnsureAdvancesLoadedAsync();

            Assert.Contains(vm.AdvancesCurrencyOptions, o => o.Code == "COP" && o.Label == "COL$ (Local)");
            Assert.DoesNotContain(vm.AdvancesCurrencyOptions, o => o.Code == "VES");
            Assert.Equal("ALL", vm.AdvancesCurrencyFilter);
        });

    [Fact]
    public Task RegisterReturnViewModel_DualUsdCop_UsesCopSymbolInResolutionOptionsAndSummaryDisplays()
        => RunWithMonetaryProfileAsync(DualUsdCopProfile(), async () =>
        {
            var returns = new Mock<ISalesReturnClientService>();
            returns.Setup(r => r.GetReturnableSaleAsync(15, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReturnableSaleDto
                {
                    SaleId = 15,
                    InvoiceNumber = 105,
                    CustomerId = 42,
                    CustomerName = "Ana Gomez",
                    CustomerCedula = "V-12345678",
                    IsGeneralCustomer = false,
                    HasOpenReceivable = true,
                    HadCreditReceivable = true,
                    OpenDebtUsd = 5m,
                    OriginalExchangeRate = 4000m,
                    IsDual = true,
                    PrimaryCurrencyCode = "USD",
                    SecondaryCurrencyCode = "COP",
                    LocalCurrencySymbol = "COL$",
                    IsWithinReturnWindow = true,
                    IsEligible = true,
                    CanRefundMoney = false,
                    Items =
                    {
                        new ReturnableSaleItemDto
                        {
                            OriginalOrderItemId = 901,
                            ProductId = 50,
                            ProductName = "Café Premium 500g",
                            OriginalQuantity = 2m,
                            DeliveredQuantity = 2m,
                            AvailableDeliveredQuantity = 2m,
                            TotalAvailableToReturnQuantity = 2m,
                            OriginalUnitPriceBsS = 40000m,
                            OriginalUnitPriceUsd = 10m
                        }
                    }
                });

            returns.Setup(r => r.PreviewReturnAsync(15, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SalesReturnPreviewDto
                {
                    OriginalSaleId = 15,
                    OriginalExchangeRate = 4000m,
                    TotalReturnedBsS = 40000m,
                    TotalReturnedUsd = 10m,
                    CxcDebtReducedUsd = 5m,
                    AvailableCreditBsS = 20000m,
                    AvailableCreditUsd = 5m
                });

            using var vm = new RegisterReturnViewModel(15, returns.Object, new Mock<IDialogService>().Object);
            vm.SelectedResolution = vm.ResolutionOptions.Single(o => o.ResolutionType == SalesReturnResolutionType.MerchandiseExchange);

            await vm.InitializeAsync();
            vm.Lines.Single().GoodConditionQtyText = "1";

            Assert.Equal("COL$", vm.LocalCurrencySymbol);
            Assert.Equal(SalesReturnResolutionType.MerchandiseExchange, vm.SelectedResolution?.ResolutionType);

            var storeCredit = vm.ResolutionOptions.Single(o => o.ResolutionType == SalesReturnResolutionType.StoreCredit);
            Assert.Equal("Acreditar a Saldo a Favor (COL$)", storeCredit.Label);
            Assert.Contains("Bolsillo COL$", storeCredit.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Bs.S", storeCredit.Label, StringComparison.Ordinal);
            Assert.DoesNotContain("Bs.S", storeCredit.Description, StringComparison.Ordinal);

            var exchange = vm.ResolutionOptions.Single(o => o.ResolutionType == SalesReturnResolutionType.MerchandiseExchange);
            Assert.Contains("crédito neto en COL$", exchange.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("Bs.S", exchange.Description, StringComparison.Ordinal);

            Assert.Contains("COL$", vm.OriginalRateDisplay, StringComparison.Ordinal);
            Assert.DoesNotContain("Bs.S", vm.OriginalRateDisplay, StringComparison.Ordinal);
            Assert.StartsWith("COL$ ", vm.TotalReturnedSummaryDisplay, StringComparison.Ordinal);
            Assert.StartsWith("COL$ ", vm.CxcReducedBsSDisplay, StringComparison.Ordinal);
            Assert.StartsWith("COL$ ", vm.Lines.Single().OriginalUnitPriceDisplay, StringComparison.Ordinal);
            Assert.StartsWith("COL$ ", vm.Lines.Single().LineSubtotalDisplay, StringComparison.Ordinal);
        });

    [Fact]
    public Task RegisterReturnViewModel_DefaultDualUsdVes_MatchesExistingBsSLabels()
        => RunWithMonetaryProfileAsync(DualUsdVesProfile(), async () =>
        {
            var returns = new Mock<ISalesReturnClientService>();
            returns.Setup(r => r.GetReturnableSaleAsync(15, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ReturnableSaleDto
                {
                    SaleId = 15,
                    InvoiceNumber = 105,
                    CustomerId = 42,
                    CustomerName = "María Rojas",
                    CustomerCedula = "V-18123456",
                    IsGeneralCustomer = false,
                    HasOpenReceivable = true,
                    HadCreditReceivable = true,
                    OpenDebtUsd = 5m,
                    OriginalExchangeRate = 50m,
                    IsDual = true,
                    PrimaryCurrencyCode = "USD",
                    SecondaryCurrencyCode = "VES",
                    LocalCurrencySymbol = "Bs.S",
                    IsWithinReturnWindow = true,
                    IsEligible = true,
                    CanRefundMoney = false,
                    Items =
                    {
                        new ReturnableSaleItemDto
                        {
                            OriginalOrderItemId = 901,
                            ProductId = 50,
                            ProductName = "Café Premium 500g",
                            OriginalQuantity = 2m,
                            DeliveredQuantity = 2m,
                            AvailableDeliveredQuantity = 2m,
                            TotalAvailableToReturnQuantity = 2m,
                            OriginalUnitPriceBsS = 500m,
                            OriginalUnitPriceUsd = 10m
                        }
                    }
                });

            returns.Setup(r => r.PreviewReturnAsync(15, It.IsAny<PreviewSalesReturnRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SalesReturnPreviewDto
                {
                    OriginalSaleId = 15,
                    OriginalExchangeRate = 50m,
                    TotalReturnedBsS = 500m,
                    TotalReturnedUsd = 10m,
                    CxcDebtReducedUsd = 5m,
                    AvailableCreditBsS = 250m,
                    AvailableCreditUsd = 5m
                });

            using var vm = new RegisterReturnViewModel(15, returns.Object, new Mock<IDialogService>().Object);
            await vm.InitializeAsync();
            vm.Lines.Single().GoodConditionQtyText = "1";

            Assert.Equal("Bs.S", vm.LocalCurrencySymbol);

            var storeCredit = vm.ResolutionOptions.Single(o => o.ResolutionType == SalesReturnResolutionType.StoreCredit);
            Assert.Equal("Acreditar a Saldo a Favor (Bs.S)", storeCredit.Label);
            Assert.Equal("Se abona al Bolsillo Bs.S del cliente tras liquidar cualquier deuda abierta en CxC.", storeCredit.Description);

            var exchange = vm.ResolutionOptions.Single(o => o.ResolutionType == SalesReturnResolutionType.MerchandiseExchange);
            Assert.Equal("Cambio por Mercancía", exchange.Label);
            Assert.Equal("Traslada el crédito neto en Bs.S directamente al POS para llevar otros artículos en la misma transacción.", exchange.Description);

            Assert.StartsWith("Bs.S ", vm.TotalReturnedSummaryDisplay, StringComparison.Ordinal);
            Assert.StartsWith("Bs.S ", vm.CxcReducedBsSDisplay, StringComparison.Ordinal);
            Assert.EndsWith("Bs.S", vm.OriginalRateDisplay, StringComparison.Ordinal);
        });
}
