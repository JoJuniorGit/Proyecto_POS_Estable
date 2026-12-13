import { describe, it } from 'node:test';
import assert from 'node:assert';
import { buildSalesHistoryQuery } from './historyApi.js';

describe('historyApi — condición de venta', () => {
  it('1. omits saleCondition for "all" and preserves search and dates', () => {
    const query = buildSalesHistoryQuery(2, 25, '2026-12-01', '2026-12-10', 'Ana Pérez', 'all');

    assert.equal(
      query,
      '/api/sales/history?page=2&pageSize=25&startDate=2026-12-01&endDate=2026-12-10&search=Ana%20P%C3%A9rez',
    );
    assert.doesNotMatch(query, /saleCondition/);
  });

  it('2. appends the credit and cash conditions encoded for the server', () => {
    assert.match(
      buildSalesHistoryQuery(1, 25, null, null, null, 'credit'),
      /&saleCondition=credit$/,
    );
    assert.match(
      buildSalesHistoryQuery(1, 25, null, null, null, 'cash'),
      /&saleCondition=cash$/,
    );
    assert.doesNotMatch(buildSalesHistoryQuery(1, 25, null, null, null, undefined), /saleCondition/);
  });
});
