using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Core.DTOs;
using Core.Helpers;
using Desktop.Client.Helpers;
using Desktop.Client.Messages;
using Desktop.Client.Services;

namespace Desktop.Client.ViewModels;

public partial class CheckoutViewModel
{
    private readonly PendingExchangeContext? _exchangeContext;
    private readonly ISalesReturnClientService? _salesReturnService;
    private static readonly TimeSpan ExchangeReconciliationClockSkew = TimeSpan.FromSeconds(5);
    private const decimal ExchangeMinorToleranceLocal = 0.01m;
    private const decimal ExchangeCashBsSToleranceLocal = 1.00m;

    public PendingExchangeContext? ExchangeContext => _exchangeContext;
    public bool IsExchangeMode => _exchangeContext != null;

    public SalesReturnResultDto? ExchangeResult { get; private set; }

    public decimal ExchangeCreditTotalBsS => _exchangeContext?.AvailableCreditBsS ?? 0m;

    public decimal ExchangeCreditAppliedLocal => IsExchangeMode
        ? Math.Min(TotalAmountLocal, ExchangeCreditTotalBsS)
        : 0m;

    public decimal ExchangeNetDifferenceLocal => IsExchangeMode
        ? Math.Max(0m, PricingCalculator.RoundToDigital(TotalAmountLocal - ExchangeCreditTotalBsS))
        : TotalAmountLocal;

    public decimal ExchangeSurplusToWalletLocal => IsExchangeMode
        ? Math.Max(0m, PricingCalculator.RoundToDigital(ExchangeCreditTotalBsS - TotalAmountLocal))
        : 0m;

    public bool IsExchangeExactOrSurplus => IsExchangeMode && TotalAmountLocal <= ExchangeCreditTotalBsS + 0.01m;
    public bool HasExchangeDifferenceToPay => IsExchangeMode && ExchangeNetDifferenceLocal > 0.01m;
    public bool HasExchangeSurplusToWallet => IsExchangeMode && ExchangeSurplusToWalletLocal > 0.01m;
    public bool ExchangeSurplusBlockedByGeneralCustomer => HasExchangeSurplusToWallet && IsDefaultCustomer;

    public string ExchangeBannerTitle => IsExchangeMode
        ? $"Cambio por Mercancía · {_exchangeContext!.InvoiceLabel}"
        : string.Empty;

    public string ExchangeCreditTotalDisplay => $"Bs.S {ExchangeCreditTotalBsS:N2}";
    public string ExchangeNetDifferenceDisplay => $"Bs.S {ExchangeNetDifferenceLocal:N2}";
    public string ExchangeSurplusDisplay => $"Bs.S {ExchangeSurplusToWalletLocal:N2}";

    public string ExchangeOutcomeSummary
    {
        get
        {
            if (!IsExchangeMode) return string.Empty;
            if (HasExchangeSurplusToWallet)
            {
                return ExchangeSurplusBlockedByGeneralCustomer
                    ? $"Excedente Bs.S {ExchangeSurplusToWalletLocal:N2} requiere asignar un cliente registrado (CLIENTE GENERAL bloqueado)."
                    : $"Nuevo carrito cubierto al 100%. Excedente Bs.S {ExchangeSurplusToWalletLocal:N2} se depositará al Bolsillo Bs.S.";
            }
            if (!HasExchangeDifferenceToPay)
            {
                return "Cambio exacto al 100%: no genera ingreso ni vuelto en caja.";
            }
            return $"El crédito cubre Bs.S {ExchangeCreditAppliedLocal:N2}. Diferencia comercial a cobrar: Bs.S {ExchangeNetDifferenceLocal:N2}.";
        }
    }

    private decimal ComputeExchangeRemainingLocal()
    {
        decimal required = ExchangeNetDifferenceLocal;
        decimal remaining = Math.Max(0m, PricingCalculator.RoundToDigital(required - PaidAmountLocal));
        if (remaining > 0m && IsExchangeMode && ComputeExchangeIsFullLiquidation())
        {
            // Perdón físico Bs.S aceptado por el servidor: no mostrar saldo rojo junto al CTA.
            return 0m;
        }

        return remaining;
    }

    private decimal PhysicalBsSCashPaidLocal()
    {
        decimal total = 0m;
        foreach (var payment in Payments)
        {
            if (payment.IsCustomerCredit || payment.AmountBsS <= 0m || !payment.IsCash)
            {
                continue;
            }

            var method = AvailableMethods.FirstOrDefault(m => m.Id == payment.Dto.PaymentMethodId);
            if (method == null)
            {
                continue;
            }

            string currency = ChangeDistributionViewModel.ResolveMethodCurrencyCode(method, payment.MethodName);
            if (ChangeDistributionViewModel.IsLocalCurrencyCode(currency))
            {
                total = PricingCalculator.RoundToDigital(total + payment.AmountBsS);
            }
        }

        return total;
    }

