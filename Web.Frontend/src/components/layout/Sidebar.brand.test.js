import { describe, it } from 'node:test';
import assert from 'node:assert';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import Sidebar, { resolveSidebarIdentity } from './Sidebar.jsx';
import { AuthProvider } from '../../context/AuthContext';
import { ThemeProvider } from '../../context/ThemeContext';

const here = path.dirname(fileURLToPath(import.meta.url));
const layoutCss = readFileSync(path.resolve(here, '../../styles/layout.css'), 'utf-8');

let profile = null;

globalThis.localStorage = {
  getItem: () => null,
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

globalThis.sessionStorage = {
  getItem: () => (profile ? JSON.stringify(profile) : null),
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

function renderSidebarHtml(userProfile) {
  profile = userProfile;
  return renderToString(
    <ThemeProvider>
      <AuthProvider>
        <Sidebar currentView="pos" onNavigate={() => {}} isOpen={false} onClose={() => {}} />
      </AuthProvider>
    </ThemeProvider>
  );
}

function cssBlock(selector) {
  const match = layoutCss.match(new RegExp(`${selector.replace('.', '\\.')}\\s*\\{([^}]*)\\}`));
  assert.ok(match, `missing CSS block for ${selector}`);
  return match[1];
}

describe('Sidebar identity and brand', () => {
  it('1. header shows only Sistema POS, never CommandCenter', () => {
    const html = renderSidebarHtml({ id: 1, name: 'Administrador', cedula: 'V-1', role: 'Admin' });
    const header = html.slice(html.indexOf('sidebar-header'), html.indexOf('sidebar-nav'));
    const text = header.replace(/<[^>]+>/g, ' ').replace(/\s+/g, ' ').trim();

    assert.match(text, /Sistema POS/);
    assert.doesNotMatch(text, /CommandCenter/);
    assert.doesNotMatch(text, /sidebar-brand-sub/);
  });

  it('2. sidebar header shares the Topbar fixed height and border color', () => {
    const headerCss = cssBlock('.sidebar-header');
    const topbarCss = cssBlock('.topbar');

    assert.match(headerCss, /height:\s*var\(--topbar-height\)/);
    assert.match(topbarCss, /height:\s*var\(--topbar-height\)/);
    assert.match(headerCss, /border-bottom:\s*1px solid var\(--border\)/);
    assert.match(topbarCss, /border-bottom:\s*1px solid var\(--border\)/);
    assert.match(headerCss, /align-items:\s*center/);
    assert.match(headerCss, /padding:\s*0\s+1rem/);
  });

  it('3. footer keeps name and role when they differ', () => {
    assert.strictEqual(
      resolveSidebarIdentity({ name: 'Ana Pérez' }, 'Cajero'),
      'Ana Pérez (Cajero)'
    );
  });

  it('4. footer collapses a name equal to the role (case-insensitive)', () => {
    assert.strictEqual(resolveSidebarIdentity({ name: 'administrador' }, 'Administrador'), 'Administrador');
    assert.strictEqual(resolveSidebarIdentity({ name: 'ADMINISTRADOR' }, 'Administrador'), 'Administrador');
  });

  it('5. footer falls back to Sin sesión without a user', () => {
    assert.strictEqual(resolveSidebarIdentity(null, 'Cajero'), 'Sin sesión');
  });
});
