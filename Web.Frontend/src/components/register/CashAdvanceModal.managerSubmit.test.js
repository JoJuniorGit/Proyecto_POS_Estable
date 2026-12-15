// Verifier S1 regression: a Manager (lean payload => availableCashBsS = 0) must be
// able to submit a cash advance > 0 once the server commission resolves; the server
// stays the balance authority. Mounted interactively with the same hand-rolled DOM
// shim as PartialDeliveryModal.mount.test.js (the web runner has no jsdom), with
// global.fetch routed to the commission/payment-methods/cash-advance endpoints.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import React, { act } from 'react';
import { createRoot } from 'react-dom/client';
import CashAdvanceModal from './CashAdvanceModal.jsx';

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

    // ReactDOM updateOptions reads select.options.length when <option>s mount.
    get options() { return this.childNodes.filter((c) => c.tagName === 'OPTION'); }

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

function jsonResponse(payload) {
  return {
    ok: true,
    status: 200,
    statusText: 'OK',
    headers: { get: (h) => (h.toLowerCase() === 'content-type' ? 'application/json' : null) },
    text: async () => JSON.stringify(payload),
    json: async () => payload,
  };
}

// React's controlled-input value tracker would swallow a directly assigned value
// (it records the new value as current), so reset it before dispatching `input`.
function typeIntoInput(input, value) {
  // The shim's dispatched `input` events do not reach React's change plugin, so
  // invoke the element's real onChange handler (via __reactProps) with the typed value.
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
globalThis.localStorage = localStorageMock;

describe('CashAdvanceModal — Manager submit with lean zero available (verifier S1)', () => {
  let prevDocument;
  let prevWindow;
  let prevActEnv;
  let prevFetch;
  let container;
  let root;
  let fetchCalls;

  beforeEach(() => {
    prevDocument = globalThis.document;
    prevWindow = globalThis.window;
    prevActEnv = globalThis.IS_REACT_ACT_ENVIRONMENT;
    prevFetch = globalThis.fetch;

    storage.clear();
    storage.set('monetary_profile_client', JSON.stringify({
      mode: 'Dual',
      primaryCurrencyCode: 'USD',
      primaryCurrencySymbol: '$',
      secondaryCurrencyCode: 'VES',
      secondaryCurrencySymbol: 'Bs.S',
      isConfigured: true,
    }));

    const shim = createDomShim();
    globalThis.document = shim.doc;
    globalThis.window = shim.win;
    shim.win.localStorage = localStorageMock;
    globalThis.IS_REACT_ACT_ENVIRONMENT = true;

    container = shim.doc.createElement('div');
    shim.doc.body.appendChild(container);
    root = createRoot(container);

    fetchCalls = [];
    globalThis.fetch = async (url, config = {}) => {
      const u = String(url);
      fetchCalls.push({ url: u, config });
      if (u.includes('/advance-commission')) return jsonResponse({ percentage: 5 });
      if (u.includes('/api/cashdrawer/cash-advance')) return jsonResponse({ invoiceNumber: 42 });
      if (u.includes('/api/paymentmethods/active')) {
        return jsonResponse([{ id: 3, name: 'Pago Móvil', isCash: false, currency: 'VES' }]);
      }
      return jsonResponse({});
    };
  });

  afterEach(async () => {
    if (root) {
      await act(async () => { root.unmount(); });
    }
    globalThis.fetch = prevFetch;
    globalThis.document = prevDocument;
    globalThis.window = prevWindow;
    globalThis.IS_REACT_ACT_ENVIRONMENT = prevActEnv;
  });

  it('Manager with availableCashBsS=0 and resolved commission submits amount > 0 (no client balance block)', async () => {
    await act(async () => {
      root.render(
        <CashAdvanceModal
          isOpen
          onClose={() => {}}
          sessionId={1}
          availableCashBsS={0}
          exchangeRate={50}
          user={{ id: 2, name: 'Mgr', role: 'Manager' }}
          physicalMethodBalances={[]}
          onSuccess={() => {}}
        />
      );
    });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });

    const amountInput = findElements(
      container,
      (el) => el.tagName === 'INPUT' && (el.id === 'cash-advance-amount' || el.getAttribute('id') === 'cash-advance-amount')
    )[0];
    assert.ok(amountInput, 'amount input must render');
    await act(async () => {
      typeIntoInput(amountInput, '100');
    });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });

    const form = findElements(container, (el) => el.tagName === 'FORM')[0];
    assert.ok(form, 'form must render');
    await act(async () => {
      form.dispatchEvent(createEvent('submit', form));
    });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });

    const advancePosts = fetchCalls.filter(
      (call) => call.url.includes('/api/cashdrawer/cash-advance') && call.config?.method === 'POST'
    );
    assert.strictEqual(advancePosts.length, 1, 'POST /api/cashdrawer/cash-advance must be called');
    assert.doesNotMatch(container.textContent, /supera el efectivo disponible/);

    // Drain the modal's post-success close timer (1800ms) while still mounted so
    // no async work escapes past the test teardown.
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 1900)); });
  });
});
