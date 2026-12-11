// S8 (Bloque 3 — 08 conteo físico): copy formal, filtro por defecto y plural exacto de sesiones.
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { formatSessionsCount } from './StockCountPage.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pageSource = fs.readFileSync(path.resolve(__dirname, 'StockCountPage.jsx'), 'utf-8');

describe('Bloque 3 — 08 conteo físico', () => {
  it('formatSessionsCount pluraliza 0/1/{n} sesiones', () => {
    assert.strictEqual(formatSessionsCount(0), '0 sesiones');
    assert.strictEqual(formatSessionsCount(1), '1 sesión');
    assert.strictEqual(formatSessionsCount(2), '2 sesiones');
  });

  it('usa el copy formal del estado vacío y el filtro Todos los estados', () => {
    assert.strictEqual(
      (pageSource.match(/Cree una nueva sesión para iniciar el conteo ciego por escáner\./g) || []).length,
      1,
    );
    assert.strictEqual((pageSource.match(/Todos los estados/g) || []).length, 1);
    assert.match(pageSource, /Cambie el filtro/);
    assert.match(pageSource, /Pruebe con otro nombre/);
    assert.match(pageSource, /Escanee o escriba/);
  });

  it('no conserva el copy informal ni el filtro anterior', () => {
    assert.doesNotMatch(pageSource, /Crea una nueva sesión/);
    assert.doesNotMatch(pageSource, /Escanea o escriba/);
    assert.doesNotMatch(pageSource, /Prueba con otro nombre/);
    assert.doesNotMatch(pageSource, /Cambia el filtro/);
  });

  it('el filtro de estado arranca vacío (Todos los estados)', () => {
    assert.match(pageSource, /const \[statusFilter, setStatusFilter\] = useState\(''\);/);
  });
});
