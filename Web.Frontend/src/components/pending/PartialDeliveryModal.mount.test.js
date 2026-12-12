import { describe, it, afterEach, beforeEach } from 'node:test';
import assert from 'node:assert';
import React, { act } from 'react';
import { createRoot } from 'react-dom/client';
import PartialDeliveryModal from './PartialDeliveryModal.jsx';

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
        if (set) {
          for (const fn of set) fn(evt);
        }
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

    set textContent(v) {
      this.nodeValue = String(v);
    }

    get textContent() {
      return this.nodeValue;
    }
  }

  class Element extends Node {
    constructor(tag, doc) {
      super(1, doc);
      this.tagName = tag.toUpperCase();
      this.nodeName = this.tagName;
      this.attributes = {};
      this.style = {};
      this.disabled = false;
      this.value = '';
    }

    setAttribute(k, v) {
      this.attributes[k] = String(v);
      if (k === 'class') this.className = String(v);
      if (k === 'disabled') this.disabled = true;
      if (k === 'value') this.value = String(v);
    }

    getAttribute(k) {
      return this.attributes[k] ?? null;
    }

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

    querySelectorAll() {
      return [];
    }

    querySelector() {
      return null;
    }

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
  for (const child of root.childNodes || []) {
    findElements(child, predicate, acc);
  }
  return acc;
}

function createEvent(type) {
  return {
    type,
    bubbles: true,
    cancelable: true,
    defaultPrevented: false,
    cancelBubble: false,
    preventDefault() {
      this.defaultPrevented = true;
    },
    stopPropagation() {
      this.cancelBubble = true;
    },
  };
}

