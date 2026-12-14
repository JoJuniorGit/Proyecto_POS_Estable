import { test, describe } from 'node:test';
import assert from 'node:assert';
import { filterHistorySales, accumulateCashierNames, areSecondaryFiltersActive, applySecondaryFilterDrafts, filterCashierSuggestions } from './historyFilters.js';

const sale = (id, cashierName) => ({ id, cashierName, totalBsS: 1 });

describe('historyFilters [8.108]', () => {
  test('filterHistorySales_ConFiltroVacio_NoOcultaVentas', () => {
    const sales = [sale(1, 'Juan'), sale(2, 'Sistema POS')];
    const { visibleSales, hiddenCount } = filterHistorySales(sales, { cashierFilter: '' });
    assert.strictEqual(visibleSales.length, 2);
    assert.strictEqual(hiddenCount, 0);
  });

  test('filterHistorySales_ConSubstring_CoincideIgnorandoMayusculas', () => {
    const sales = [sale(1, 'María Pérez'), sale(2, 'maría'), sale(3, 'Pedro')];
    const { visibleSales } = filterHistorySales(sales, { cashierFilter: 'MARÍA' });
    assert.deepStrictEqual(visibleSales.map((s) => s.id), [1, 2]);
  });

  test('filterHistorySales_ConCajeroQueNoCoincide_LoOculta', () => {
    const sales = [sale(1, 'Juan'), sale(2, 'Ana')];
    const { visibleSales, hiddenCount } = filterHistorySales(sales, { cashierFilter: 'ana' });
    assert.deepStrictEqual(visibleSales.map((s) => s.id), [2]);
    assert.strictEqual(hiddenCount, 1);
  });

  test('accumulateCashierNames_AcumulaYSinDuplicados_SinPerderCasingOriginal', () => {
    const first = accumulateCashierNames([], [sale(1, 'Sistema POS'), sale(2, 'Ana')]);
    assert.deepStrictEqual(first, ['Ana', 'Sistema POS']);
    const merged = accumulateCashierNames(first, [sale(3, 'sistema pos'), sale(4, 'Carlos')]);
    assert.deepStrictEqual(merged, ['Ana', 'Carlos', 'Sistema POS']);
  });
});

describe('historyFilters flyout [8.111]', () => {
  test('areSecondaryFiltersActive_ConFiltrosVacios_EsFalso', () => {
    assert.strictEqual(areSecondaryFiltersActive({ cashierFilter: '' }), false);
    assert.strictEqual(areSecondaryFiltersActive({ cashierFilter: '   ' }), false);
    assert.strictEqual(areSecondaryFiltersActive({}), false);
  });

  test('areSecondaryFiltersActive_ConCajeroActivo_EsVerdadero', () => {
    assert.strictEqual(areSecondaryFiltersActive({ cashierFilter: 'ana' }), true);
  });

  test('applySecondaryFilterDrafts_ConBorradorValido_FusionaActivo', () => {
    const next = applySecondaryFilterDrafts(
      { cashierFilter: 'ana' },
      { cashierFilter: 'carlos' }
    );
    assert.deepStrictEqual(next, { cashierFilter: 'carlos' });
  });

  test('applySecondaryFilterDrafts_ConBorradorVacio_LimpiaFiltroActivo', () => {
    const next = applySecondaryFilterDrafts(
      { cashierFilter: 'ana' },
      { cashierFilter: '' }
    );
    assert.deepStrictEqual(next, { cashierFilter: '' });
  });

  test('applySecondaryFilterDrafts_ConTiposNoEsperados_ConservaActivos', () => {
    const next = applySecondaryFilterDrafts(
      { cashierFilter: 'ana' },
      { cashierFilter: undefined }
    );
    assert.deepStrictEqual(next, { cashierFilter: 'ana' });
  });
});

describe('historyFilters dropdown de cajeros [8.112]', () => {
  test('filterCashierSuggestions_ConConsultaVacia_DevuelveTodasLasOpciones', () => {
    const options = ['Ana', 'Bruno', 'Carlos'];
    assert.deepStrictEqual(filterCashierSuggestions(options, ''), options);
    assert.deepStrictEqual(filterCashierSuggestions(options, '   '), options);
    assert.deepStrictEqual(filterCashierSuggestions(options, null), options);
  });

  test('filterCashierSuggestions_ConSubstring_FiltraIgnorandoMayusculas', () => {
    const options = ['Ana', 'Bruno', 'Carlos'];
    assert.deepStrictEqual(filterCashierSuggestions(options, 'a'), ['Ana', 'Carlos']);
    assert.deepStrictEqual(filterCashierSuggestions(options, 'AN'), ['Ana']);
  });

  test('filterCashierSuggestions_SinCoincidencias_DevuelveListaVacia', () => {
    assert.deepStrictEqual(filterCashierSuggestions(['Ana', 'Carlos'], 'zzz'), []);
  });
});
