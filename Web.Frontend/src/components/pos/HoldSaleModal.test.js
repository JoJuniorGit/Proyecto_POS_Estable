// El hold web solo asigna cliente y guarda el pedido: ya no registra abonos iniciales desde
// este modal. Conserva la moneda local/secundaria del perfil y oculta la referencia primaria
// en Single.
import { describe, it, beforeEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import HoldSaleModal, {
  HoldSaleCustomerRow,
  HoldSaleCustomerEmpty,
  getCustomerInitials,
  getVisibleCustomers,
  resolveSearchKeyAction,
} from './HoldSaleModal.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'HoldSaleModal.jsx'), 'utf-8');

const profileStore = new Map();
globalThis.window = {
  localStorage: {
    getItem(key) {
      return profileStore.has(key) ? profileStore.get(key) : null;
    },
    setItem(key, value) {
      profileStore.set(key, value);
    },
    removeItem(key) {
      profileStore.delete(key);
    },
  },
};

function setProfile(profile) {
  profileStore.set('monetary_profile_client', JSON.stringify(profile));
}

function clearProfile() {
  profileStore.delete('monetary_profile_client');
}

function renderHoldSale() {
  return renderToString(
    <HoldSaleModal
      isOpen
      onClose={() => {}}
      saleId={7}
      currentCustomer={null}
      saleTotalUSD={100}
      saleTotalBsS={5000}
      exchangeRate={50}
      onSuccess={() => {}}
    />
  ).replace(/<!-- -->/g, '');
}

const dualUsdCop = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'COP',
  secondaryCurrencySymbol: 'COP',
  isConfigured: true,
};

const dualUsdVes = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

const singleCop = {
  mode: 'Single',
  primaryCurrencyCode: 'COP',
  primaryCurrencySymbol: 'COP',
  secondaryCurrencyCode: null,
  secondaryCurrencySymbol: null,
  isConfigured: true,
};

