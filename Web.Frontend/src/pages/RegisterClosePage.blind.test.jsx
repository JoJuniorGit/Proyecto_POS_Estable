// S1/S3/S4/S5/S7 — Cashier blind Daily Closure web parity.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import React, { act } from 'react';
import { createRoot } from 'react-dom/client';
import RegisterClosePage, {
  BLIND_RECOUNT_REQUIRED_CODE,
  BLIND_RECOUNT_REQUIRED_MESSAGE,
  derivePhysicalUsdTotal,
  filterUsedClosureDetails,
  isBlindRecountRequiredError,
  resolveBlindRecountError,
  resolveClosureDetailStatus,
  resolveMetadataExchangeRate,
  resolveToleranceForCurrency,
  resolveVisibleMethods,
} from './RegisterClosePage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { api } from '../services/api.js';

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

const UNLOCKED_LOCKS = {
  sessionId: 77,
  isCashOperationsLocked: false,
  cashLockedAtUtc: null,
  cashLockedByUserId: null,
  cashLockedByName: null,
  isSalesLocked: false,
  salesLockedAtUtc: null,
  salesLockedByUserId: null,
  salesLockedByName: null,
};

const METHODS = [
  {
    id: 1,
    name: 'Efectivo Bs.S',
    currency: 'VES',
    isCash: true,
    hasActivity: true,
    exchangeRate: 52.5,
    usdTolerance: 0.05,
    bsSTolerance: 5,
  },
  {
    id: 2,
    name: 'Efectivo USD',
    currency: 'USD',
    isCash: true,
    hasActivity: false,
    exchangeRate: 52.5,
    usdTolerance: 0.05,
    bsSTolerance: 5,
  },
  {
    id: 3,
    name: 'Pago Móvil',
    currency: 'VES',
    isCash: false,
    hasActivity: true,
    exchangeRate: 52.5,
    usdTolerance: 0.05,
    bsSTolerance: 5,
  },
];

function createDomShim() {
  class Node {
    constructor(nodeType, ownerDocument) {
      this.nodeType = nodeType;
      this.ownerDocument = ownerDocument;
      this.childNodes = [];
      this.parentNode = null;
      this._listeners = new Map();
    }

    appendChild(child) {
      if (child.parentNode) child.parentNode.removeChild(child);
      child.parentNode = this;
      this.childNodes.push(child);
      return child;
    }

    insertBefore(child, ref) {
      if (!ref) return this.appendChild(child);
      if (child.parentNode) child.parentNode.removeChild(child);
      child.parentNode = this;
      const idx = this.childNodes.indexOf(ref);
      if (idx === -1) this.childNodes.push(child);
      else this.childNodes.splice(idx, 0, child);
      return child;
    }

    removeChild(child) {
      const idx = this.childNodes.indexOf(child);
      if (idx !== -1) this.childNodes.splice(idx, 1);
      child.parentNode = null;
      return child;
    }

    addEventListener(type, fn) {
      if (!this._listeners.has(type)) this._listeners.set(type, new Set());
      this._listeners.get(type).add(fn);
    }

    removeEventListener(type, fn) {
      this._listeners.get(type)?.delete(fn);
    }

    dispatchEvent(evt) {
      evt.target = evt.target || this;
      let cur = this;
      while (cur) {
        evt.currentTarget = cur;
        const set = cur._listeners.get(evt.type);
        if (set) for (const fn of set) fn(evt);
        if (evt.cancelBubble) break;
        cur = cur.parentNode;
      }
      return !evt.defaultPrevented;
    }
  }

  class Text extends Node {
    constructor(text, doc) {
      super(3, doc);
      this.nodeValue = String(text);
    }

    set textContent(v) { this.nodeValue = String(v); }
    get textContent() { return this.nodeValue; }
  }

  class Element extends Node {
    constructor(tag, doc) {
      super(1, doc);
      this.tagName = tag.toUpperCase();
      this.nodeName = this.tagName;
      this.attributes = {};
      this.style = {};
      this.disabled = false;
      this._value = '';
    }

    get value() { return this._value; }
    set value(v) { this._value = v; }

    setAttribute(k, v) {
      this.attributes[k] = String(v);
      if (k === 'class') this.className = String(v);
      if (k === 'disabled') this.disabled = true;
      if (k === 'value') this.value = String(v);
    }

    getAttribute(k) { return this.attributes[k] ?? null; }

    removeAttribute(k) {
      delete this.attributes[k];
      if (k === 'disabled') this.disabled = false;
    }

    set textContent(v) {
      this.childNodes = v ? [new Text(v, this.ownerDocument)] : [];
    }

    get textContent() {
      return this.childNodes.map((c) => c.textContent).join('');
    }

    querySelectorAll() { return []; }
    querySelector() { return null; }
    focus() {}
  }

  const win = {
    HTMLIFrameElement: function HTMLIFrameElement() {},
    addEventListener: () => {},
    removeEventListener: () => {},
  };

  const doc = {
    nodeType: 9,
    activeElement: null,
    defaultView: win,
    createElement: (tag) => new Element(tag, doc),
    createElementNS: (_ns, tag) => new Element(tag, doc),
    createTextNode: (t) => new Text(t, doc),
    createComment: (t) => {
      const n = new Node(8, doc);
      n.nodeValue = t;
      return n;
    },
    addEventListener: () => {},
    removeEventListener: () => {},
  };
  win.document = doc;
  doc.documentElement = new Element('html', doc);
  doc.body = new Element('body', doc);

  return { doc, win, Element };
}

