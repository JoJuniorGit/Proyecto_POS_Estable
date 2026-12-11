import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import LoginPage from './LoginPage.jsx';
import { AuthProvider } from '../context/AuthContext';

const __dirname = path.dirname(fileURLToPath(import.meta.url));

globalThis.localStorage = {
  getItem: () => null,
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

globalThis.sessionStorage = {
  getItem: () => null,
  setItem: () => {},
  removeItem: () => {},
  clear: () => {},
};

function renderLogin() {
  return renderToString(
    <AuthProvider>
      <LoginPage />
    </AuthProvider>
  );
}

describe('LoginPage accessibility and flat card', () => {
  it('1. associates visible labels with the username and password inputs', () => {
    const html = renderLogin();

    assert.match(html, /<label class="login-label" for="login-username">Usuario<\/label>/);
    assert.match(html, /id="login-username"/);
    assert.match(html, /<label class="login-label" for="login-password">Contraseña<\/label>/);
    assert.match(html, /id="login-password"/);
  });

  it('2. renders the primary CTA with normal capitalization', () => {
    const html = renderLogin();

    assert.match(html, /> Ingresar<\/button>/);
    assert.doesNotMatch(html, /INGRESAR/);
  });

  it('3. uses a flat card and the violet CTA tokens', () => {
    const css = fs.readFileSync(path.resolve(__dirname, 'LoginPage.css'), 'utf-8');

    assert.match(css, /\.login-card\s*\{[^}]*box-shadow:\s*none;/s);
    assert.match(css, /\.login-btn\s*\{[^}]*background:\s*#7C3AED;/s);
    assert.match(css, /\.login-btn:hover\s*\{[^}]*background:\s*#6D28D9;/s);
    assert.match(css, /\.login-label\s*\{/);
  });
});
