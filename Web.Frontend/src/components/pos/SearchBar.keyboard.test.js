// SearchBar: navegación por flechas entre sugerencias y Enter para agregar la seleccionada.
// El runner no tiene DOM: se prueba el resolver puro y el markup SSR de SuggestionList.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import { resolveSuggestionKeyAction, resolveSuggestionFetchMode } from './SearchBar.jsx';
import SuggestionList from './SuggestionList.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const searchBarSource = fs.readFileSync(path.resolve(__dirname, 'SearchBar.jsx'), 'utf-8');

const item = (id, name) => ({
  id,
  name,
  sku: `SKU-${id}`,
  priceUSD: 1,
  priceBsS: 50,
  stockQuantity: 10,
});

function resolve(key, overrides = {}) {
  return resolveSuggestionKeyAction(key, {
    isOpen: true,
    activeIndex: -1,
    resultCount: 3,
    ...overrides,
  });
}

describe('SearchBar — navegación por teclado de sugerencias', () => {
  it('1. ArrowDown avanza y hace wrap-around al final', () => {
    assert.deepStrictEqual(resolve('ArrowDown'), { type: 'move', index: 0 });
    assert.deepStrictEqual(resolve('ArrowDown', { activeIndex: 0 }), { type: 'move', index: 1 });
    assert.deepStrictEqual(resolve('ArrowDown', { activeIndex: 2 }), { type: 'move', index: 0 });
  });

  it('2. ArrowUp retrocede y salta al último desde el primero', () => {
    assert.deepStrictEqual(resolve('ArrowUp', { activeIndex: -1 }), { type: 'move', index: 2 });
    assert.deepStrictEqual(resolve('ArrowUp', { activeIndex: 2 }), { type: 'move', index: 1 });
    assert.deepStrictEqual(resolve('ArrowUp', { activeIndex: 0 }), { type: 'move', index: 2 });
  });

  it('3. Enter agrega la sugerencia activa o la primera si no hay selección', () => {
    assert.deepStrictEqual(resolve('Enter'), { type: 'select', index: 0 });
    assert.deepStrictEqual(resolve('Enter', { activeIndex: 1 }), { type: 'select', index: 1 });
  });

  it('4. Escape cierra el desplegable abierto', () => {
    assert.deepStrictEqual(resolve('Escape'), { type: 'close' });
    assert.deepStrictEqual(resolve('Escape', { isOpen: false }), { type: 'none' });
  });

  it('5. Sin desplegable o sin resultados las flechas y Enter no hacen nada', () => {
    assert.deepStrictEqual(resolve('ArrowDown', { isOpen: false }), { type: 'none' });
    assert.deepStrictEqual(resolve('Enter', { resultCount: 0 }), { type: 'none' });
    assert.deepStrictEqual(resolve('a'), { type: 'none' });
  });

  it('6. El fetch sigue usando una sola decisión y no se altera por el teclado', () => {
    assert.strictEqual(resolveSuggestionFetchMode({ rate: 50, query: 'a' }, { rate: 50, query: 'ab' }), 'fetch');
    assert.strictEqual(resolveSuggestionFetchMode({ rate: 50, query: 'a' }, { rate: 50, query: 'a' }), 'skip');
  });

  it('7. SSR: la opción activa se marca y el listbox expone ids estables', () => {
    const html = renderToString(
      <SuggestionList
        listId="sb-list"
        suggestions={[item(1, 'Harina PAN'), item(2, 'Arroz Primor')]}
        isLoading={false}
        activeIndex={1}
        onActiveIndexChange={() => {}}
        onSelectSuggestion={() => {}}
        exchangeRate={50}
      />
    );

    assert.match(html, /role="listbox"/);
    assert.match(
      html,
      /id="sb-list-option-1" role="option" aria-selected="true" class="search-suggestion-item is-active"/
    );
    assert.match(
      html,
      /id="sb-list-option-0" role="option" aria-selected="false" class="search-suggestion-item"/
    );
  });

  it('8. SearchBar conecta el teclado, el activo y el combobox accesible', () => {
    assert.match(searchBarSource, /resolveSuggestionKeyAction/);
    assert.match(searchBarSource, /aria-activedescendant/);
    assert.match(searchBarSource, /onActiveIndexChange=\{setActiveIndex\}/);
    assert.match(searchBarSource, /aria-expanded=\{isOpen\}/);
  });
});
