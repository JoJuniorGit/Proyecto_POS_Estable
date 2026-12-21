import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pagePath = path.resolve(__dirname, 'RegisterPage.jsx');
const source = fs.readFileSync(pagePath, 'utf-8');

describe('RegisterPage — SignalR coalescing and history reload guard', () => {
  it('1. coalesces onCashDrawerChanged bursts and cancels the timer on cleanup', () => {
    assert.match(source, /import\s*\{\s*createCoalescedTrigger\s*\}\s*from\s*'\.\.\/utils\/signalrDebounce'/);
    assert.match(source, /const\s+trigger\s*=\s*createCoalescedTrigger\(\(\)\s*=>\s*\{\s*loadSession\(\{\s*includeHistory:\s*false\s*\}\);?\s*\}\)/);
    assert.match(source, /window\.addEventListener\('onCashDrawerChanged',\s*handleCashDrawerChanged\)/);
    assert.match(source, /window\.removeEventListener\('onCashDrawerChanged',\s*handleCashDrawerChanged\)/);
    assert.match(source, /trigger\.cancel\(\)/);
  });

  it('2. skips history?limit=300 on SignalR ticks and preserves existing rows', () => {
    assert.match(source, /const\s+shouldFetchHistory\s*=\s*canViewTheoreticalBalance\s*&&\s*includeHistory/);
    assert.match(source, /Promise\.resolve\(includeHistory\s*\?\s*\[\]\s*:\s*null\)/);
    assert.match(source, /if\s*\(historyData\s*!==\s*null\)\s*\{\s*historyDirtyRef\.current\s*=\s*false;\s*setHistoryTransactions\(historyData\s*\|\|\s*\[\]\);/);
  });

  it('3. marks history dirty on SignalR events and reloads it when returning to the movements tab', () => {
    assert.match(source, /historyDirtyRef\.current\s*=\s*true;\s*trigger\.schedule\(\)/);
    assert.match(source, /if\s*\(historyDirtyRef\.current\)\s*\{\s*loadSession\(\{\s*includeHistory:\s*true\s*\}\);/);
  });
});
