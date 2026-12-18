// S4/S6 Web Daily Closure parity: preview refunds render pre-close (blind, no expected totals),
// close response render shows Devoluciones immediately, incoming payments and refunds stay
// separated, and native USD declarations remain in USD with non-negative clamping.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import React, { act } from 'react';
import { createRoot } from 'react-dom/client';
import RegisterClosePage, {
  normalizeDeclaredAmount,
  resolvePreviewRefunds,
} from './RegisterClosePage.jsx';
import { AuthProvider } from '../context/AuthContext';
import { api } from '../services/api.js';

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

    // Accessor on the prototype so React's value tracker can wrap it (jsdom-like).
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

function typeIntoInput(input, value) {
  input.value = value;
  const propsKey = Object.keys(input).find((k) => k.startsWith('__reactProps'));
  const props = propsKey ? input[propsKey] : null;
  if (props?.onChange) {
    props.onChange({ target: input, currentTarget: input, preventDefault() {}, stopPropagation() {} });
  } else {
    input.dispatchEvent(createEvent('input', input));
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

const DUAL_USD_VES = {
  mode: 'Dual',
  primaryCurrencyCode: 'USD',
  primaryCurrencySymbol: '$',
  secondaryCurrencyCode: 'VES',
  secondaryCurrencySymbol: 'Bs.S',
  isConfigured: true,
};

function buildPreviewRefund(overrides = {}) {
  return {
    returnId: 7,
    returnNumber: 'DEV-PREVIEW-1',
    saleId: 500,
    invoiceNumber: 123,
    createdAtUtc: '2026-12-17T10:00:00Z',
    paymentMethodId: 1,
    paymentMethodName: 'Transferencia',
    currencyCode: 'VES',
    isPhysicalCash: false,
    isElectronic: true,
    referenceNumber: 'REF-PRE',
    amountBsS: 1500,
    amountUsd: 30,
    cashierName: 'Cajero Preview',
    authorizedByUserName: 'Supervisor Preview',
    ...overrides,
  };
}

function buildRefundsSummary(itemOverrides = {}) {
  const item = buildPreviewRefund(itemOverrides);
  return {
    totalRefundsBsS: 1500,
    totalRefundsUsd: 30,
    physicalRefundsBsS: 0,
    physicalRefundsUsd: 0,
    electronicRefundsBsS: 1500,
    electronicRefundsUsd: 30,
    byMethod: [{
      paymentMethodId: 1,
      paymentMethodName: 'Transferencia',
      currencyCode: 'VES',
      isPhysicalCash: false,
      isElectronic: true,
      count: 1,
      totalBsS: 1500,
      totalUsd: 30,
    }],
    items: [item],
  };
}

const UNLOCKED_LOCKS = {
  sessionId: 55,
  isCashOperationsLocked: false,
  cashLockedAtUtc: null,
  cashLockedByUserId: null,
  cashLockedByName: null,
  isSalesLocked: false,
  salesLockedAtUtc: null,
  salesLockedByUserId: null,
  salesLockedByName: null,
};

function buildCloseReport() {
  const item = buildPreviewRefund({
    returnNumber: 'DEV-2026-000042',
    referenceNumber: 'REF-CLOSE',
    cashierName: 'María Cajero',
    authorizedByUserName: 'Admin Supervisor',
  });
  const summary = buildRefundsSummary({
    returnNumber: item.returnNumber,
    referenceNumber: item.referenceNumber,
    cashierName: item.cashierName,
    authorizedByUserName: item.authorizedByUserName,
  });
  return {
    shiftId: 55,
    cashierName: 'Admin Test',
    cashierCedula: 'V-1',
    closedAt: '2026-12-17T12:00:00Z',
    exchangeRate: 50,
    details: [{
      paymentMethodId: 1,
      paymentMethodName: 'Transferencia',
      currency: 'VES',
      declaredAmount: 1000,
      systemAmount: 1000,
      difference: 0,
    }],
    refundsSummary: summary,
    refundsByMethod: summary.byMethod,
    refundItems: summary.items,
    // Legacy field present too: it must not duplicate the separated refundsSummary rows.
    electronicRefunds: [item],
  };
}

describe('RegisterClosePage — Daily Closure refunds parity (S4/S6)', () => {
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
      id: 1,
      name: 'Admin Test',
      cedula: 'V-1',
      role: 'Admin',
      canCloseDailySales: true,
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
      return {};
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

  async function submitCloseByUi() {
    const form = findElements(container, (el) => el.tagName === 'FORM')[0];
    assert.ok(form, 'blind close declaration form must render');
    await act(async () => {
      form.dispatchEvent(createEvent('submit', form));
    });

    const confirmBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.textContent.includes('Confirmar y Cerrar Caja')
    )[0];
    assert.ok(confirmBtn, 'pre-send confirmation button must render');
    await act(async () => {
      confirmBtn.dispatchEvent(createEvent('click', confirmBtn));
    });
    await flushAsync();
  }

  it('1. preview renders Devoluciones separately from the declared incoming payment and never exposes expected totals', async () => {
    const methods = [{ id: 1, name: 'Transferencia', currency: 'VES' }];
    const preview = {
      dateUtc: '2026-12-17T12:00:00.000Z',
      exchangeRate: 50,
      expectedTotals: [{
        paymentMethodId: 1,
        paymentMethodName: 'Transferencia',
        expectedAmountBsS: 77777.77,
        expectedAmountUsd: 1555.55,
        paymentMethodCurrency: 'VES',
      }],
      electronicRefunds: [],
      refundsSummary: buildRefundsSummary(),
      refundsByMethod: buildRefundsSummary().byMethod,
      refundItems: buildRefundsSummary().items,
    };

    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return methods;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      if (value === '/api/exchange-rate/today') return { Value: 50 };
      if (value.startsWith('/api/dailyclosure/preview?dateUtc=')) return preview;
      if (value === '/api/shifts/current/report') return { shiftId: 10 };
      throw new Error(`Unexpected GET ${value}`);
    };

    await mountPage();

    const previewCall = getCalls.find((url) => url.startsWith('/api/dailyclosure/preview?dateUtc='));
    assert.ok(previewCall, 'preview endpoint must be fetched on initial load');
    assert.ok(!Number.isNaN(Date.parse(decodeURIComponent(previewCall.split('dateUtc=')[1]))));

    const resolved = resolvePreviewRefunds(preview);
    assert.strictEqual('expectedTotals' in resolved, false);
    assert.ok(resolved.refundsSummary);

    const input = getDeclaredInput('Bs.S');
    assert.ok(input, 'Transferencia declaration input must render');
    await act(async () => {
      typeIntoInput(input, '1.000,00');
    });
    assert.match(String(input.value), /1\.000,00/);

    const text = container.textContent;
    assert.match(text, /Devoluciones \/ Reembolsos/);
    assert.match(text, /Total devoluciones/);
    assert.match(text, /Transferencia/);
    assert.match(text, /1\.500,00/);
    assert.match(text, /Electrónico/);
    assert.match(text, /DEV-PREVIEW-1/);
    assert.match(text, /REF-PRE/);

    // Incoming declared 1,000 and refund 1,500 are shown separately, never netted to -500.
    assert.doesNotMatch(text, /-500/);
    assert.doesNotMatch(text, /-500,00/);
    // Blind pre-close: server expected totals from the preview are not displayed.
    assert.doesNotMatch(text, /77\.777|77,777|77\.777,77/);
    assert.doesNotMatch(text, /1\.555,55/);
  });

  it('2. shows Devoluciones immediately after POST /api/shifts/close from response fields even when preview failed', async () => {
    const methods = [{ id: 1, name: 'Transferencia', currency: 'VES' }];
    const report = buildCloseReport();

    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return methods;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      if (value === '/api/exchange-rate/today') return { Value: 50 };
      if (value.startsWith('/api/dailyclosure/preview?dateUtc=')) {
        throw new Error('preview unavailable');
      }
      if (value.includes('/cashier-breakdown')) return null;
      if (value === '/api/shifts/current/report') return { shiftId: 10 };
      throw new Error(`Unexpected GET ${value}`);
    };
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      if (url === '/api/shifts/close') return report;
      return {};
    };

    await mountPage();

    assert.ok(
      getCalls.some((url) => url.startsWith('/api/dailyclosure/preview?dateUtc=')),
      'preview is attempted in parallel even though it fails'
    );
    const beforeCloseText = container.textContent;
    assert.doesNotMatch(beforeCloseText, /Devoluciones \/ Reembolsos/);
    assert.match(beforeCloseText, /Cierre ciego de caja/);

    const input = getDeclaredInput('Bs.S');
    assert.ok(input, 'declaration input must still render when preview fails');
    await act(async () => {
      typeIntoInput(input, '1.000,00');
    });

    await submitCloseByUi();

    assert.strictEqual(postCalls.length, 1);
    assert.strictEqual(postCalls[0].url, '/api/shifts/close');
    assert.deepStrictEqual(postCalls[0].body.declaredAmounts, [{
      paymentMethodId: 1,
      paymentMethodName: 'Transferencia',
      amount: 1000,
    }]);

    const text = container.textContent;
    assert.match(text, /REPORTE Z — CIERRE DE CAJA/);
    assert.match(text, /Devoluciones \/ Reembolsos/);
    assert.match(text, /DEV-2026-000042/);
    assert.match(text, /Transferencia/);
    assert.match(text, /1\.500,00/);
    assert.match(text, /1\.000,00/);
    assert.match(text, /Electrónico/);
    assert.match(text, /REF-CLOSE/);
    assert.match(text, /María Cajero/);
    assert.match(text, /Admin Supervisor/);
    assert.doesNotMatch(text, /-500/);
    // Summary row is rendered once even though refundItems and legacy electronicRefunds repeat it.
    assert.strictEqual((text.match(/DEV-2026-000042/g) || []).length, 1);
  });

  it('3. USD declarations stay native (1.00 -> 1) and negative declared amounts clamp to 0', async () => {
    const methods = [
      { id: 1, name: 'Efectivo Bs.S', currency: 'VES' },
      { id: 2, name: 'Efectivo USD', currency: 'USD' },
    ];
    const report = {
      shiftId: 56,
      cashierName: 'Admin Test',
      cashierCedula: 'V-1',
      closedAt: '2026-12-17T12:00:00Z',
      exchangeRate: 50,
      details: [{
        paymentMethodId: 2,
        paymentMethodName: 'Efectivo USD',
        currency: 'USD',
        declaredAmount: 1,
        systemAmount: 1,
        difference: 0,
      }],
    };

    api.get = async (url) => {
      const value = String(url);
      getCalls.push(value);
      if (value === '/api/shifts/current/payment-methods') return methods;
      if (value === '/api/shifts/current/locks') return UNLOCKED_LOCKS;
      if (value === '/api/exchange-rate/today') return { Value: 50 };
      if (value.startsWith('/api/dailyclosure/preview?dateUtc=')) {
        return {
          dateUtc: '2026-12-17T12:00:00.000Z',
          exchangeRate: 50,
          expectedTotals: [{
            paymentMethodId: 2,
            paymentMethodName: 'Efectivo USD',
            expectedAmountBsS: 2500,
            expectedAmountUsd: 50,
            paymentMethodCurrency: 'USD',
          }],
          electronicRefunds: [],
          refundsSummary: null,
          refundsByMethod: [],
          refundItems: [],
        };
      }
      if (value.includes('/cashier-breakdown')) return null;
      if (value === '/api/shifts/current/report') return { shiftId: 10 };
      throw new Error(`Unexpected GET ${value}`);
    };
    api.post = async (url, body, options) => {
      postCalls.push({ url, body, options });
      if (url === '/api/shifts/close') return report;
      return {};
    };

    await mountPage();

    const usdInput = getDeclaredInput('USD');
    assert.ok(usdInput, 'USD declaration input must render in Dual mode');
    await act(async () => {
      typeIntoInput(usdInput, '1.00');
    });

    await submitCloseByUi();

    assert.strictEqual(postCalls.length, 1);
    assert.deepStrictEqual(postCalls[0].body.declaredAmounts, [
      { paymentMethodId: 1, paymentMethodName: 'Efectivo Bs.S', amount: 0 },
      { paymentMethodId: 2, paymentMethodName: 'Efectivo USD', amount: 1 },
    ]);
    // Server preview expected totals never replace native declared values or leak pre-close.
    assert.notStrictEqual(postCalls[0].body.declaredAmounts[1].amount, 50);
    assert.notStrictEqual(postCalls[0].body.declaredAmounts[1].amount, 2500);
    assert.doesNotMatch(container.textContent, /2\.500,00/);

    assert.strictEqual(normalizeDeclaredAmount(-50), 0);
    assert.strictEqual(normalizeDeclaredAmount('-0.01'), 0);
    assert.strictEqual(normalizeDeclaredAmount(0), 0);
    assert.strictEqual(normalizeDeclaredAmount('1.00'), 1);

    const source = fs.readFileSync(new URL('./RegisterClosePage.jsx', import.meta.url), 'utf-8');
    assert.match(source, /\[methodId\]: normalizeDeclaredAmount\(numericValue\)/);
    assert.match(source, /amount: normalizeDeclaredAmount\(declaredAmounts\[m\.id\]\)/);
  });
});