function findElements(root, predicate, acc = []) {
  if (!root) return acc;
  if (root.nodeType === 1 && predicate(root)) acc.push(root);
  for (const child of root.childNodes || []) findElements(child, predicate, acc);
  return acc;
}

function createEvent(type, target) {
  return {
    type,
    bubbles: true,
    cancelable: true,
    defaultPrevented: false,
    cancelBubble: false,
    target,
    preventDefault() { this.defaultPrevented = true; },
    stopPropagation() { this.cancelBubble = true; },
  };
}

function reactProps(element) {
  if (!element) return null;
  const key = Object.keys(element).find((k) => k.startsWith('__reactProps'));
  return key ? element[key] : null;
}

function typeIntoInput(input, value) {
  input.value = value;
  const props = reactProps(input);
  if (props?.onChange) {
    props.onChange({ target: input, currentTarget: input, preventDefault() {}, stopPropagation() {} });
  } else {
    input.dispatchEvent(createEvent('input', input));
  }
}

function setCheckbox(input, checked) {
  input.checked = checked;
  const props = reactProps(input);
  assert.ok(props?.onChange, 'checkbox must expose an onChange handler');
  props.onChange({ target: input, currentTarget: input, preventDefault() {}, stopPropagation() {} });
}

function clickElement(element) {
  assert.ok(element, 'element to click must exist');
  const props = reactProps(element);
  if (props?.onClick) {
    props.onClick({ target: element, currentTarget: element, preventDefault() {}, stopPropagation() {} });
  } else {
    element.dispatchEvent(createEvent('click', element));
  }
}

const storage = new Map();
const localStorageMock = {
  getItem: (key) => (storage.has(key) ? storage.get(key) : null),
  setItem: (key, value) => storage.set(key, String(value)),
  removeItem: (key) => storage.delete(key),
  clear: () => storage.clear(),
};

const sessionMap = new Map();
const sessionStorageMock = {
  getItem: (key) => (sessionMap.has(key) ? sessionMap.get(key) : null),
  setItem: (key, value) => sessionMap.set(key, String(value)),
  removeItem: (key) => sessionMap.delete(key),
  clear: () => sessionMap.clear(),
};

