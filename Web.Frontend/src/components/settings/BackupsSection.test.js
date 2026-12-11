// Bloque 8 — 20 configuración/sistema: CTAs neutros gateados por cambios válidos y respaldos,
// copy sin pg_dump, selects Enterprise y encabezado de tabla compacto.
import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import BackupsSection, {
  hasBackupFormChanges,
  hasBackupToVerify,
  isBackupScheduleValid,
} from './BackupsSection.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'BackupsSection.jsx'), 'utf-8');
const css = fs.readFileSync(path.resolve(__dirname, 'BackupsSection.css'), 'utf-8');

const VALID_FORM = {
  enabled: true,
  directory: 'C:\\ProgramData\\CommandCenterPOS\\Backups',
  intervalHours: 24,
  preferredLocalTime: '23:30',
  retentionDays: 90,
  weeklyVerifyDayOfWeek: 'Sunday',
  weeklyVerifyLocalTime: '03:00',
};

function buttonFor(html, label) {
  const matcher = new RegExp(
    `<button[^>]*>(?:(?!</button>)[\\s\\S])*?${label}(?:(?!</button>)[\\s\\S])*?</button>`,
  );
  return html.match(matcher)?.[0] ?? '';
}

describe('BackupsSection — render and 503 failure refresh wiring', () => {
  it('1. renders admin backup controls without throwing and returns empty for non-admin', () => {
    const adminHtml = renderToString(<BackupsSection isAdmin />);
    assert.match(adminHtml, /Respaldos de Base de Datos/);
    assert.match(adminHtml, /Respaldar ahora/);
    assert.match(adminHtml, /Probar restauración/);

    const nonAdminHtml = renderToString(<BackupsSection isAdmin={false} />);
    assert.equal(nonAdminHtml, '');
  });

  it('2. extracts 503 backupLog error and refreshes history with suppressError on run and verify failures', () => {
    assert.match(
      source,
      /handleRunBackup[\s\S]*?catch \(err\) \{\s*setError\(extractBackupErrorMessage\(err, 'No se pudo ejecutar el respaldo\.'\)\);\s*await loadOverview\(undefined, \{ suppressError: true \}\);/,
    );
    assert.match(
      source,
      /handleVerify[\s\S]*?catch \(err\) \{\s*setError\(extractBackupErrorMessage\(err, 'No se pudo ejecutar la verificación\.'\)\);\s*await loadOverview\(undefined, \{ suppressError: true \}\);/,
    );
    assert.match(
      source,
      /loadOverview[\s\S]*?if \(err\?\.name !== 'AbortError' && !suppressError\)/,
    );
  });
});

describe('Bloque 8 — 20 configuración/sistema: copy, CTAs y controles', () => {
  it('3. sin pg_dump y con capitalización normal en los CTAs', () => {
    const html = renderToString(<BackupsSection isAdmin />);

    assert.doesNotMatch(html, /pg_dump/);
    assert.match(html, /Respaldar ahora/);
    assert.match(html, /Probar restauración/);
    assert.doesNotMatch(html, /Respaldar Ahora/);
    assert.doesNotMatch(html, /Probar Restauración/);
  });

  it('4. Guardar queda neutro deshabilitado sin cambios válidos y Probar restauración sin respaldos', () => {
    const html = renderToString(<BackupsSection isAdmin />);
    const saveButton = buttonFor(html, 'Guardar');
    const verifyButton = buttonFor(html, 'Probar restauración');

    assert.match(saveButton, /class="ent-btn ent-btn-primary"/);
    assert.match(saveButton, /disabled/);
    assert.match(verifyButton, /class="ent-btn ent-btn-secondary"/);
    assert.match(verifyButton, /disabled/);
    assert.match(verifyButton, /No hay respaldos disponibles para probar la restauración/);
    assert.match(source, /handleSave[\s\S]*?!isBackupScheduleValid\(form\)[\s\S]*?!hasBackupFormChanges\(form, savedForm\)/);
    assert.match(source, /handleVerify[\s\S]*?!hasBackupToVerify\(overview\)/);
  });

  it('5. valida la programación y detecta cambios reales contra lo guardado', () => {
    assert.equal(isBackupScheduleValid(VALID_FORM), true);
    assert.equal(isBackupScheduleValid({ ...VALID_FORM, directory: '   ' }), false);
    assert.equal(isBackupScheduleValid({ ...VALID_FORM, retentionDays: 2 }), false);
    assert.equal(isBackupScheduleValid({ ...VALID_FORM, retentionDays: 8.5 }), false);
    assert.equal(isBackupScheduleValid({ ...VALID_FORM, preferredLocalTime: '25:00' }), false);
    assert.equal(isBackupScheduleValid({ ...VALID_FORM, intervalHours: 7 }), false);
    assert.equal(isBackupScheduleValid({ ...VALID_FORM, weeklyVerifyDayOfWeek: 'Funday' }), false);

    assert.equal(hasBackupFormChanges(VALID_FORM, { ...VALID_FORM }), false);
    assert.equal(hasBackupFormChanges({ ...VALID_FORM, retentionDays: 30 }, VALID_FORM), true);
    assert.equal(hasBackupFormChanges({ ...VALID_FORM, preferredLocalTime: '22:00' }, VALID_FORM), true);
  });

  it('6. habilita Probar restauración solo cuando existe un respaldo verificable', () => {
    assert.equal(hasBackupToVerify(null), false);
    assert.equal(hasBackupToVerify({ history: [] }), false);
    assert.equal(hasBackupToVerify({ history: [{ canDownload: false }] }), false);
    assert.equal(hasBackupToVerify({ history: [{ canDownload: true }] }), true);
    assert.equal(hasBackupToVerify({ lastSuccessfulBackupUtc: '2026-12-10T23:30:00Z' }), true);
  });

  it('7. usa placeholder, selects Enterprise con chevron y thead uppercase compacto', () => {
    const html = renderToString(<BackupsSection isAdmin />);

    assert.match(html, /placeholder="C:\\ProgramData\\CommandCenterPOS\\Backups"/);
    assert.strictEqual((html.match(/class="ent-select"/g) || []).length, 2);
    assert.match(css, /\.backup-field select[\s\S]*?appearance: none/);
    assert.match(css, /background-image: url\("data:image\/svg\+xml/);
    assert.match(css, /\.backup-table th[\s\S]*?font-size: 11px/);
    assert.match(css, /\.backup-table th[\s\S]*?text-transform: uppercase/);
    assert.doesNotMatch(css, /appearance: auto/);
  });
});
