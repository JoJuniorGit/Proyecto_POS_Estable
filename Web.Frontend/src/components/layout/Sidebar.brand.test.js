import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import Sidebar, { resolveSidebarIdentity } from './Sidebar.jsx';
import { AuthProvider } from '../../context/AuthContext';
import { ThemeProvider } from '../../context/ThemeContext';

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

function renderSidebarText(userProfile) {
  profile = userProfile;
  const html = renderToString(
    <ThemeProvider>
      <AuthProvider>
        <Sidebar currentView="pos" onNavigate={() => {}} isOpen={false} onClose={() => {}} />
      </AuthProvider>
    </ThemeProvider>
  );
  return html.replace(/<[^>]+>/g, ' ').replace(/<!--[\s\S]*?-->/g, '').replace(/\s+/g, ' ').trim();
}

describe('Sidebar identity and brand', () => {
  it('1. header shows the business fallback and Sistema POS, never the user', () => {
    const text = renderSidebarText({ id: 1, name: 'Administrador', cedula: 'V-1', role: 'Admin' });

    assert.match(text, /CommandCenter/);
    assert.match(text, /Sistema POS/);
    assert.doesNotMatch(text, /Administrador \(Administrador\)/);
    assert.strictEqual((text.match(/Administrador/g) || []).length, 1);
  });

  it('2. footer keeps name and role when they differ', () => {
    assert.strictEqual(
      resolveSidebarIdentity({ name: 'Ana Pérez' }, 'Cajero'),
      'Ana Pérez (Cajero)'
    );
  });

  it('3. footer collapses a name equal to the role (case-insensitive)', () => {
    assert.strictEqual(resolveSidebarIdentity({ name: 'administrador' }, 'Administrador'), 'Administrador');
    assert.strictEqual(resolveSidebarIdentity({ name: 'ADMINISTRADOR' }, 'Administrador'), 'Administrador');
  });

  it('4. footer falls back to Sin sesión without a user', () => {
    assert.strictEqual(resolveSidebarIdentity(null, 'Cajero'), 'Sin sesión');
  });
});
