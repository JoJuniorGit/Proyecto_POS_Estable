using CommandCenter.Tests.Fixtures;
using Core.DTOs;
using Core.Entities;
using Desktop.Client.Services;
using Desktop.Client.ViewModels;
using Moq;
using Sales.Module.Entities;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CommandCenter.Tests.Unit;

[Collection(WpfUiSerialCollection.Name)]
public class CustomerCreditWpfTests
{
    [Fact]
    public async Task CheckoutViewModel_ApplyCreditPockets_MapsCustomerCreditCurrencyAndClearsOnCustomerChange()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCheckoutPreviewAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<IEnumerable<Desktop.Client.Services.SalePaymentDto>>()))
            .ReturnsAsync((int _, decimal _, IEnumerable<Desktop.Client.Services.SalePaymentDto> p) =>
            {
                decimal paidUsd = p.Sum(x => x.Amount);
                decimal paidBsS = p.Sum(x => x.AmountBsS);
                return new CheckoutPreviewClientDto
                {
                    TotalBsS = 500m,
                    RemainingBalanceUSD = Math.Max(0m, 10m - paidUsd),
                    RemainingBalanceBsS = Math.Max(0m, 500m - paidBsS),
                    IsFullyPaid = paidUsd >= 9.99m || paidBsS >= 499.99m
                };
            });

        var credit = new Mock<ICustomerCreditClientService>();
        credit.Setup(c => c.GetCustomerBalancesAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerCreditBalancesDto
            {
                CustomerId = 42,
                IsEligible = true,
                IsDual = true,
                BalanceUsd = 4m,
                BalanceLocal = 150m
            });
        credit.Setup(c => c.GetCustomerBalancesAsync(99, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerCreditBalancesDto
            {
                CustomerId = 99,
                IsEligible = true,
                IsDual = true,
                BalanceUsd = 0m,
                BalanceLocal = 0m
            });

        var sale = new Core.DTOs.SaleDto
        {
            Id = 10,
            TotalUSD = 10m,
            TotalBsS = 500m,
            CustomerId = 42,
            CustomerName = "Maria Perez"
        };

        using var vm = new CheckoutViewModel(
            sale,
            new ObservableCollection<PaymentMethodDto>(),
            sales.Object,
            currentExchangeRate: 50m,
            customerCreditService: credit.Object);

        await (vm.PendingPreview ?? Task.CompletedTask);
        await (vm.PendingCreditBalances ?? Task.CompletedTask);

        Assert.True(vm.HasAnyAvailableCustomerCredit);
        Assert.Equal(4m, vm.AvailableCreditPocketUsd);
        Assert.Equal(150m, vm.AvailableCreditPocketLocal);

        vm.ApplyCreditUsdCommand.Execute(null);
        await (vm.PendingPreview ?? Task.CompletedTask);
        Assert.Equal(0m, vm.AvailableCreditPocketUsd);
        Assert.Contains(vm.Payments, p => p.IsCustomerCredit && p.CustomerCreditCurrency == "USD" && p.AmountUsd == 4m);

        vm.ApplyCreditLocalCommand.Execute(null);
        await (vm.PendingPreview ?? Task.CompletedTask);
        Assert.Equal(0m, vm.AvailableCreditPocketLocal);
        Assert.Contains(vm.Payments, p => p.IsCustomerCredit && p.CustomerCreditCurrency == "VES" && p.AmountBsS == 150m);

        vm.UpdateCustomer(99, "Carlos Ruiz");
        await (vm.PendingCreditBalances ?? Task.CompletedTask);
        Assert.DoesNotContain(vm.Payments, p => p.IsCustomerCredit);
    }

    [Fact]
    public async Task CreditPaymentDialogViewModel_MixedPocketsAndCash_SubmitsPaymentLines()
    {
        var sales = new Mock<ISalesService>();
        CreditPaymentRequestClientDto? capturedRequest = null;
        sales.Setup(s => s.RegisterCreditPaymentAsync(It.IsAny<CreditPaymentRequestClientDto>(), It.IsAny<CancellationToken>()))
            .Callback<CreditPaymentRequestClientDto, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(new CreditPaymentResultClientDto { PaymentId = 77, AmountUSD = 10m, AmountBsS = 500m, PaymentRate = 50m });

        var dialogs = new Mock<IDialogService>();
        var credit = new Mock<ICustomerCreditClientService>();
        credit.Setup(c => c.GetCustomerBalancesAsync(5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerCreditBalancesDto
            {
                CustomerId = 5,
                IsEligible = true,
                IsDual = true,
                BalanceUsd = 4m,
                BalanceLocal = 150m
            });

        var receivables = new[]
        {
            new CreditReceivableClientItemDto
            {
                ReceivableId = 1,
                SaleId = 20,
                CustomerId = 5,
                BalanceUSD = 10m,
                Status = "Vigente"
            }
        };
        var methods = new[]
        {
            new PaymentMethodDto { Id = 2, Name = "Pago Movil", Currency = "VES", IsActive = true, RequiresReference = true }
        };

        using var vm = new CreditPaymentDialogViewModel(
            sales.Object,
            dialogs.Object,
            customerId: 5,
            customerName: "Cliente Mixto",
            openReceivables: receivables,
            methods: methods,
            todayRate: 50m,
            customerCreditService: credit.Object);

        await (vm.PendingCreditBalances ?? Task.CompletedTask);

        vm.AddCreditUsdLineCommand.Execute(null);
        vm.AddCreditLocalLineCommand.Execute(null);

        vm.SelectedMethod = methods[0];
        vm.AmountText = "150.00";
        vm.Reference = "987654";
        vm.AddMethodMixedLineCommand.Execute(null);

        Assert.True(vm.HasMixedPaymentLines);
        Assert.Null(vm.ValidationMessage);
        Assert.Equal(10m, vm.AmountUSD);

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(capturedRequest);
        Assert.NotNull(capturedRequest!.Payments);
        Assert.Equal(3, capturedRequest.Payments!.Count);
        Assert.Equal("USD", capturedRequest.Payments[0].CustomerCreditCurrency);
        Assert.Equal("VES", capturedRequest.Payments[1].CustomerCreditCurrency);
        Assert.Equal(2, capturedRequest.Payments[2].PaymentMethodId);
        Assert.Equal("987654", capturedRequest.Payments[2].ReferenceNumber);
    }

    [Fact]
    public async Task RegisterCustomerAdvanceViewModel_FiltersGeneralCustomerAndProjectsBalance()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCustomersAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool?>()))
            .ReturnsAsync((
                new[]
                {
                    new CustomerDto { Id = 1, Name = "CLIENTE GENERAL", CedulaOrRif = "V-00000000", IsDefault = true, IsActive = true },
                    new CustomerDto { Id = 8, Name = "Ana Gomez", CedulaOrRif = "V-12345678", IsDefault = false, IsActive = true }
                },
                2));

        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new[]
            {
                new PaymentMethodDto { Id = 1, Name = "Efectivo USD", Currency = "USD", IsActive = true, IsCash = true },
                new PaymentMethodDto { Id = 2, Name = "Pago Movil", Currency = "VES", IsActive = true, RequiresReference = true }
            });

        var credit = new Mock<ICustomerCreditClientService>();
        credit.Setup(c => c.GetCustomerBalancesAsync(8, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerCreditBalancesDto
            {
                CustomerId = 8,
                IsEligible = true,
                IsDual = true,
                BalanceUsd = 10m,
                BalanceLocal = 200m,
                AdvanceExpirationDays = 30
            });
        RegisterCustomerAdvanceRequest? submitted = null;
        credit.Setup(c => c.RegisterAdvanceAsync(It.IsAny<RegisterCustomerAdvanceRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RegisterCustomerAdvanceRequest, CancellationToken>((r, _) => submitted = r)
            .ReturnsAsync(new RegisterCustomerAdvanceResultDto
            {
                Lot = new CustomerCreditLotDto { Id = 101, ReceiptNumber = "ANT-00001", Currency = "USD", CurrencyDisplay = "$", OriginalAmount = 25m }
            });

        var dialogs = new Mock<IDialogService>();
        using var vm = new RegisterCustomerAdvanceViewModel(sales.Object, payments.Object, credit.Object, dialogs.Object);
        await vm.InitializeAsync();
        Assert.Empty(vm.Customers);

        vm.CustomerSearchText = "Maria";
        await vm.SearchCustomersCommand.ExecuteAsync(null);

        Assert.Single(vm.Customers);
        Assert.Equal(8, vm.Customers[0].Id);
        vm.SelectedCustomer = vm.Customers.Single();
        await Task.Delay(50);

        vm.SelectedMethod = vm.FilteredMethods.First(m => m.Id == 1);
        vm.AmountText = "25.00";
        Assert.Equal(35m, vm.BalanceAfterSelectedPocket);

        bool closedWithSuccess = false;
        vm.RequestClose += (_, ok) => closedWithSuccess = ok;
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(submitted);
        Assert.Equal(8, submitted!.CustomerId);
        Assert.Equal(25m, submitted.Amount);
        Assert.True(closedWithSuccess);
    }

    [Fact]
    public async Task CashRefundAdvanceViewModel_TriggersRemoteAdminAuth_WhenForbiddenForCashier()
    {
        var credit = new Mock<ICustomerCreditClientService>();
        credit.SetupSequence(c => c.RefundAdvanceCashAsync(
                8,
                It.IsAny<RefundCustomerAdvanceRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CustomerAdvanceRefundAuthorizationException("Admin required", 8, "USD", 5m))
            .ReturnsAsync(new RefundCustomerAdvanceResultDto
            {
                CustomerId = 8,
                Currency = "USD",
                CurrencyDisplay = "$",
                RefundedAmount = 5m,
                AuthorizedByAdminId = 1,
                AuthorizedByAdminName = "Admin Principal"
            });

        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new[]
            {
                new PaymentMethodDto { Id = 1, Name = "Efectivo USD", Currency = "USD", IsActive = true, IsCash = true }
            });

        var dialogs = new Mock<IDialogService>();
        CustomerAdvanceRefundAuthorizationRequestContext? capturedCtx = null;
        dialogs.Setup(d => d.ShowAuthorizationWaitAsync(It.IsAny<IAuthorizationRequestContext>(), It.IsAny<Func<string, Task>>()))
            .Callback<IAuthorizationRequestContext, Func<string, Task>>((ctx, _) => capturedCtx = ctx as CustomerAdvanceRefundAuthorizationRequestContext)
            .Returns<IAuthorizationRequestContext, Func<string, Task>>(async (_, retry) =>
            {
                await retry("ADMIN-TOKEN-XYZ");
                return new AuthorizationWaitResult(AuthorizationWaitOutcome.Granted);
            });

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 3, Role = UserRole.Cashier });
        var detail = new CustomerCreditDetailDto { CustomerId = 8, CustomerName = "Ana Gomez", IsDual = true, BalanceUsd = 10m };

        var vm = new CashRefundAdvanceViewModel(credit.Object, payments.Object, dialogs.Object, session, detail, "USD");
        await vm.InitializeAsync();
        vm.AmountText = "5.00";
        vm.Reason = "Devolución solicitada por cliente";

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.NotNull(capturedCtx);
        Assert.Equal(5m, capturedCtx!.Amount);
        Assert.Equal("USD", capturedCtx.Currency);
        Assert.NotNull(vm.Result);
        Assert.Equal("Admin Principal", vm.Result!.AuthorizedByAdminName);
    }

    [Fact]
    public async Task CreditReceivablesViewModel_AdvancesTabAndSettings_UpdateCorrectly()
    {
        var sales = new Mock<ISalesService>();
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetAllMethodsAsync()).ReturnsAsync(Array.Empty<PaymentMethodDto>());
        var dialogs = new Mock<IDialogService>();
        var credit = new Mock<ICustomerCreditClientService>();

        credit.Setup(c => c.GetCustomerCreditsAsync(It.IsAny<CustomerCreditFilterDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomerCreditSummaryListDto
            {
                TotalCount = 1,
                Page = 1,
                PageSize = 25,
                Kpis = new CustomerCreditKpiDto { TotalUsdActive = 40m, TotalLocalActive = 500m, CustomersWithBalanceCount = 1, AdvanceExpirationDays = 15, IsDual = true },
                Items = new List<CustomerCreditSummaryItemDto>
                {
                    new() { CustomerId = 8, CustomerName = "Ana Gomez", BalanceUsd = 40m, BalanceLocal = 500m, ActiveLotCount = 2 }
                }
            });

        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });

        using var vm = new CreditReceivablesViewModel(sales.Object, payments.Object, dialogs.Object, session, credit.Object);
        Assert.True(vm.IsPendingSelected);

        await vm.SelectAdvancesCommand.ExecuteAsync(null);

        Assert.True(vm.IsAdvancesSelected);
        Assert.False(vm.IsPendingSelected);
        Assert.False(vm.IsPaidSelected);
        Assert.Single(vm.CustomerAdvances);
        Assert.Equal("15 días", vm.AdvancesExpirationPolicyLabel);

        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.GetCurrencyFormatAsync()).ReturnsAsync("Venezuelan");
        settings.Setup(s => s.GetTimeZoneAsync()).ReturnsAsync("America/Caracas");
        settings.Setup(s => s.GetAllowNegativeStockAsync()).ReturnsAsync(false);
        settings.Setup(s => s.GetPricingPoliciesAsync()).ReturnsAsync(new PricingPoliciesDto());
        settings.Setup(s => s.GetCashAdvanceCommissionAsync()).ReturnsAsync(new CashAdvanceCommissionSettingsDto());
        settings.Setup(s => s.GetAdvanceExpirationDaysAsync()).ReturnsAsync(30);
        settings.Setup(s => s.SetAdvanceExpirationDaysAsync(45)).ReturnsAsync(45);

        using var settingsVm = new SettingsViewModel(payments.Object, settings.Object, session, dialogs.Object);

        await settingsVm.EnsureLoadedAsync();
        Assert.Equal(30, settingsVm.AdvanceExpirationDays);

        settingsVm.AdvanceExpirationDaysText = "45";
        await settingsVm.SaveAdvanceExpirationDaysCommand.ExecuteAsync(null);
        Assert.Equal(45, settingsVm.AdvanceExpirationDays);
    }

    [Fact]
    [Trait("Lane", "WpfUi")]
    public async Task CreditReceivablesView_InitializeComponent_ResolvesAllStaticResourcesWithoutCrash()
    {
        Exception? failure = null;
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current == null)
                {
                    var app = new Desktop.Client.App
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    app.InitializeComponent();
                }

                _ = new Desktop.Client.Views.CreditReceivablesView();
                _ = new Desktop.Client.Views.CreditReceivablesPaidView();
                _ = new Desktop.Client.Views.CreditReceivablesAdvancesView();
                _ = new Desktop.Client.Views.CashDrawerView();

                var advVm = new RegisterCustomerAdvanceViewModel(
                    new Mock<ISalesService>().Object,
                    new Mock<IPaymentService>().Object,
                    new Mock<ICustomerCreditClientService>().Object,
                    new Mock<IDialogService>().Object);
                var advDialog = new Desktop.Client.Views.RegisterCustomerAdvanceDialog(advVm);
                try
                {
                    advVm.AmountText = "1000";
                    Assert.True(advVm.HasPositiveAmount);
                    Assert.Contains("1", advVm.KpiAdvanceAmountDisplay);
                    Assert.Contains("1", advVm.BalanceAfterDisplay);
                    Assert.Equal("—", advVm.KpiBalanceBeforeDisplay);
                    Assert.False(advVm.IsCustomerDropdownOpen);
                    advVm.CustomerSearchText = "Maria";
                    Assert.True(advVm.HasSearchText);
                    Assert.False(advVm.IsCustomerDropdownOpen);
                    advVm.SelectCustomerCommand.Execute(new CustomerDto { Id = 42, Name = "Maria Perez", CedulaOrRif = "V-12345678", IsActive = true });
                    Assert.True(advVm.HasSelectedCustomer);
                    Assert.False(advVm.IsCustomerDropdownOpen);
                    advVm.ClearSelectedCustomerCommand.Execute(null);
                    Assert.False(advVm.HasSelectedCustomer);
                    Assert.False(advVm.IsCustomerDropdownOpen);
                    advVm.ClearSearchCommand.Execute(null);
                    Assert.False(advVm.HasSearchText);
                    Assert.False(advVm.IsCustomerDropdownOpen);
                }
                finally
                {
                    advDialog.Close();
                    advVm.Dispose();
                    advVm.Dispose();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                WpfStaHelper.ShutdownDetachedDispatcher();
                done.SetResult();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task;
        Assert.Null(failure);
    }

    [Fact]
    public async Task RegisterCustomerAdvanceViewModel_OnlyOpensDropdownWithNonEmptySearch()
    {
        var sales = new Mock<ISalesService>();
        sales.Setup(s => s.GetCustomersAsync("Maria", 1, 30, false, true))
            .ReturnsAsync((new List<CustomerDto>
            {
                new() { Id = 42, Name = "Maria Perez", CedulaOrRif = "V-12345678", IsActive = true }
            }, 1));

        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync())
            .ReturnsAsync(new List<PaymentMethodDto>());

        using var vm = new RegisterCustomerAdvanceViewModel(
            sales.Object,
            payments.Object,
            new Mock<ICustomerCreditClientService>().Object,
            new Mock<IDialogService>().Object);

        await vm.InitializeAsync();
        Assert.Empty(vm.Customers);
        Assert.False(vm.IsCustomerDropdownOpen);
        sales.Verify(s => s.GetCustomersAsync(It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool?>()), Times.Never);

        vm.CustomerSearchText = "Maria";
        await vm.SearchCustomersCommand.ExecuteAsync(null);
        Assert.Single(vm.Customers);
        Assert.True(vm.IsCustomerDropdownOpen);

        vm.ClearSearchCommand.Execute(null);
        Assert.Empty(vm.Customers);
        Assert.False(vm.IsCustomerDropdownOpen);
    }

    [Fact]
    public async Task CashRefundAdvanceViewModel_DualPocketLabels_AreDynamicAndNeverDuplicateSymbol()
    {
        var detail = new CustomerCreditDetailDto
        {
            CustomerId = 8,
            CustomerName = "Ana Gomez",
            CedulaOrRif = "V-12345678",
            IsDual = true,
            LocalCurrencyCode = "VES",
            LocalCurrencySymbol = "Bs.S",
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            BalanceLocal = 2462.64m,
            BalanceUsd = 10m
        };

        var vm = await CreateCashRefundVmAsync(detail);

        Assert.Equal(2, vm.CurrencyOptions.Count);
        Assert.Equal("Bolsillo Local (Bs.S)", vm.CurrencyOptions[0].Label);
        Assert.Equal("Bolsillo USD ($)", vm.CurrencyOptions[1].Label);
        Assert.DoesNotContain(vm.CurrencyOptions, option => option.Label.Contains("Bs.S (Bs.S)", StringComparison.Ordinal));
        Assert.Equal("VES", vm.SelectedCurrency!.Code);
    }

    [Fact]
    public async Task CashRefundAdvanceViewModel_MultiCurrencyLocalPocket_UsesLocalCodeAndSymbol()
    {
        var detail = new CustomerCreditDetailDto
        {
            CustomerId = 8,
            CustomerName = "Ana Gomez",
            IsDual = true,
            LocalCurrencyCode = "COP",
            LocalCurrencySymbol = "$",
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            BalanceLocal = 100m,
            BalanceUsd = 10m
        };

        var vm = await CreateCashRefundVmAsync(detail);

        Assert.Equal("Bolsillo Local ($)", vm.CurrencyOptions[0].Label);
        Assert.Equal("COP", vm.SelectedCurrency!.Code);
        Assert.Equal(100m, vm.AvailablePocketBalance);
    }

    [Fact]
    public async Task CashRefundAdvanceViewModel_LiveRemainingAndAmountPill_TrackParsedAmount()
    {
        var detail = new CustomerCreditDetailDto
        {
            CustomerId = 8,
            CustomerName = "Ana Gomez",
            IsDual = true,
            LocalCurrencyCode = "VES",
            LocalCurrencySymbol = "Bs.S",
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            BalanceLocal = 2462.64m,
            BalanceUsd = 10m
        };

        var vm = await CreateCashRefundVmAsync(
            detail,
            methods: new[] { new PaymentMethodDto { Id = 2, Name = "Efectivo Bs.S", Currency = "VES", IsActive = true, IsCash = true } });

        Assert.Equal(2462.64m, vm.AvailablePocketBalance);

        vm.AmountText = "500";
        Assert.Equal(1962.64m, vm.RemainingPocketBalance);
        Assert.Equal("Valid", vm.RemainingPocketState);
        Assert.Equal("Valid", vm.AmountPillState);

        vm.AmountText = "2.462,64";
        Assert.Equal(2462.64m, vm.ParsedAmount);
        Assert.Equal("Valid", vm.AmountPillState);

        vm.AmountText = "3000";
        Assert.Equal(-537.36m, vm.RemainingPocketBalance);
        Assert.Equal("Exceeds", vm.AmountPillState);
        Assert.Equal("Exceeds", vm.RemainingPocketState);
        Assert.Equal("Error", vm.FooterStatusState);
        Assert.Contains("supera el saldo disponible", vm.FooterStatusText);
    }

    [Fact]
    public async Task CashRefundAdvanceViewModel_ReasonHint_TracksTrimmedLengthAndState()
    {
        var detail = new CustomerCreditDetailDto
        {
            CustomerId = 8,
            CustomerName = "Ana Gomez",
            IsDual = true,
            BalanceLocal = 1000m
        };

        var vm = await CreateCashRefundVmAsync(detail);

        vm.Reason = string.Empty;
        Assert.Equal("0 / 5 mín.", vm.ReasonLengthHint);
        Assert.Equal("Empty", vm.ReasonHintState);

        vm.Reason = "abc";
        Assert.Equal("3 / 5 mín.", vm.ReasonLengthHint);
        Assert.Equal("BelowMinimum", vm.ReasonHintState);

        vm.Reason = "abcde";
        Assert.Equal("✓ 5 caracteres", vm.ReasonLengthHint);
        Assert.Equal("Valid", vm.ReasonHintState);
    }

    [Fact]
    public async Task CashRefundAdvanceViewModel_FooterStatus_GuidesThenReadyForValidForm()
    {
        var detail = new CustomerCreditDetailDto
        {
            CustomerId = 8,
            CustomerName = "Ana Gomez",
            IsDual = true,
            LocalCurrencyCode = "VES",
            LocalCurrencySymbol = "Bs.S",
            PrimaryCurrencyCode = "USD",
            PrimaryCurrencySymbol = "$",
            BalanceLocal = 1000m,
            BalanceUsd = 10m
        };

        var vm = await CreateCashRefundVmAsync(
            detail,
            methods: new[] { new PaymentMethodDto { Id = 2, Name = "Efectivo Bs.S", Currency = "VES", IsActive = true, IsCash = true } });

        vm.Reason = "abcde";
        Assert.Equal("Guide", vm.FooterStatusState);
        Assert.Equal("Ingrese un monto mayor a cero y el motivo.", vm.FooterStatusText);

        vm.AmountText = "500";
        Assert.Equal("Ready", vm.FooterStatusState);
        Assert.Equal("Listo para confirmar egreso", vm.FooterStatusText);

        vm.Reason = "abcd";
        Assert.Equal("Guide", vm.FooterStatusState);
        Assert.Equal("Ingrese un motivo obligatorio (mínimo 5 caracteres).", vm.FooterStatusText);
    }

    private static async Task<CashRefundAdvanceViewModel> CreateCashRefundVmAsync(
        CustomerCreditDetailDto detail,
        string? initialCurrency = null,
        params PaymentMethodDto[] methods)
    {
        var credit = new Mock<ICustomerCreditClientService>();
        var payments = new Mock<IPaymentService>();
        payments.Setup(p => p.GetActiveMethodsAsync()).ReturnsAsync(methods);
        var dialogService = new Mock<IDialogService>();
        var session = new UserSession();
        session.SetUser(new UserDto { Id = 1, Role = UserRole.Admin });

        var vm = new CashRefundAdvanceViewModel(
            credit.Object,
            payments.Object,
            dialogService.Object,
            session,
            detail,
            initialCurrency);
        await vm.InitializeAsync();
        return vm;
    }
}
