// S11 Web parity: Cerrar ventas panel with independent sales/cash locks, status badges,
// Admin-only mandatory-reason unlock, non-Admin read-only notice and permission gating.
import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert';
import React, { act } from 'react';
import { createRoot } from 'react-dom/client';
import ShiftCloseControls, {
  ADMIN_ONLY_UNLOCK_NOTICE,
  AUTO_UNLOCK_HELP,
  UNLOCK_REASON_REQUIRED_MESSAGE,
  canLockShiftOperationalLocks,
  canUnlockShiftOperationalLocks,
  resolveShiftLockRole,
  validateUnlockReason,
} from './ShiftCloseControls.jsx';
import { api } from '../../services/api.js';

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

  return { doc, win };
}

function findElements(root, predicate, acc = []) {
  if (!root) return acc;
  if (root.nodeType === 1 && predicate(root)) acc.push(root);
  for (const child of root.childNodes || []) findElements(child, predicate, acc);
  return acc;
}

function reactProps(element) {
  if (!element) return null;
  const key = Object.keys(element).find((k) => k.startsWith('__reactProps'));
  return key ? element[key] : null;
}

function clickElement(element) {
  assert.ok(element, 'element to click must exist');
  const props = reactProps(element);
  if (props?.onClick) {
    props.onClick({ target: element, currentTarget: element, preventDefault() {}, stopPropagation() {} });
  }
}

function typeIntoInput(input, value) {
  input.value = value;
  const props = reactProps(input);
  assert.ok(props?.onChange, 'input must expose an onChange handler');
  props.onChange({ target: input, currentTarget: input, preventDefault() {}, stopPropagation() {} });
}

const UNLOCKED_LOCKS = {
  sessionId: 42,
  isCashOperationsLocked: false,
  cashLockedAtUtc: null,
  cashLockedByUserId: null,
  cashLockedByName: null,
  isSalesLocked: false,
  salesLockedAtUtc: null,
  salesLockedByUserId: null,
  salesLockedByName: null,
};

const ADMIN_USER = { id: 1, name: 'Admin Test', role: 'Admin' };

describe('ShiftCloseControls — permission helpers and validation', () => {
  it('1. resolves lock and unlock permissions per role and CanCloseDailySales grant', () => {
    assert.strictEqual(resolveShiftLockRole({ role: 'Supervisor' }), 'Supervisor');
    assert.strictEqual(canLockShiftOperationalLocks({ role: 'Admin' }), true);
    assert.strictEqual(canLockShiftOperationalLocks({ role: 'Manager' }), true);
    assert.strictEqual(canLockShiftOperationalLocks({ role: 'Supervisor' }), true);
    assert.strictEqual(canLockShiftOperationalLocks({ role: 'Cashier', canCloseDailySales: true }), true);
    assert.strictEqual(canLockShiftOperationalLocks({ role: 'Cashier', canCloseDailySales: false }), false);
    assert.strictEqual(canLockShiftOperationalLocks({ role: 'Driver', canCloseDailySales: true }), false);
    assert.strictEqual(canLockShiftOperationalLocks(null), false);

    assert.strictEqual(canUnlockShiftOperationalLocks({ role: 'Admin' }), true);
    assert.strictEqual(canUnlockShiftOperationalLocks({ role: 3 }), true);
    assert.strictEqual(canUnlockShiftOperationalLocks({ role: 'Manager' }), false);
    assert.strictEqual(canUnlockShiftOperationalLocks({ role: 'Supervisor' }), false);
    assert.strictEqual(canUnlockShiftOperationalLocks({ role: 'Cashier', canCloseDailySales: true }), false);
  });

  it('2. blank or whitespace unlock reason is rejected with the exact Spanish message', () => {
    for (const blank of ['', '   ', null, undefined]) {
      const result = validateUnlockReason(blank);
      assert.strictEqual(result.valid, false);
      assert.strictEqual(result.error, UNLOCK_REASON_REQUIRED_MESSAGE);
    }
    assert.strictEqual(
      UNLOCK_REASON_REQUIRED_MESSAGE,
      'Debe indicar un motivo para desbloquear manualmente antes del cierre.'
    );
    assert.deepStrictEqual(validateUnlockReason('  Reapertura autorizada  '), {
      valid: true,
      error: null,
      reason: 'Reapertura autorizada',
    });
  });
});