function buildCashierReport(overrides = {}) {
  return {
    shiftId: 77,
    cashierName: 'Cajero Test',
    cashierCedula: 'V-1',
    closedAt: '2026-12-17T12:00:00Z',
    exchangeRate: 52.5,
    observation: 'Faltante de Bs.S verificado con supervisor',
    grossInvoiceSalesBsS: 763,
    grossInvoiceSalesUsd: 15.26,
    roundingGainBsS: 0,
    roundingGainUsd: 0,
    roundingShortfallBsS: 6,
    roundingShortfallUsd: 0.12,
    netRoundingAdjustmentBsS: -6,
    netRoundingAdjustmentUsd: -0.12,
    details: [
      {
        paymentMethodId: 1,
        paymentMethodName: 'Efectivo Bs.S',
        currency: 'VES',
        declaredAmount: 100,
        systemAmount: 96,
        difference: 4,
      },
      {
        paymentMethodId: 2,
        paymentMethodName: 'Efectivo USD',
        currency: 'USD',
        declaredAmount: 10,
        systemAmount: 10.04,
        difference: -0.04,
      },
      {
        paymentMethodId: 3,
        paymentMethodName: 'Pago Móvil',
        currency: 'VES',
        declaredAmount: 2500,
        systemAmount: 2500,
        difference: 0,
        status: 'Balanced',
      },
      {
        paymentMethodId: 4,
        paymentMethodName: 'Efectivo Extra',
        currency: 'VES',
        declaredAmount: 0,
        systemAmount: 6,
        difference: -6,
        status: 'Shortage',
      },
    ],
    electronicChangeOutflows: [{
      saleId: 501,
      invoiceNumber: 42,
      createdAt: '2026-12-17T11:00:00Z',
      paymentMethodName: 'Pago Móvil',
      currencyCode: 'VES',
      referenceNumber: 'REF-VUELTO-9',
      amountUsd: 2,
      amountBsS: 100,
      cashierName: 'Cajero Test',
    }],
    refundsSummary: {
      totalRefundsBsS: 500,
      totalRefundsUsd: 10,
      physicalRefundsBsS: 0,
      physicalRefundsUsd: 0,
      electronicRefundsBsS: 500,
      electronicRefundsUsd: 10,
      byMethod: [{
        paymentMethodId: 2,
        paymentMethodName: 'Transferencia',
        currencyCode: 'VES',
        isPhysicalCash: false,
        isElectronic: true,
        count: 1,
        totalBsS: 500,
        totalUsd: 10,
      }],
      items: [{
        returnId: 7,
        returnNumber: 'DEV-Z-1',
        saleId: 500,
        invoiceNumber: 123,
        createdAtUtc: '2026-12-17T10:00:00Z',
        paymentMethodId: 2,
        paymentMethodName: 'Transferencia',
        currencyCode: 'VES',
        isPhysicalCash: false,
        isElectronic: true,
        referenceNumber: 'REF-DEV-1',
        amountBsS: 500,
        amountUsd: 10,
        cashierName: 'Cajero Test',
        authorizedByUserName: 'Supervisor',
      }],
    },
    refundsByMethod: undefined,
    refundItems: undefined,
    electronicRefunds: [],
    ...overrides,
  };
}

