import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

/**
 * S1-S5: operational lists use the shared catalog-style Pagination with
 * server-side queries at 25 rows per page. These source assertions guard the
 * page wiring (the server contract itself is covered by the service tests).
 */
const __dirname = path.dirname(fileURLToPath(import.meta.url));
const read = (relativePath) => fs.readFileSync(path.resolve(__dirname, relativePath), 'utf-8');

const ordersSource = read('./PendingOrdersPage.jsx');
const pickupsSource = read('./PendingPickupsPage.jsx');
const creditSource = read('./CreditReceivablesPage.jsx');
const paidSource = read('../components/credit/CreditReceivablesPaidSection.jsx');

describe('Operational lists — server pagination wiring', () => {
  it('1. Pending Orders requests page 25 with the applied search and renders "pedidos"', () => {
    assert.match(ordersSource, /const pageSize = 25;/);
    assert.match(ordersSource, /limit: pageSize/);
    assert.match(ordersSource, /offset: \(currentPage - 1\) \* pageSize/);
    assert.match(ordersSource, /search: appliedSearch/);
    assert.match(ordersSource, /itemLabel="pedidos"/);
    assert.match(ordersSource, /useDebounce\(searchQuery, 300\)/);
    assert.doesNotMatch(ordersSource, /loadMore|hasMore|pageOffset/);
  });

  it('2. Pending Orders resets to page 1 and clears the expanded selection on page changes', () => {
    assert.match(ordersSource, /setAppliedSearch\(debouncedSearch\.trim\(\)\);\s*setCurrentPage\(1\);/);
    assert.match(ordersSource, /setExpandedSaleId\(null\);\s*setSelectedSaleId\(null\);\s*setCurrentPage\(page\);/);
  });

  it('3. Pending Pickups requests page 25, shows the server total and renders "retiros"', () => {
    assert.match(pickupsSource, /const PAGE_SIZE = 25;/);
    assert.match(pickupsSource, /limit: PAGE_SIZE/);
    assert.match(pickupsSource, /offset: \(currentPage - 1\) \* PAGE_SIZE/);
    assert.match(pickupsSource, /search: appliedSearch/);
    assert.match(pickupsSource, /itemLabel="retiros"/);
    assert.match(pickupsSource, /\{totalCount\} \{totalCount === 1 \? 'Pedido' : 'Pedidos'\}/);
    assert.doesNotMatch(pickupsSource, /loadMore|hasMore|pageOffset|filteredPickups/);
  });

  it('4. Credit pending sends page/pageSize, resets filters and renders "deudas"', () => {
    assert.match(creditSource, /const pageSize = 25;/);
    assert.match(creditSource, /page: currentPage/);
    assert.match(creditSource, /pageSize,/);
    assert.match(creditSource, /itemLabel="deudas"/);
    assert.match(creditSource, /setStatus\(value\);\s*setCurrentPage\(1\);/);
    assert.match(creditSource, /setOverdueOnly\(checked\);\s*setCurrentPage\(1\);/);
    assert.match(creditSource, /setAppliedSearch\(debouncedSearch\.trim\(\)\);\s*setCurrentPage\(1\);/);
  });

  it('5. Credit paid replaces the previous/next footer with the shared Pagination', () => {
    assert.match(paidSource, /<Pagination/);
    assert.match(paidSource, /itemLabel=\{mode === 'invoice' \? 'deudas' : 'abonos'\}/);
    assert.match(paidSource, /currentPage=\{page\}/);
    assert.match(paidSource, /onPageChange=\{setPage\}/);
    assert.match(paidSource, /loading=\{loading\}/);
    assert.doesNotMatch(paidSource, /hasMore/);
    assert.doesNotMatch(paidSource, /className="credit-paid-pagination"/);
  });
});
