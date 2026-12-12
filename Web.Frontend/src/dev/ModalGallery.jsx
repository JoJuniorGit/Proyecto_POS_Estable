import { AuthProvider } from '../context/AuthContext';
import { ExchangeRateProvider } from '../context/ExchangeRateContext';
import { CurrencyFormatProvider } from '../context/CurrencyFormatContext';
import { MonetaryProfileProvider } from '../context/MonetaryProfileContext';
import { ExchangeReturnProvider } from '../context/ExchangeReturnContext';
import { CartProvider } from '../context/CartContext';
import { AuthorizationProvider } from '../components/authorization/AuthorizationProvider';
import CheckoutModal from '../components/checkout/CheckoutModal';
import SuccessScreen from '../components/checkout/SuccessScreen';
import CustomerModal from '../components/pos/CustomerModal';
import HoldSaleModal from '../components/pos/HoldSaleModal';
import ManualPriceModal from '../components/pos/ManualPriceModal';
import BarcodeScannerModal from '../components/pos/BarcodeScannerModal';
import VariantSelectorModal from '../components/pos/VariantSelectorModal';
import SaleRecoveryModal from '../components/pos/SaleRecoveryModal';
import AuthorizationWaitModal from '../components/authorization/AuthorizationWaitModal';
import ConfirmModal from '../components/ui/ConfirmModal';
import PartialDeliveryModal from '../components/pending/PartialDeliveryModal';
import OrderDetailModal from '../components/shared/OrderDetailModal';
import EditSaleModal from '../components/pos/EditSaleModal';
import RegisterReturnModal from '../components/returns/RegisterReturnModal';
import ReturnTicketModal from '../components/returns/ReturnTicketModal';
import CreditPaymentModal from '../components/credit/CreditPaymentModal';
import CreditReturnModal from '../components/credit/CreditReturnModal';
import CreditStatementModal from '../components/credit/CreditStatementModal';
import RegisterAdvanceModal from '../components/credit/RegisterAdvanceModal';
import AdvanceCashRefundModal from '../components/credit/AdvanceCashRefundModal';
import AdvanceTicketModal from '../components/credit/AdvanceTicketModal';
import CashDrawerOpenModal from '../components/register/CashDrawerOpenModal';
import CashDrawerCloseModal from '../components/register/CashDrawerCloseModal';
import CashInModal from '../components/register/CashInModal';
import CashOutModal from '../components/register/CashOutModal';
import CashAdvanceModal from '../components/register/CashAdvanceModal';
import PettyCashExpenseModal from '../components/register/PettyCashExpenseModal';
import PettyCashCancelModal from '../components/register/PettyCashCancelModal';
import ProductPickerModal from '../components/stockcount/ProductPickerModal';
import { PromotionModal } from '../pages/InventoryHealthPage';
import { AUTHORIZATION_PHASES } from '../services/authorizationFlow';
import {
  adminUser,
  advanceTicket,
  creditDetail,
  creditStatement,
  customer,
  orderDetail,
  parentProduct,
  partialDeliveryPickup,
  pettyCashExpense,
  physicalMethods,
  product,
  receivable,
  returnTicket,
  sale,
} from './modalGalleryFixtures';

const noop = () => {};

// The shared fixture predates the 8.212 physical-balance DTO. Normalize it here so the cash
// modals receive the same funded, dispensable shape the real endpoint returns.
const cashPhysicalMethods = physicalMethods.map((method) => {
  const isUsd = method.currency === 'USD';
  return {
    ...method,
    currencyCode: isUsd ? 'USD' : 'VES',
    currencySymbol: isUsd ? '$' : 'Bs.S',
    currentBalance: isUsd ? method.amountUsd : method.amountBsS,
    isActive: true,
    canDispense: true,
  };
});

const categories = [
  { id: 1, name: 'Alimentos', parentCategoryId: null, depth: 0, path: 'Alimentos' },
  { id: 2, name: 'Lácteos', parentCategoryId: 1, depth: 1, path: 'Alimentos > Lácteos' },
  { id: 3, name: 'Bebidas', parentCategoryId: null, depth: 0, path: 'Bebidas' },
];