describe('RegisterClosePage — S1/S3 blind Cashier closure helpers', () => {
  it('resolves blind metadata rate and derives a single physical USD total', () => {
    assert.strictEqual(resolveMetadataExchangeRate(METHODS), 52.5);
    assert.strictEqual(resolveMetadataExchangeRate([]), 0);
    assert.strictEqual(resolveMetadataExchangeRate([{ exchangeRate: 0 }]), 0);
    assert.strictEqual(
      derivePhysicalUsdTotal(METHODS, { 1: 100, 2: 40, 3: 999 }),
      40
    );
    assert.strictEqual(derivePhysicalUsdTotal([METHODS[0], METHODS[2]], { 1: 100 }), null);
    assert.deepStrictEqual(
      resolveVisibleMethods(METHODS, {
        mode: 'Single',
        primaryCurrencyCode: 'VES',
        primaryCurrencySymbol: 'Bs.S',
        secondaryCurrencyCode: null,
        secondaryCurrencySymbol: null,
        isConfigured: true,
      }).map((method) => method.id),
      [1, 3]
    );
    // Existing zero-row filtering stays intact; electronic gross rows survive.
    assert.deepStrictEqual(
      filterUsedClosureDetails([
        { paymentMethodName: 'Cero', declaredAmount: 0, systemAmount: 0, difference: 0 },
        { paymentMethodName: 'Pago Móvil', declaredAmount: 2500, systemAmount: 2500, difference: 0 },
      ]).map((detail) => detail.paymentMethodName),
      ['Pago Móvil']
    );
  });

  it('resolves per-currency tolerances and prefers server status', () => {
    assert.strictEqual(resolveToleranceForCurrency('USD'), 0.05);
    assert.strictEqual(resolveToleranceForCurrency('VES'), 5);
    assert.strictEqual(resolveToleranceForCurrency('COP'), 5);
    assert.strictEqual(resolveToleranceForCurrency('VES', { bsSTolerance: 7.5 }), 7.5);
    assert.strictEqual(
      resolveClosureDetailStatus({ currency: 'VES', difference: 4.5 }, { localCurrencyCode: 'VES' }),
      'balanced'
    );
    assert.strictEqual(
      resolveClosureDetailStatus({ currency: 'VES', difference: 5.5 }, { localCurrencyCode: 'VES' }),
      'surplus'
    );
    assert.strictEqual(
      resolveClosureDetailStatus({ currency: 'USD', difference: 0.04 }, { localCurrencyCode: 'VES' }),
      'balanced'
    );
    assert.strictEqual(
      resolveClosureDetailStatus({ currency: 'USD', difference: -0.06 }, { localCurrencyCode: 'VES' }),
      'shortage'
    );
    assert.strictEqual(
      resolveClosureDetailStatus({ currency: 'VES', difference: 999, status: 'Balanced' }, { localCurrencyCode: 'VES' }),
      'balanced'
    );
    assert.strictEqual(
      resolveClosureDetailStatus({ currency: 'VES', difference: 0, status: 'Shortage' }, { localCurrencyCode: 'VES' }),
      'shortage'
    );
  });

  it('recognizes the BLIND_RECOUNT_REQUIRED 409 contract with neutral fallback copy', () => {
    const error = {
      status: 409,
      message: 'Conflict',
      body: {
        code: BLIND_RECOUNT_REQUIRED_CODE,
        requiresRecount: true,
        message: BLIND_RECOUNT_REQUIRED_MESSAGE,
      },
    };
    assert.strictEqual(isBlindRecountRequiredError(error), true);
    assert.strictEqual(resolveBlindRecountError(error).message, BLIND_RECOUNT_REQUIRED_MESSAGE);

    const fallbackError = { status: 409, message: 'Conflict', body: { requiresRecount: true } };
    assert.strictEqual(resolveBlindRecountError(fallbackError).message, BLIND_RECOUNT_REQUIRED_MESSAGE);

    assert.strictEqual(isBlindRecountRequiredError({ status: 409, body: { message: 'ya cerrado' } }), false);
    assert.strictEqual(isBlindRecountRequiredError({ status: 400, body: { code: BLIND_RECOUNT_REQUIRED_CODE } }), false);
  });
});

