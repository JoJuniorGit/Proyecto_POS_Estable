import { describe, it } from 'node:test';
import assert from 'node:assert';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  SIDEBAR_STORAGE_KEY,
  persistSidebarPreference,
  readSidebarPreference,
  toggleSidebarPreference,
} from './Layout.jsx';

const here = path.dirname(fileURLToPath(import.meta.url));
const layoutCss = readFileSync(path.resolve(here, '../../styles/layout.css'), 'utf-8');

function memoryStorage(initial = {}) {
  const values = new Map(Object.entries(initial));
  return {
    getItem: (key) => (values.has(key) ? values.get(key) : null),
    setItem: (key, value) => values.set(key, String(value)),
    values,
  };
}

function cssRule(selector) {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = layoutCss.match(new RegExp(`${escaped}\\s*\\{([^}]*)\\}`));
  assert.ok(match, `missing CSS rule for ${selector}`);
  return match[1];
}

describe('Shell sidebar toggle', () => {
  it('1. desktop starts open by default and restores a stored preference', () => {
    assert.strictEqual(readSidebarPreference(memoryStorage(), true), true);
    assert.strictEqual(readSidebarPreference(memoryStorage({ [SIDEBAR_STORAGE_KEY]: 'false' }), true), false);
    assert.strictEqual(readSidebarPreference(memoryStorage({ [SIDEBAR_STORAGE_KEY]: 'true' }), true), true);
  });

  it('2. mobile drawer always starts closed, ignoring a stored desktop preference', () => {
    assert.strictEqual(readSidebarPreference(memoryStorage({ [SIDEBAR_STORAGE_KEY]: 'true' }), false), false);
  });

  it('3. toggle hides and shows the menu, persisting each desktop state', () => {
    const storage = memoryStorage();

    const closed = toggleSidebarPreference(storage, true, true);
    assert.strictEqual(closed, false);
    assert.strictEqual(storage.getItem(SIDEBAR_STORAGE_KEY), 'false');

    const reopened = toggleSidebarPreference(storage, closed, true);
    assert.strictEqual(reopened, true);
    assert.strictEqual(storage.getItem(SIDEBAR_STORAGE_KEY), 'true');
  });

  it('4. mobile toggle never writes the desktop preference', () => {
    const storage = memoryStorage();

    assert.strictEqual(toggleSidebarPreference(storage, false, false), true);
    assert.strictEqual(storage.getItem(SIDEBAR_STORAGE_KEY), null);
  });

  it('5. persistence survives blocked storage without throwing', () => {
    const blocked = {
      getItem: () => { throw new Error('blocked'); },
      setItem: () => { throw new Error('blocked'); },
    };

    assert.strictEqual(readSidebarPreference(blocked, true), true);
    assert.doesNotThrow(() => persistSidebarPreference(blocked, false));
  });

  it('6. collapsed shell expands main and topbar to the full width', () => {
    assert.match(cssRule('.app-layout.sidebar-collapsed .app-main'), /margin-left:\s*0/);
    assert.match(cssRule('.app-layout.sidebar-collapsed .topbar'), /left:\s*0/);
    assert.match(cssRule('.sidebar:not(.open)'), /transform:\s*translateX\(-100%\)/);
  });

  it('7. enterprise button keeps the 36px rounded square in both themes', () => {
    const button = cssRule('.menu-btn');
    assert.match(button, /display:\s*inline-flex/);
    assert.match(button, /width:\s*36px/);
    assert.match(button, /height:\s*36px/);
    assert.match(button, /border-radius:\s*12px/);
    assert.match(button, /background-color:\s*#FFFFFF/);
    assert.match(button, /border:\s*1px solid #E2E8F0/);

    const dark = cssRule(':root[data-theme="dark"] .menu-btn');
    assert.match(dark, /background-color:\s*#151C2C/);
    assert.match(dark, /border-color:\s*#2A354B/);
    assert.match(dark, /color:\s*#E2E8F0/);
  });
});