    private decimal ComputeExchangeRemainingUsd()
    {
        decimal remLocal = ComputeExchangeRemainingLocal();
        return PricingCalculator.ToUSD(remLocal, ResolvePreviewRate());
    }

    private bool ComputeExchangeHasChange() => IsExchangeMode && PaidAmountLocal > ExchangeNetDifferenceLocal + 0.01m;

    private decimal ComputeExchangeChangeLocal() =>
        ComputeExchangeHasChange() ? PricingCalculator.RoundToDigital(PaidAmountLocal - ExchangeNetDifferenceLocal) : 0m;

    private bool ComputeExchangeIsFullLiquidation()
    {
        if (!IsExchangeMode) return false;
        if (ExchangeSurplusBlockedByGeneralCustomer) return false;
        if (!HasExchangeDifferenceToPay)
        {
            return PaidAmountLocal <= 0.01m;
        }

        decimal shortfall = PricingCalculator.RoundToDigital(ExchangeNetDifferenceLocal - PaidAmountLocal);
        if (shortfall <= 0m)
        {
            return true;
        }

        decimal physicalCashPaid = PhysicalBsSCashPaidLocal();
        if (physicalCashPaid <= 0m)
        {
            // Sin efectivo físico Bs.S: solo el redondeo mínimo de un centavo.
            return shortfall <= ExchangeMinorToleranceLocal;
        }

        return shortfall <= Math.Min(ExchangeCashBsSToleranceLocal, physicalCashPaid);
    }