describe('ShiftCloseControls — mounted behavior [S11]', () => {
  let prevDocument;
  let prevWindow;
  let prevActEnv;
  let prevPost;
  let prevGet;
  let container;
  let root;
  let postCalls;
  let serverLocks;

  beforeEach(() => {
    prevDocument = globalThis.document;
    prevWindow = globalThis.window;
    prevActEnv = globalThis.IS_REACT_ACT_ENVIRONMENT;
    prevPost = api.post;
    prevGet = api.get;

    const shim = createDomShim();
    globalThis.document = shim.doc;
    globalThis.window = shim.win;
    globalThis.IS_REACT_ACT_ENVIRONMENT = true;

    container = shim.doc.createElement('div');
    shim.doc.body.appendChild(container);
    root = createRoot(container);

    postCalls = [];
    serverLocks = { ...UNLOCKED_LOCKS };
    api.get = async () => ({});
    api.post = async (url, body) => {
      postCalls.push({ url, body });
      if (body.lockType === 'Sales') {
        serverLocks = {
          ...serverLocks,
          isSalesLocked: body.locked === true,
          salesLockedByName: body.locked === true ? 'Admin Test' : null,
        };
      }
      if (body.lockType === 'Cash') {
        serverLocks = {
          ...serverLocks,
          isCashOperationsLocked: body.locked === true,
          cashLockedByName: body.locked === true ? 'Admin Test' : null,
        };
      }
      return { ...serverLocks };
    };
  });

  afterEach(async () => {
    if (root) {
      await act(async () => { root.unmount(); });
    }
    api.post = prevPost;
    api.get = prevGet;
    globalThis.document = prevDocument;
    globalThis.window = prevWindow;
    globalThis.IS_REACT_ACT_ENVIRONMENT = prevActEnv;
  });

  async function flushAsync() {
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
  }

  async function mountControls({ locks = UNLOCKED_LOCKS, user = ADMIN_USER, onLocksUpdated = null } = {}) {
    serverLocks = { ...locks };
    await act(async () => {
      root.render(
        <ShiftCloseControls locks={locks} user={user} onLocksUpdated={onLocksUpdated} />
      );
    });
    await flushAsync();
  }

  function byTestId(id) {
    return findElements(container, (el) => el.getAttribute('data-testid') === id)[0];
  }

  function getButtonByTestId(id) {
    return findElements(
      container,
      (el) => el.tagName === 'BUTTON' && el.getAttribute('data-testid') === id
    )[0];
  }

  it('3. renders the Cerrar ventas controls, statuses and auto-unlock helper copy', async () => {
    await mountControls();

    const text = container.textContent;
    assert.match(text, /Cerrar ventas/);
    assert.match(text, /Bloquear ventas del sistema/);
    assert.match(text, /Ventas abiertas/);
    assert.match(text, /Bloquear operaciones en efectivo/);
    assert.match(text, /Efectivo operativo/);
    assert.ok(text.includes(AUTO_UNLOCK_HELP));
    assert.match(AUTO_UNLOCK_HELP, /Cierre Diario/);
    assert.match(AUTO_UNLOCK_HELP, /siguiente turno/);
    assert.strictEqual(byTestId('shift-close-sales-unlock-btn'), undefined);
    assert.strictEqual(byTestId('shift-close-cash-unlock-btn'), undefined);

    const salesLockClass = getButtonByTestId('shift-close-sales-lock-btn').getAttribute('class') || '';
    const cashLockClass = getButtonByTestId('shift-close-cash-lock-btn').getAttribute('class') || '';
    assert.match(salesLockClass, /\bbtn-primary\b/);
    assert.doesNotMatch(cashLockClass, /\bbtn-primary\b/);
    assert.match(cashLockClass, /\bbtn-outline\b/);
  });

  it('4. toggles Sales and Cash independently with exact payloads and updates badges from the response', async () => {
    const updates = [];
    await mountControls({ onLocksUpdated: (locks) => updates.push(locks) });

    await act(async () => {
      clickElement(getButtonByTestId('shift-close-sales-lock-btn'));
    });
    await flushAsync();

    assert.strictEqual(postCalls.length, 1);
    assert.deepStrictEqual(postCalls[0], {
      url: '/api/shifts/current/operational-locks',
      body: { lockType: 'Sales', locked: true, reason: null },
    });
    assert.match(byTestId('shift-close-sales-badge').textContent, /Ventas cerradas/);
    assert.match(byTestId('shift-close-cash-badge').textContent, /Efectivo operativo/);
    assert.strictEqual(updates.length, 1);
    assert.strictEqual(updates[0].isSalesLocked, true);
    assert.strictEqual(updates[0].isCashOperationsLocked, false);

    await act(async () => {
      clickElement(getButtonByTestId('shift-close-cash-lock-btn'));
    });
    await flushAsync();

    assert.strictEqual(postCalls.length, 2);
    assert.deepStrictEqual(postCalls[1].body, { lockType: 'Cash', locked: true, reason: null });
    assert.match(byTestId('shift-close-sales-badge').textContent, /Ventas cerradas/);
    assert.match(byTestId('shift-close-cash-badge').textContent, /Efectivo bloqueado/);
    assert.strictEqual(updates.length, 2);
    assert.strictEqual(updates[1].isCashOperationsLocked, true);
  });

  it('5. Admin unlock requires a non-empty reason and sends the trimmed reason', async () => {
    const lockedLocks = {
      ...UNLOCKED_LOCKS,
      isSalesLocked: true,
      salesLockedByName: 'Admin Test',
      isCashOperationsLocked: true,
      cashLockedByName: 'Admin Test',
    };
    await mountControls({ locks: lockedLocks, user: ADMIN_USER });

    assert.strictEqual(byTestId('shift-close-sales-readonly'), undefined);
    assert.strictEqual(byTestId('shift-close-cash-readonly'), undefined);
    assert.ok(getButtonByTestId('shift-close-sales-unlock-btn'));
    assert.ok(getButtonByTestId('shift-close-cash-unlock-btn'));

    await act(async () => {
      clickElement(getButtonByTestId('shift-close-sales-unlock-btn'));
    });
    const reasonInput = byTestId('shift-close-unlock-reason');
    assert.ok(reasonInput, 'reason prompt must open');

    await act(async () => {
      clickElement(getButtonByTestId('shift-close-unlock-confirm'));
    });
    assert.strictEqual(postCalls.length, 0);
    assert.strictEqual(byTestId('shift-close-unlock-error').textContent, UNLOCK_REASON_REQUIRED_MESSAGE);

    await act(async () => {
      typeIntoInput(byTestId('shift-close-unlock-reason'), '    ');
    });
    await act(async () => {
      clickElement(getButtonByTestId('shift-close-unlock-confirm'));
    });
    assert.strictEqual(postCalls.length, 0);
    assert.strictEqual(byTestId('shift-close-unlock-error').textContent, UNLOCK_REASON_REQUIRED_MESSAGE);

    await act(async () => {
      typeIntoInput(byTestId('shift-close-unlock-reason'), '  Reapertura autorizada  ');
    });
    await act(async () => {
      clickElement(getButtonByTestId('shift-close-unlock-confirm'));
    });
    await flushAsync();

    assert.strictEqual(postCalls.length, 1);
    assert.deepStrictEqual(postCalls[0], {
      url: '/api/shifts/current/operational-locks',
      body: { lockType: 'Sales', locked: false, reason: 'Reapertura autorizada' },
    });
    assert.match(byTestId('shift-close-sales-badge').textContent, /Ventas abiertas/);
    assert.match(byTestId('shift-close-cash-badge').textContent, /Efectivo bloqueado/);
    assert.strictEqual(byTestId('shift-close-unlock-reason'), undefined, 'modal closes after unlock');
  });

  it('6. non-Admin users see the read-only notice and no unlock action once locked', async () => {
    const lockedLocks = {
      ...UNLOCKED_LOCKS,
      isSalesLocked: true,
      isCashOperationsLocked: true,
    };
    await mountControls({ locks: lockedLocks, user: { id: 2, name: 'Gerente', role: 'Manager' } });

    const salesNotice = byTestId('shift-close-sales-readonly');
    const cashNotice = byTestId('shift-close-cash-readonly');
    assert.ok(salesNotice);
    assert.ok(cashNotice);
    assert.ok(salesNotice.textContent.includes(ADMIN_ONLY_UNLOCK_NOTICE));
    assert.ok(cashNotice.textContent.includes(ADMIN_ONLY_UNLOCK_NOTICE));
    assert.strictEqual(ADMIN_ONLY_UNLOCK_NOTICE, 'Solo un Administrador puede desbloquear antes del cierre');
    assert.strictEqual(getButtonByTestId('shift-close-sales-unlock-btn'), undefined);
    assert.strictEqual(getButtonByTestId('shift-close-cash-unlock-btn'), undefined);
    assert.doesNotMatch(container.textContent, /Desbloquear/);
  });

  it('7. locking is permission-gated for non-Admin users without the close grant', async () => {
    await mountControls({
      locks: UNLOCKED_LOCKS,
      user: { id: 3, name: 'Cajero', role: 'Cashier', canCloseDailySales: false },
    });

    const salesLockBtn = getButtonByTestId('shift-close-sales-lock-btn');
    const cashLockBtn = getButtonByTestId('shift-close-cash-lock-btn');
    assert.ok(salesLockBtn);
    assert.ok(cashLockBtn);
    assert.strictEqual(salesLockBtn.disabled, true);
    assert.strictEqual(cashLockBtn.disabled, true);
    assert.match(container.textContent, /No tienes permiso para bloquear operaciones en este turno/);

    await act(async () => {
      clickElement(salesLockBtn);
    });
    assert.strictEqual(postCalls.length, 0);
    assert.match(byTestId('shift-close-error').textContent, /No tienes permiso para bloquear operaciones/);
  });

  it('8. surfaces Spanish server error messages from the lock endpoint', async () => {
    api.post = async (url, body) => {
      postCalls.push({ url, body });
      const error = new Error('Solo un Administrador puede desbloquear antes del cierre.');
      error.status = 403;
      throw error;
    };

    const lockedLocks = { ...UNLOCKED_LOCKS, isCashOperationsLocked: true };
    await mountControls({ locks: lockedLocks, user: ADMIN_USER });

    await act(async () => {
      clickElement(getButtonByTestId('shift-close-cash-unlock-btn'));
    });
    await act(async () => {
      typeIntoInput(byTestId('shift-close-unlock-reason'), 'Motivo válido');
    });
    await act(async () => {
      clickElement(getButtonByTestId('shift-close-unlock-confirm'));
    });
    await flushAsync();

    assert.strictEqual(postCalls.length, 1);
    assert.strictEqual(
      byTestId('shift-close-unlock-error').textContent,
      'Solo un Administrador puede desbloquear antes del cierre.'
    );
  });
});