describe('RegisterClosePage — Cashier blind flow', () => {
  let prevDocument;
  let prevWindow;
  let prevActEnv;
  let prevLocalStorage;
  let prevSessionStorage;
  let prevGet;
  let prevPost;
  let container;
  let root;
  let getCalls;
  let postCalls;

  beforeEach(() => {
    prevDocument = globalThis.document;
    prevWindow = globalThis.window;
    prevActEnv = globalThis.IS_REACT_ACT_ENVIRONMENT;
    prevLocalStorage = globalThis.localStorage;
    prevSessionStorage = globalThis.sessionStorage;
    prevGet = api.get;
    prevPost = api.post;

    storage.clear();
    storage.set('monetary_profile_client', JSON.stringify(DUAL_USD_VES));
    sessionMap.clear();
    sessionMap.set('pos_user_profile', JSON.stringify({
      id: 9,
      name: 'Cajero Test',
      cedula: 'V-1',
      role: 'Cashier',
      canCloseDailySales: true,
      canCloseCashDrawer: true,
    }));

    globalThis.localStorage = localStorageMock;
    globalThis.sessionStorage = sessionStorageMock;

    const shim = createDomShim();
    globalThis.document = shim.doc;
    globalThis.window = shim.win;
    shim.win.localStorage = localStorageMock;
    shim.win.sessionStorage = sessionStorageMock;
    shim.win.location = { hash: '', href: 'http://localhost/' };
    shim.win.print = () => {};
    globalThis.IS_REACT_ACT_ENVIRONMENT = true;

    container = shim.doc.createElement('div');
    shim.doc.body.appendChild(container);
    root = createRoot(container);

    getCalls = [];
    postCalls = [];
    api.get = async () => ({});
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      return { shiftId: 1, details: [] };
    };
  });

  afterEach(async () => {
    if (root) {
      await act(async () => { root.unmount(); });
    }
    api.get = prevGet;
    api.post = prevPost;
    globalThis.localStorage = prevLocalStorage;
    globalThis.sessionStorage = prevSessionStorage;
    globalThis.document = prevDocument;
    globalThis.window = prevWindow;
    globalThis.IS_REACT_ACT_ENVIRONMENT = prevActEnv;
  });

  async function flushAsync() {
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
  }

  async function mountPage() {
    await act(async () => {
      root.render(
        <AuthProvider>
          <RegisterClosePage />
        </AuthProvider>
      );
    });
    await flushAsync();
  }

  function getDeclaredInput(currencyLabel) {
    return findElements(
      container,
      (el) => el.tagName === 'INPUT'
        && String(el.getAttribute('aria-label') || '').includes(`Monto declarado en ${currencyLabel}`)
    )[0];
  }

  function getCheckbox(labelPart) {
    return findElements(
      container,
      (el) => el.tagName === 'INPUT'
        && String(el.getAttribute('aria-label') || '').includes(labelPart)
    )[0];
  }

  function getButton(textPart) {
    return findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.textContent.includes(textPart)
    )[0];
  }

  async function typeAmount(currencyLabel, value) {
    const input = getDeclaredInput(currencyLabel);
    assert.ok(input, `${currencyLabel} declaration input must render`);
    await act(async () => {
      typeIntoInput(input, value);
    });
  }

  async function submitAndConfirmCount() {
    const form = findElements(container, (el) => el.tagName === 'FORM')[0];
    assert.ok(form, 'blind close declaration form must render');
    await act(async () => {
      form.dispatchEvent(createEvent('submit', form));
    });

    const checkbox = getCheckbox('Confirmo que estos son los montos');
    assert.ok(checkbox, 'Cashier explicit count confirmation checkbox must render');
    await act(async () => {
      setCheckbox(checkbox, true);
    });

    const confirmBtn = getButton('Confirmar y Cerrar Caja');
    assert.ok(confirmBtn, 'pre-send confirmation button must render');
    await act(async () => {
      clickElement(confirmBtn);
    });
    await flushAsync();
  }

  it('1. Cashier loads only blind metadata, renders physical inputs and the electronic informational note', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return METHODS;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };

    await mountPage();

    assert.deepStrictEqual(
      [...getCalls].sort(),
      ['/api/shifts/current/locks', '/api/shifts/current/payment-methods']
    );
    assert.ok(!getCalls.some((url) => url.includes('expected-totals')));
    assert.ok(!getCalls.some((url) => url.includes('preview')));
    assert.ok(!getCalls.some((url) => url.includes('exchange-rate/today')));

    const text = container.textContent;
    assert.match(text, /Efectivo físico en gaveta/);
    assert.match(text, /Cobros electrónicos/);
    assert.match(text, /consolidan automáticamente en bruto en el Reporte Z/);
    assert.match(text, /vueltos electrónicos/);
    assert.match(text, /No es necesario restar montos mentalmente/);
    assert.match(text, /Consolidación automática \(bruto\)/);
    assert.match(text, /Pago Móvil/);
    assert.match(text, /52[.,]50/);

    const allInputs = findElements(container, (el) => el.tagName === 'INPUT');
    assert.strictEqual(allInputs.length, 2, 'only physical methods render declaration inputs');
    assert.ok(getDeclaredInput('Bs.S'));
    assert.ok(getDeclaredInput('USD'));
    assert.strictEqual(getDeclaredInput('Pago Móvil'), undefined);

    assert.doesNotMatch(text, /conteo independiente/);
    assert.doesNotMatch(text, /Arqueo físico/);
    assert.doesNotMatch(text, /Fondo inicial siguiente turno/);
    assert.match(text, /Con actividad en el turno/);
    assert.match(text, /Fondo inicial/);
  });

  it('2. denomination calculator feeds the row, payload is physical-only and USD is derived from physical rows', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return METHODS;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      return buildCashierReport();
    };

    await mountPage();
    await typeAmount('Bs.S', '100,00');

    // Expand the USD physical row calculator and declare 2 x USD 20.
    const calculatorButtons = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.textContent.includes('Calculadora de billetes')
    );
    assert.strictEqual(calculatorButtons.length, 2);
    await act(async () => {
      clickElement(calculatorButtons[1]);
    });

    const usd20Input = findElements(
      container,
      (el) => el.tagName === 'INPUT' && el.getAttribute('data-denomination-value') === '20'
    )[0];
    assert.ok(usd20Input, 'USD 20 denomination input must render inside the expander');
    await act(async () => {
      typeIntoInput(usd20Input, '2');
    });

    const derivedSummary = findElements(
      container,
      (el) => el.getAttribute('data-testid') === 'derived-physical-usd'
    )[0];
    assert.ok(derivedSummary, 'read-only derived physical USD summary must render');
    assert.match(derivedSummary.textContent, /40[.,]00/);
    assert.strictEqual(
      findElements(container, (el) => el.tagName === 'INPUT'
        && String(el.getAttribute('aria-label') || '').includes('Arqueo físico')).length,
      0
    );

    const form = findElements(container, (el) => el.tagName === 'FORM')[0];
    await act(async () => {
      form.dispatchEvent(createEvent('submit', form));
    });

    const preTable = findElements(
      container,
      (el) => el.tagName === 'TABLE' && el.textContent.includes('Método de Pago')
    )[0];
    assert.ok(preTable, 'pre-send modal table must render');
    assert.match(preTable.textContent, /Efectivo Bs\.S/);
    assert.match(preTable.textContent, /Efectivo USD/);
    assert.doesNotMatch(preTable.textContent, /Pago Móvil/);
    assert.doesNotMatch(preTable.textContent, /Sistema/);
    assert.doesNotMatch(preTable.textContent, /Diferencia/);

    await act(async () => {
      setCheckbox(getCheckbox('Confirmo que estos son los montos'), true);
    });
    await act(async () => {
      clickElement(getButton('Confirmar y Cerrar Caja'));
    });
    await flushAsync();

    assert.strictEqual(postCalls.length, 1);
    assert.strictEqual(postCalls[0].url, '/api/shifts/close');
    assert.deepStrictEqual(postCalls[0].body.declaredAmounts, [
      { paymentMethodId: 1, paymentMethodName: 'Efectivo Bs.S', amount: 100 },
      { paymentMethodId: 2, paymentMethodName: 'Efectivo USD', amount: 40 },
    ]);
    assert.strictEqual(postCalls[0].body.actualClosingBalanceUsd, 40);
    assert.strictEqual('nextOpeningFundLocal' in postCalls[0].body, false);
    assert.strictEqual('nextOpeningFundUsd' in postCalls[0].body, false);
    assert.strictEqual('confirmDiscrepancy' in postCalls[0].body, false);
  });

  it('2b. intraday rate rise keeps USD variance native in Report Z (3.00 declared vs 3.00 expected at 940.78)', async () => {
    const intradayUsdMethods = [{
      id: 2,
      name: 'Divisas (USD)',
      currency: 'USD',
      isCash: true,
      hasActivity: true,
      exchangeRate: 940.78,
      usdTolerance: 0.05,
      bsSTolerance: 5,
    }];
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return intradayUsdMethods;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      return {
        shiftId: 88,
        cashierName: 'Cajero Test',
        cashierCedula: 'V-1',
        closedAt: '2026-12-17T12:00:00Z',
        exchangeRate: 940.78,
        details: [{
          paymentMethodId: 2,
          paymentMethodName: 'Divisas (USD)',
          currency: 'USD',
          declaredAmount: 3,
          systemAmount: 3,
          difference: 0,
          status: 'Balanced',
        }],
      };
    };

    await mountPage();
    await typeAmount('USD', '3,00');
    await submitAndConfirmCount();

    const text = container.textContent;
    assert.match(text, /Divisas \(USD\)/);
    assert.match(text, /Cuadrado/);
    assert.match(text, /3,00/);
    assert.match(text, /0,00/);
    assert.doesNotMatch(text, /Sobrante/);
    assert.doesNotMatch(text, /2,58|2\.58/);
  });

  it('3. two-step recount shows the neutral 409 notice, allows editing and sends confirmDiscrepancy + notes', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return [METHODS[0]];
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };
    let attempts = 0;
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      attempts += 1;
      if (attempts === 1) {
        const error = new Error(BLIND_RECOUNT_REQUIRED_MESSAGE);
        error.status = 409;
        error.body = {
          code: 'BLIND_RECOUNT_REQUIRED',
          requiresRecount: true,
          message: BLIND_RECOUNT_REQUIRED_MESSAGE,
        };
        throw error;
      }
      return buildCashierReport({ observation: 'Faltante verificado por el cajero' });
    };

    await mountPage();
    await typeAmount('Bs.S', '100,00');
    await submitAndConfirmCount();

    assert.strictEqual(postCalls.length, 1);
    assert.strictEqual('confirmDiscrepancy' in postCalls[0].body, false);
    assert.strictEqual('notes' in postCalls[0].body, false);

    const banner = findElements(
      container,
      (el) => el.getAttribute('data-testid') === 'blind-recount-banner'
    )[0];
    assert.ok(banner, 'blind recount banner must render');
    assert.match(banner.textContent, new RegExp(BLIND_RECOUNT_REQUIRED_MESSAGE.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
    const textAfter409 = container.textContent;
    assert.doesNotMatch(textAfter409, /Monto Sistema/);
    assert.doesNotMatch(textAfter409, /1234\.56|1234,56/);

    const observationField = findElements(
      container,
      (el) => el.tagName === 'TEXTAREA'
        && String(el.getAttribute('aria-label') || '').includes('Observación de diferencia')
    )[0];
    assert.ok(observationField, 'discrepancy observation textarea must appear after 409');
    const declaredInput = getDeclaredInput('Bs.S');
    assert.ok(declaredInput, 'inputs must stay editable for recount');
    assert.ok(!declaredInput.disabled);

    await act(async () => {
      typeIntoInput(observationField, '  Faltante verificado por el cajero  ');
    });

    await submitAndConfirmCount();

    assert.strictEqual(postCalls.length, 2);
    assert.strictEqual(postCalls[1].body.confirmDiscrepancy, true);
    assert.strictEqual(postCalls[1].body.notes, 'Faltante verificado por el cajero');
    assert.notStrictEqual(
      postCalls[1].options.headers['Idempotency-Key'],
      postCalls[0].options.headers['Idempotency-Key']
    );
    assert.match(container.textContent, /REPORTE Z — CIERRE DE CAJA/);
  });

  it('4. blank observation after 409 is sent as empty notes and the server 400 message surfaces', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return [METHODS[0]];
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };
    const server400 = 'Debe ingresar una observación explicando la diferencia antes de confirmar el cierre.';
    let attempts = 0;
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      attempts += 1;
      if (attempts === 1) {
        const error = new Error(BLIND_RECOUNT_REQUIRED_MESSAGE);
        error.status = 409;
        error.body = {
          code: 'BLIND_RECOUNT_REQUIRED',
          requiresRecount: true,
          message: BLIND_RECOUNT_REQUIRED_MESSAGE,
        };
        throw error;
      }
      const error = new Error(server400);
      error.status = 400;
      error.body = { message: server400 };
      throw error;
    };

    await mountPage();
    await typeAmount('Bs.S', '100,00');
    await submitAndConfirmCount();
    await submitAndConfirmCount();

    assert.strictEqual(postCalls.length, 2);
    assert.strictEqual(postCalls[1].body.confirmDiscrepancy, true);
    assert.strictEqual(postCalls[1].body.notes, '');
    assert.match(container.textContent, new RegExp(server400.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
    assert.ok(findElements(
      container,
      (el) => el.tagName === 'TEXTAREA'
        && String(el.getAttribute('aria-label') || '').includes('Observación de diferencia')
    )[0]);
    assert.ok(findElements(
      container,
      (el) => el.getAttribute('data-testid') === 'blind-recount-banner'
    )[0]);
  });

  it('5. post-close Reporte Z renders details, status, outflows, refunds and observation', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return METHODS;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      return buildCashierReport();
    };

    await mountPage();
    await typeAmount('Bs.S', '100,00');
    await typeAmount('USD', '10.00');
    await submitAndConfirmCount();

    assert.strictEqual(postCalls.length, 1);
    const text = container.textContent;
    assert.match(text, /REPORTE Z — CIERRE DE CAJA/);
    for (const heading of ['Declarado', 'Sistema', 'Diferencia', 'Estado']) {
      assert.ok(text.includes(heading), `Reporte Z must include ${heading}`);
    }
    assert.match(text, /Efectivo Bs\.S/);
    assert.match(text, /Efectivo USD/);
    assert.match(text, /Pago Móvil/);
    assert.match(text, /Efectivo Extra/);
    assert.match(text, /Cuadrado/);
    assert.match(text, /Faltante/);
    assert.match(text, /Vueltos entregados/);
    assert.match(text, /Vueltos electrónicos/);
    assert.match(text, /REF-VUELTO-9/);
    assert.match(text, /Factura N° 000042/);
    assert.match(text, /Venta #501/);
    assert.match(text, /Devoluciones \/ Reembolsos/);
    assert.match(text, /DEV-Z-1/);
    assert.match(text, /REF-DEV-1/);
    assert.match(text, /Observación del cierre/);
    assert.match(text, /Faltante de Bs\.S verificado con supervisor/);
    // Block B: informational Facturado ± Ajuste de redondeo = Facturado neto de redondeo on the closed Reporte Z.
    assert.match(text, /Resumen de facturación y redondeo/);
    assert.match(text, /Facturado nominal/);
    assert.match(text, /Ajustes de Redondeo/);
    assert.match(text, /Facturado neto de redondeo/);
    assert.doesNotMatch(text, /Cobrado \(Facturado ± ajuste\)/);
    assert.match(text, /763/);
    assert.match(text, /757/);
    // Bs.S tolerance 5.00 keeps a 4.00 difference balanced (never the USD 0.05 threshold).
    assert.match(text, /rcl-diff-balanced|Cuadrado/);

    const statusBadges = findElements(
      container,
      (el) => el.getAttribute('data-status') !== null
    );
    const statuses = statusBadges.map((el) => `${el.getAttribute('data-status')}:${el.textContent}`);
    assert.ok(statuses.includes('balanced:Cuadrado'));
    assert.ok(statuses.includes('shortage:Faltante'));
  });

  it('6. all-zero Cashier declaration requires explicit checkbox confirmation before continuing', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return [METHODS[0]];
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };

    await mountPage();
    const form = findElements(container, (el) => el.tagName === 'FORM')[0];
    await act(async () => {
      form.dispatchEvent(createEvent('submit', form));
    });

    assert.match(container.textContent, /Advertencia de Declaración en Cero/);
    const zeroCheckbox = getCheckbox('Confirmo que no hay efectivo físico en gaveta');
    assert.ok(zeroCheckbox, 'zero alert must render explicit confirmation checkbox');
    const continueBtn = getButton('Sí, Continuar');
    assert.ok(continueBtn, 'zero alert continue button must render');
    assert.strictEqual(continueBtn.disabled, true);

    await act(async () => {
      setCheckbox(zeroCheckbox, true);
    });
    assert.strictEqual(getButton('Sí, Continuar').disabled, false);
  });

  it('7. mounts ShiftCloseControls, loads canonical locks on mount and refreshes after closure', async () => {
    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return [METHODS[0]];
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      throw new Error(`Unexpected GET ${value}`);
    };
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      return buildCashierReport();
    };

    await mountPage();

    const beforeCloseText = container.textContent;
    assert.match(beforeCloseText, /Cerrar ventas/);
    assert.match(beforeCloseText, /Bloquear ventas del sistema/);
    assert.match(beforeCloseText, /Ventas abiertas/);
    assert.match(beforeCloseText, /Bloquear operaciones en efectivo/);
    assert.match(beforeCloseText, /Efectivo operativo/);
    assert.match(beforeCloseText, /Cierre Diario/);
    const initialLockCalls = getCalls.filter((url) => url === '/api/shifts/current/locks').length;
    assert.strictEqual(initialLockCalls, 1, 'canonical lock GET must run on mount');

    await typeAmount('Bs.S', '100,00');
    await submitAndConfirmCount();

    assert.strictEqual(postCalls.length, 1);
    assert.match(container.textContent, /REPORTE Z — CIERRE DE CAJA/);
    const refreshedLockCalls = getCalls.filter((url) => url === '/api/shifts/current/locks').length;
    assert.strictEqual(refreshedLockCalls, 2, 'canonical lock GET must refresh after successful closure');
  });
});