    private async Task FinalizeExchangeSaleAsync()
    {
        if (_exchangeContext == null || _salesReturnService == null)
        {
            throw new InvalidOperationException("El servicio de devoluciones no está disponible para finalizar el cambio.");
        }

        if (ExchangeSurplusBlockedByGeneralCustomer)
        {
            ShowWarning(
                "Cliente Requerido",
                "CLIENTE GENERAL no puede generar Saldo a Favor por excedente de cambio. Seleccione o registre un cliente para continuar.");
            return;
        }

        var exchangeItems = (_sale.Items ?? new List<SaleItemDto>())
            .Select(i => new ReturnExchangeCartItemRequest
            {
                ProductId = i.ProductId,
                Quantity = i.Quantity,
                IsCustomPrice = i.IsCustomPrice,
                CustomUnitPriceUsd = i.IsCustomPrice ? i.UnitPrice : null,
                CustomUnitPriceLocal = i.IsCustomPrice ? i.UnitPriceBsS : null
            })
            .ToList();

        var exchangePayments = Payments
            .Where(p => p.AmountBsS > 0m || p.AmountUsd > 0m)
            .Select(p => new ReturnExchangePaymentRequest
            {
                PaymentMethodId = p.Dto.PaymentMethodId,
                Amount = p.Dto.Amount,
                AmountLocal = p.Dto.AmountBsS,
                Reference = p.Dto.ReferenceNumber,
                CustomerCreditCurrency = p.Dto.CustomerCreditCurrency
            })
            .ToList();

        var request = new CreateSalesReturnRequest
        {
            ResolutionType = SalesReturnResolutionType.MerchandiseExchange,
            ReasonCategory = _exchangeContext.ReasonCategory,
            Notes = _exchangeContext.Notes,
            ReassignCustomerId = HasRegisteredCustomer ? _sale.CustomerId : _exchangeContext.ReassignCustomerId,
            Items = _exchangeContext.ReturnItems,
            ExchangeOrder = new ReturnExchangeOrderRequest
            {
                PriceListType = _sale.PriceListType ?? "Retail",
                IsPendingPickup = IsPendingPickup,
                Items = exchangeItems,
                Payments = exchangePayments
            }
        };

        // The return + exchange is one financial operation: freeze the key before the first POST and
        // reuse it on the authorized retry and on an uncertain-outcome reconciliation.
        string exchangeSignature = IdempotentAttemptSignature.Build(new
        {
            OriginalSaleId = _exchangeContext.OriginalSaleId,
            _exchangeContext.ReasonCategory,
            _exchangeContext.Notes,
            ReassignCustomerId = request.ReassignCustomerId,
            ReturnItems = request.Items,
            Exchange = request.ExchangeOrder
        });
        string? previousAttemptKey = _attemptKey.CurrentKey;
        request.IdempotencyKey = _attemptKey.GetOrCreate(exchangeSignature);
        if (!string.Equals(previousAttemptKey, request.IdempotencyKey, StringComparison.Ordinal))
        {
            // S5 (#7): a retry that reuses the frozen key keeps the original attempt start;
            // the small skew margin absorbs client/server clock drift for the timestamp guard.
            _exchangeAttemptStartedUtc = DateTime.UtcNow - ExchangeReconciliationClockSkew;
        }
        _lastExchangeRequest = request;
        _attemptSignature = exchangeSignature;

        try
        {
            var result = await _salesReturnService.ExecuteReturnAsync(
                _exchangeContext.OriginalSaleId,
                request,
                authorizationToken: null,
                claimContext: _exchangeContext.ClaimContext,
                cancellationToken: _cts?.Token ?? default);

            CompleteExchangeClose(result);
        }
        catch (SalesReturnAuthorizationException authEx)
        {
            if (_dialogService == null)
            {
                ShowError("Autorización Requerida", authEx.Message);
                return;
            }

            var authContext = new SalesReturnAuthorizationRequestContext
            {
                SaleId = authEx.SaleId,
                ResolutionType = authEx.ResolutionType,
                TotalReturnedBsS = authEx.TotalReturnedBsS > 0m ? authEx.TotalReturnedBsS : _exchangeContext.TotalReturnedBsS,
                CustomerId = authEx.CustomerId,
                CustomerName = HasRegisteredCustomer ? _sale.CustomerName : _exchangeContext.CustomerName,
                ReturnLines = request.Items
                    .Select(line => new SalesReturnLineClientContext(
                        line.OriginalOrderItemId,
                        line.GoodConditionQty,
                        line.DamagedMermaQty,
                        line.CustodyReleasedQty))
                    .ToList(),
                ExchangePriceListType = request.ExchangeOrder?.PriceListType,
                ExchangeCustomPrices = request.ExchangeOrder?.Items
                    .Where(item => item.IsCustomPrice || item.CustomUnitPriceUsd.HasValue || item.CustomUnitPriceLocal.HasValue || item.CustomUnitPrice.HasValue)
                    .Select(item => new SalesReturnExchangeCustomPriceClientContext(
                        item.ProductId,
                        item.Quantity,
                        item.CustomUnitPriceUsd ?? item.CustomUnitPrice,
                        item.CustomUnitPriceLocal))
                    .ToList(),
                Terminal = Environment.MachineName
            };

            SalesReturnResultDto? authorizedResult = null;
            var waitResult = await _dialogService.ShowAuthorizationWaitAsync(authContext, async token =>
            {
                authorizedResult = await _salesReturnService.ExecuteReturnAsync(
                    _exchangeContext.OriginalSaleId,
                    request,
                    authorizationToken: token,
                    claimContext: _exchangeContext.ClaimContext,
                    cancellationToken: _cts?.Token ?? default);
            });

            if (waitResult?.Outcome == AuthorizationWaitOutcome.Granted && authorizedResult != null)
            {
                CompleteExchangeClose(authorizedResult);
                return;
            }

            string errMsg = waitResult?.Outcome switch
            {
                AuthorizationWaitOutcome.Rejected => string.IsNullOrWhiteSpace(waitResult.RejectionReason)
                    ? AuthorizationWaitViewModel.RejectedMessage
                    : $"{AuthorizationWaitViewModel.RejectedMessage} {waitResult.RejectionReason}",
                AuthorizationWaitOutcome.Expired => AuthorizationWaitViewModel.ExpiredMessage,
                AuthorizationWaitOutcome.Failed => waitResult.Message ?? "No se pudo completar la autorización.",
                _ => "Autorización de Supervisor requerida para completar el cambio."
            };
            ShowWarning("Autorización de Devolución", errMsg);
        }
    }

    private void CompleteExchangeClose(SalesReturnResultDto result)
    {
        ExchangeResult = result;
        _attemptKey.Reset();
        _attemptSignature = null;
        _exchangeAttemptStartedUtc = default;
        CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(this);
        _dialogService?.CloseCurrentModal(result);
    }

    private void NotifyExchangeProperties()
    {
        OnPropertyChanged(nameof(IsExchangeMode));
        OnPropertyChanged(nameof(ExchangeCreditTotalBsS));
        OnPropertyChanged(nameof(ExchangeCreditAppliedLocal));
        OnPropertyChanged(nameof(ExchangeNetDifferenceLocal));
        OnPropertyChanged(nameof(ExchangeSurplusToWalletLocal));
        OnPropertyChanged(nameof(IsExchangeExactOrSurplus));
        OnPropertyChanged(nameof(HasExchangeDifferenceToPay));
        OnPropertyChanged(nameof(HasExchangeSurplusToWallet));
        OnPropertyChanged(nameof(ExchangeSurplusBlockedByGeneralCustomer));
        OnPropertyChanged(nameof(ExchangeBannerTitle));
        OnPropertyChanged(nameof(ExchangeCreditTotalDisplay));
        OnPropertyChanged(nameof(ExchangeNetDifferenceDisplay));
        OnPropertyChanged(nameof(ExchangeSurplusDisplay));
        OnPropertyChanged(nameof(ExchangeOutcomeSummary));
        OnPropertyChanged(nameof(CheckoutTitle));
    }
}