function renderModal(slug) {
  switch (slug) {
    case 'checkout':
      return <CheckoutModal isOpen onClose={noop} onSuccess={noop} overrideSale={sale} />;
    case 'customer':
      return <CustomerModal isOpen onClose={noop} onSelectCustomer={noop} />;
    case 'hold-sale':
      return (
        <HoldSaleModal
          isOpen
          onClose={noop}
          saleId={sale.id}
          currentCustomer={customer}
          saleTotalUSD={sale.totalUSD}
          saleTotalBsS={sale.totalBsS}
          exchangeRate={50}
          onSuccess={noop}
        />
      );
    case 'manual-price':
      return (
        <ManualPriceModal
          isOpen
          onClose={noop}
          currentSale={sale}
          ensureSale={() => Promise.resolve(sale)}
          exchangeRate={50}
          initialProduct={product}
          onSaleUpdated={noop}
        />
      );
    case 'variant-selector':
      return (
        <VariantSelectorModal
          isOpen
          onClose={noop}
          parentProduct={parentProduct}
          onSelectVariant={noop}
          exchangeRate={50}
        />
      );
    case 'barcode-scanner':
      return (
        <BarcodeScannerModal
          isOpen
          onClose={noop}
          onCodeScanned={noop}
          resolveProduct={() => product}
        />
      );
    case 'sale-recovery':
      return (
        <SaleRecoveryModal
          isOpen
          recovery={{ customerName: 'María Rodríguez', itemCount: 2, totalUSD: 4.3 }}
          onRecover={noop}
          onDiscard={noop}
        />
      );
    case 'success-screen':
      return <SuccessScreen invoiceNumber={42} onClose={noop} />;
    case 'authorization-wait':
      return (
        <AuthorizationWaitModal
          isOpen
          phase={AUTHORIZATION_PHASES.WAITING}
          context={{
            actionType: 'ManualPriceOverride',
            saleId: 101,
            productName: 'Harina PAN 1kg',
            quantity: 2,
            sku: 'HAR-001',
            basePriceUsd: 1.5,
            basePriceLocal: 75,
            newPriceUsd: 3.5,
            newPriceLocal: 175,
            exchangeRate: 50,
            customUnitPriceUsd: 3.5,
            customUnitPriceLocal: 175,
            terminal: 'Caja-01',
          }}
          remainingSeconds={78}
          onCancel={noop}
          onRetry={noop}
          onRetryExecution={noop}
          onOpenLocalForm={noop}
          onCloseLocalForm={noop}
          onLocalSubmit={noop}
        />
      );
    case 'confirm':
      return (
        <ConfirmModal
          isOpen
          onClose={noop}
          onConfirm={noop}
          title="Anular venta"
          message="¿Está seguro de anular esta venta? Esta acción no se puede deshacer."
          confirmText="Anular venta"
          variant="danger"
        />
      );
    case 'partial-delivery':
      return <PartialDeliveryModal pickup={partialDeliveryPickup} onClose={noop} onConfirm={noop} onRejected={noop} />;
    case 'order-detail':
      return <OrderDetailModal isOpen onClose={noop} detail={orderDetail} />;
    case 'edit-sale':
      return <EditSaleModal isOpen onClose={noop} sale={sale} exchangeRate={50} onSuccess={noop} />;
    case 'register-return':
      return <RegisterReturnModal isOpen onClose={noop} saleId={1} onCompleted={noop} />;
    case 'return-ticket':
      return <ReturnTicketModal isOpen onClose={noop} ticket={returnTicket} />;
    case 'credit-payment':
      return (
        <CreditPaymentModal
          isOpen
          onClose={noop}
          customerId={receivable.customerId}
          customerName={receivable.customerName}
          customerDocument={receivable.customerCedulaOrRif}
          todayRate={50}
          onSuccess={noop}
          onViewOrderDetail={noop}
        />
      );
    case 'credit-return':
      return <CreditReturnModal isOpen onClose={noop} row={receivable} onSuccess={noop} />;
    case 'credit-statement':
      return (
        <CreditStatementModal
          isOpen
          onClose={noop}
          customerId={creditStatement.profile.customerId}
          customerName={creditStatement.profile.customerName}
        />
      );
    case 'register-advance':
      return <RegisterAdvanceModal isOpen onClose={noop} preselectedCustomer={customer} onSuccess={noop} />;
    case 'advance-refund':
      return <AdvanceCashRefundModal isOpen onClose={noop} detail={creditDetail} isAdmin onSuccess={noop} />;
    case 'advance-ticket':
      return <AdvanceTicketModal isOpen onClose={noop} ticket={advanceTicket} />;
    case 'cash-drawer-open':
      return <CashDrawerOpenModal isOpen onClose={noop} exchangeRate={50} onSuccess={noop} />;
    case 'cash-drawer-close':
      return (
        <CashDrawerCloseModal
          isOpen
          onClose={noop}
          exchangeRate={50}
          expectedCashBsS={7500}
          expectedCashUsd={100}
          physicalMethodBalances={cashPhysicalMethods}
          role="Admin"
          onSuccess={noop}
        />
      );
    case 'cash-in':
      return (
        <CashInModal
          isOpen
          onClose={noop}
          sessionId={1}
          exchangeRate={50}
          user={adminUser}
          onSuccess={noop}
        />
      );
    case 'cash-out':
      return (
        <CashOutModal
          isOpen
          onClose={noop}
          sessionId={1}
          availableCashBsS={7500}
          exchangeRate={50}
          user={adminUser}
          onSuccess={noop}
        />
      );
    case 'cash-advance':
      return (
        <CashAdvanceModal
          isOpen
          onClose={noop}
          sessionId={1}
          availableCashBsS={7500}
          exchangeRate={50}
          user={adminUser}
          physicalMethodBalances={cashPhysicalMethods}
          onSuccess={noop}
        />
      );
    case 'petty-cash-expense':
      return (
        <PettyCashExpenseModal
          isOpen
          onClose={noop}
          sessionId={1}
          exchangeRate={50}
          role="Admin"
          onSuccess={noop}
        />
      );
    case 'petty-cash-cancel':
      return (
        <PettyCashCancelModal
          isOpen
          onClose={noop}
          expense={pettyCashExpense}
          role="Admin"
          onSuccess={noop}
        />
      );
    case 'product-picker':
      return (
        <ProductPickerModal
          isOpen
          categories={categories}
          selectedProducts={[]}
          onClose={noop}
          onConfirm={noop}
        />
      );
    case 'inventory-promotion':
      return (
        <PromotionModal
          selection={{ productIds: [1, 2], totalCount: 2, truncated: false }}
          percentage={10}
          onPercentageChange={noop}
          onClose={noop}
          onApply={noop}
          applying={false}
          error={null}
        />
      );
    default:
      return (
        <div className="card" style={{ padding: 24, margin: 24 }}>
          <h3>Modal no encontrado: {slug}</h3>
          <p>Agregá el caso en <code>src/dev/ModalGallery.jsx</code> y su entrada en <code>modalGalleryCatalog.js</code>.</p>
        </div>
      );
  }
}

function GalleryStage() {
  const slug = new URLSearchParams(window.location.search).get('modal') || 'checkout';
  return <div className="modal-gallery-stage">{renderModal(slug)}</div>;
}

export default function ModalGallery() {
  return (
    <AuthProvider>
      <ExchangeRateProvider>
        <CurrencyFormatProvider>
          <MonetaryProfileProvider>
            <ExchangeReturnProvider>
              <CartProvider>
                <AuthorizationProvider>
                  <GalleryStage />
                </AuthorizationProvider>
              </CartProvider>
            </ExchangeReturnProvider>
          </MonetaryProfileProvider>
        </CurrencyFormatProvider>
      </ExchangeRateProvider>
    </AuthProvider>
  );
}