describe('HoldSaleModal — totals, customer and no initial payments', () => {
  beforeEach(clearProfile);

  it('1. Dual USD/COP shows the COP total and the primary reference', () => {
    setProfile(dualUsdCop);
    const html = renderHoldSale();

    assert.match(html, /COP 5\.000,00/);
    assert.match(html, /Ref: \$ 100,00/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('2. Dual USD/VES keeps the Bs.S total and the primary reference', () => {
    setProfile(dualUsdVes);
    const html = renderHoldSale();

    assert.match(html, /Bs\.S 5\.000,00/);
    assert.match(html, /Ref: \$ 100,00/);
  });

  it('3. Single COP shows a single primary total and no reference line', () => {
    setProfile(singleCop);
    const html = renderHoldSale();

    assert.match(html, /COP 5\.000,00/);
    assert.doesNotMatch(html, /Ref:/);
    assert.doesNotMatch(html, /USD/);
    assert.doesNotMatch(html, /Bs\.S/);
  });

  it('4. no longer renders or sends initial payment registration from this modal', () => {
    const html = renderHoldSale();

    assert.doesNotMatch(html, /Registrar Abono/i);
    assert.doesNotMatch(html, /Monto de Abono/i);
    assert.doesNotMatch(html, /Abono Inicial/i);
    assert.doesNotMatch(html, /Deuda Restante Resultante/i);

    assert.doesNotMatch(source, /getActivePaymentMethods/);
    assert.doesNotMatch(source, /initialPayments/);
    assert.doesNotMatch(source, /enablePayment/);
    assert.doesNotMatch(source, /formatNumberEs/);
  });
});

describe('HoldSaleModal — customer search dropdown and keyboard selection', () => {
  const customer = {
    id: 9,
    name: 'DIO ni',
    cedulaOrRif: 'V-1213132',
    phone: '0426-8888888',
  };

  it('renders name, RIF badge, phone, initials and the active-row affordance', () => {
    const html = renderToString(
      <HoldSaleCustomerRow customer={customer} active optionId="hold-option-1" onSelect={() => {}} onHover={() => {}} />
    ).replace(/<!-- -->/g, '');

    assert.match(html, /DIO ni/);
    assert.match(html, /V-1213132/);
    assert.match(html, /0426-8888888/);
    assert.match(html, />DN</);
    assert.match(html, /role="option"/);
    assert.match(html, /aria-selected="true"/);
    assert.match(html, /is-active/);
  });

  it('omits the phone line when the customer has none', () => {
    const html = renderToString(
      <HoldSaleCustomerRow customer={{ ...customer, phone: '' }} onSelect={() => {}} onHover={() => {}} />
    ).replace(/<!-- -->/g, '');

    assert.match(html, /V-1213132/);
    assert.doesNotMatch(html, /hold-customer-phone/);
  });

  it('builds up to two initials and falls back to a placeholder', () => {
    assert.equal(getCustomerInitials('DIO ni'), 'DN');
    assert.equal(getCustomerInitials('María'), 'M');
    assert.equal(getCustomerInitials('  '), '?');
  });

  it('shows only recent customers without a query and every match with one', () => {
    const list = Array.from({ length: 5 }, (_, index) => ({ id: index + 1, name: `Cliente ${index + 1}` }));

    assert.equal(getVisibleCustomers(list, '').length, 3);
    assert.equal(getVisibleCustomers(list, 'cliente').length, 5);
  });

  it('maps ArrowDown, ArrowUp, Enter and Escape to dropdown actions', () => {
    const open = (activeIndex, resultCount = 3) => ({ isOpen: true, activeIndex, resultCount });

    assert.deepEqual(resolveSearchKeyAction('ArrowDown', open(-1)), { type: 'move', index: 0 });
    assert.deepEqual(resolveSearchKeyAction('ArrowDown', open(2)), { type: 'move', index: 0 });
    assert.deepEqual(resolveSearchKeyAction('ArrowUp', open(0)), { type: 'move', index: 2 });
    assert.deepEqual(resolveSearchKeyAction('ArrowUp', open(-1)), { type: 'move', index: 2 });
    assert.deepEqual(resolveSearchKeyAction('Enter', open(1)), { type: 'select', index: 1 });
    assert.deepEqual(resolveSearchKeyAction('Enter', open(-1)), { type: 'select', index: 0 });
    assert.deepEqual(resolveSearchKeyAction('Escape', open(1)), { type: 'close' });
    assert.deepEqual(resolveSearchKeyAction('Escape', { isOpen: false, activeIndex: -1, resultCount: 3 }), { type: 'none' });
    assert.deepEqual(resolveSearchKeyAction('ArrowDown', { isOpen: false, activeIndex: -1, resultCount: 3 }), { type: 'none' });
  });

  it('offers creating a new customer from the empty state with the searched text', () => {
    const html = renderToString(
      <HoldSaleCustomerEmpty query="zzz" onCreate={() => {}} />
    ).replace(/<!-- -->/g, '');

    assert.match(html, /No se encontraron clientes para «zzz»/);
    assert.match(html, /Crear cliente nuevo/);
  });

  it('wires click selection to the chosen customer', () => {
    const chosen = [];
    const tree = HoldSaleCustomerRow({
      customer,
      active: false,
      onSelect: () => chosen.push(customer),
      onHover: () => {},
    });

    tree.props.onClick();

    assert.equal(chosen.length, 1);
    assert.equal(chosen[0].id, customer.id);
  });

  it('wires click and keyboard selection and keeps the full-width combobox structure', () => {
    assert.match(source, /onClick=\{onSelect\}/);
    assert.match(source, /onKeyDown=\{handleSearchKeyDown\}/);
    assert.match(source, /customerId: selectedCustomer\.id/);
    assert.match(source, /role="combobox"/);
    assert.match(source, /role="listbox"/);
    assert.match(source, /aria-activedescendant=/);
    assert.match(source, /<HoldSaleCustomerEmpty/);
    assert.match(source, /openCreateCustomerForm\(query\)/);
  });

  it('returns to search mode and hides the new-customer form when the search is focused or typed', () => {
    assert.match(source, /onFocus=\{\(\) => \{\s*setIsCreatingCustomer\(false\);/);
    assert.match(source, /setQuery\(e\.target\.value\);\s*setActiveIndex\(-1\);\s*\/\/[^\n]*\n\s*setIsCreatingCustomer\(false\);/);
    assert.match(source, /const handleClearSearch = \(\) => \{[\s\S]*?setIsCreatingCustomer\(false\);/);
  });

  it('keeps the fingerprinted Idempotency-Key holder and the synchronous submit lock', () => {
    assert.match(source, /const holdKeyHolderRef = useRef\(null\);/);
    assert.match(source, /holdKeyHolderRef\.current = createIdempotentAttemptHolder\(\);/);
    assert.match(
      source,
      /holdKeyHolderRef\.current\.getKey\(\s*JSON\.stringify\(\{ kind: 'hold-sale', saleId, \.\.\.request \}\)\s*\)/
    );
    assert.match(source, /if \(submitLockRef\.current\) return;\s*submitLockRef\.current = true;/);
    assert.match(source, /await holdSale\(saleId, request, 0, null, idempotencyKey\);/);
    assert.match(source, /createCustomer\(\{/);
  });

  it('keeps the search left-aligned at 42px and the dropdown at full row width', () => {
    const css = fs.readFileSync(path.resolve(__dirname, 'HoldSaleModal.css'), 'utf-8');

    assert.match(css, /\.hold-search-input\s*\{[^}]*height:\s*42px;/s);
    assert.match(css, /\.hold-search-input\s*\{[^}]*padding-left:\s*38px;/s);
    assert.match(css, /\.hold-search-input\s*\{[^}]*text-align:\s*left;/s);
    assert.match(css, /\.hold-search-row\s*\{[^}]*position:\s*relative;/s);
    assert.match(css, /\.hold-dropdown\s*\{[^}]*top:\s*calc\(100% \+ 6px\);/s);
    assert.match(css, /\.hold-dropdown\s*\{[^}]*left:\s*0;/s);
    assert.match(css, /\.hold-dropdown\s*\{[^}]*right:\s*0;/s);
    assert.match(css, /\.hold-dropdown\s*\{[^}]*z-index:\s*30;/s);
    assert.match(css, /\.hold-dropdown\s*\{[^}]*max-height:\s*248px;[^}]*overflow-y:\s*auto;/s);
    assert.match(css, /\.hold-create-btn\s*\{[^}]*height:\s*42px;/s);
  });
});