describe('PartialDeliveryModal interactive mount', () => {
  let prevDocument;
  let prevWindow;
  let prevActEnv;
  let doc;
  let container;
  let root;

  beforeEach(() => {
    prevDocument = globalThis.document;
    prevWindow = globalThis.window;
    prevActEnv = globalThis.IS_REACT_ACT_ENVIRONMENT;

    const shim = createDomShim();
    doc = shim.doc;
    globalThis.document = doc;
    globalThis.window = shim.win;
    globalThis.IS_REACT_ACT_ENVIRONMENT = true;

    container = doc.createElement('div');
    doc.body.appendChild(container);
    root = createRoot(container);
  });

  afterEach(async () => {
    if (root) {
      await act(async () => {
        root.unmount();
      });
    }
    globalThis.document = prevDocument;
    globalThis.window = prevWindow;
    globalThis.IS_REACT_ACT_ENVIRONMENT = prevActEnv;
  });

  it('mixed invoice (4 delivered + 2 pending): collapses completed items, expands read-only on click, fills only pending on Entregar todo and submits backend payload', async () => {
    const confirmedPayloads = [];
    const mixedPickup = {
      saleId: 77,
      invoiceNumber: 294,
      customerName: 'DIOni',
      items: [
        { saleItemId: 101, productName: 'Entregado 1', totalQuantity: 2, deliveredQuantity: 2, pendingQuantity: 0 },
        { saleItemId: 102, productName: 'Entregado 2', totalQuantity: 1, deliveredQuantity: 1, pendingQuantity: 0 },
        { saleItemId: 103, productName: 'Entregado 3', totalQuantity: 3, deliveredQuantity: 3, pendingQuantity: 0 },
        { saleItemId: 104, productName: 'Entregado 4', totalQuantity: 4, deliveredQuantity: 4, pendingQuantity: 0 },
        { saleItemId: 201, productName: 'Pendiente A', totalQuantity: 5, deliveredQuantity: 2, pendingQuantity: 3 },
        { saleItemId: 202, productName: 'Pendiente B', totalQuantity: 4, deliveredQuantity: 1.5, pendingQuantity: 2.5 },
      ],
    };

    await act(async () => {
      root.render(
        <PartialDeliveryModal
          pickup={mixedPickup}
          onClose={() => {}}
          onConfirm={async (payload) => {
            confirmedPayloads.push(payload);
          }}
        />
      );
    });

    // Initial state: only 2 pending items render <input> and "Máx" button.
    const initialInputs = findElements(container, (el) => el.tagName === 'INPUT');
    const initialMaxBtns = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.textContent.trim() === 'Máx'
    );
    assert.equal(initialInputs.length, 2);
    assert.equal(initialMaxBtns.length, 2);

    // Completed accordion is collapsed by default with label "Ya entregados anteriormente (4)".
    const accordionBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.getAttribute('aria-expanded') !== null
    )[0];
    assert.ok(accordionBtn, 'accordion toggle button must exist');
    assert.equal(accordionBtn.getAttribute('aria-expanded'), 'false');
    assert.match(accordionBtn.textContent, /Ya entregados anteriormente \(4\)/);
    assert.equal(
      findElements(container, (el) => el.className?.includes('ppd-completed-pill')).length,
      0
    );

    // Click accordion toggle: 4 delivered items appear read-only (still 2 inputs / 2 Máx buttons) with "Entregado anteriormente".
    await act(async () => {
      accordionBtn.dispatchEvent(createEvent('click'));
    });

    assert.equal(accordionBtn.getAttribute('aria-expanded'), 'true');
    const completedPills = findElements(
      container,
      (el) => el.className?.includes('ppd-completed-pill') && el.textContent.trim() === 'Entregado anteriormente'
    );
    assert.equal(completedPills.length, 4);
    assert.equal(findElements(container, (el) => el.tagName === 'INPUT').length, 2);
    assert.equal(
      findElements(container, (el) => el.tagName === 'BUTTON' && el.textContent.trim() === 'Máx').length,
      2
    );

    // Click "Entregar todo": only the 2 pending items are filled, status becomes "✓ Completa hoy", and Confirmar retiro is enabled.
    const fillAllBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.textContent.trim() === 'Entregar todo'
    )[0];
    const submitBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.getAttribute('type') === 'submit'
    )[0];
    assert.equal(submitBtn.disabled, true);

    await act(async () => {
      fillAllBtn.dispatchEvent(createEvent('click'));
    });

    const filledInputs = findElements(container, (el) => el.tagName === 'INPUT');
    assert.deepEqual(
      filledInputs.map((input) => input.value),
      ['3', '2.5']
    );

    const completeBadges = findElements(
      container,
      (el) => el.className?.includes('ppd-remaining is-complete') && el.textContent.trim() === '✓ Completa hoy'
    );
    assert.equal(completeBadges.length, 2);
    assert.equal(submitBtn.disabled, false);

    // Click "Poner en 0": every quantity resets, the empty summary returns and confirm is disabled again.
    const clearAllBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.textContent.trim() === 'Poner en 0'
    )[0];
    await act(async () => {
      clearAllBtn.dispatchEvent(createEvent('click'));
    });

    assert.deepEqual(
      findElements(container, (el) => el.tagName === 'INPUT').map((input) => input.value),
      ['0', '0']
    );
    assert.equal(
      findElements(container, (el) => el.className?.includes('ppd-summary is-empty')).length,
      1
    );
    assert.equal(submitBtn.disabled, true);

    // Refill to submit the exact payload.
    await act(async () => {
      fillAllBtn.dispatchEvent(createEvent('click'));
    });
    assert.deepEqual(
      findElements(container, (el) => el.tagName === 'INPUT').map((input) => input.value),
      ['3', '2.5']
    );
    assert.equal(submitBtn.disabled, false);

    // Submit form and verify exact backend payload passed to onConfirm.
    const form = findElements(container, (el) => el.tagName === 'FORM')[0];
    await act(async () => {
      form.dispatchEvent(createEvent('submit'));
    });

    assert.equal(confirmedPayloads.length, 1);
    assert.equal(confirmedPayloads[0].saleId, 77);
    assert.deepEqual(confirmedPayloads[0].items, [
      { saleItemId: 201, quantity: 3 },
      { saleItemId: 202, quantity: 2.5 },
    ]);
    assert.equal(confirmedPayloads[0].notes, null);
    assert.equal(typeof confirmedPayloads[0].idempotencyKey, 'string');
    assert.ok(confirmedPayloads[0].idempotencyKey.length > 0);
  });

  it('100% delivered invoice (pendingItems.length === 0): auto-expands accordion and keeps Confirmar retiro disabled', async () => {
    const fullyDeliveredPickup = {
      saleId: 78,
      invoiceNumber: 295,
      customerName: 'DIOni',
      items: [
        { saleItemId: 101, productName: 'Entregado 1', totalQuantity: 2, deliveredQuantity: 2, pendingQuantity: 0 },
        { saleItemId: 102, productName: 'Entregado 2', totalQuantity: 1, deliveredQuantity: 1, pendingQuantity: 0 },
      ],
    };

    await act(async () => {
      root.render(
        <PartialDeliveryModal
          pickup={fullyDeliveredPickup}
          onClose={() => {}}
          onConfirm={async () => {}}
        />
      );
    });

    const accordionBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.getAttribute('aria-expanded') !== null
    )[0];
    assert.ok(accordionBtn);
    assert.equal(accordionBtn.getAttribute('aria-expanded'), 'true');
    assert.equal(
      findElements(
        container,
        (el) => el.className?.includes('ppd-completed-pill') && el.textContent.trim() === 'Entregado anteriormente'
      ).length,
      2
    );
    assert.equal(findElements(container, (el) => el.tagName === 'INPUT').length, 0);

    const submitBtn = findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.getAttribute('type') === 'submit'
    )[0];
    assert.ok(submitBtn);
    assert.equal(submitBtn.disabled, true);
  });
});
