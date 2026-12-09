import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import BackupsSection from './BackupsSection.jsx';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const source = fs.readFileSync(path.resolve(__dirname, 'BackupsSection.jsx'), 'utf-8');

describe('BackupsSection — render and 503 failure refresh wiring', () => {
  it('1. renders admin backup controls without throwing and returns empty for non-admin', () => {
    const adminHtml = renderToString(<BackupsSection isAdmin />);
    assert.match(adminHtml, /Respaldos de Base de Datos/);
    assert.match(adminHtml, /Respaldar Ahora/);
    assert.match(adminHtml, /Probar Restauración/);

    const nonAdminHtml = renderToString(<BackupsSection isAdmin={false} />);
    assert.equal(nonAdminHtml, '');
  });

  it('2. extracts 503 backupLog error and refreshes history with suppressError on run and verify failures', () => {
    assert.match(
      source,
      /handleRunBackup[\s\S]*?catch \(err\) \{\s*setError\(extractBackupErrorMessage\(err, 'No se pudo ejecutar el respaldo\.'\)\);\s*await loadOverview\(undefined, \{ suppressError: true \}\);/
    );
    assert.match(
      source,
      /handleVerify[\s\S]*?catch \(err\) \{\s*setError\(extractBackupErrorMessage\(err, 'No se pudo ejecutar la verificación\.'\)\);\s*await loadOverview\(undefined, \{ suppressError: true \}\);/
    );
    assert.match(
      source,
      /loadOverview[\s\S]*?if \(err\?\.name !== 'AbortError' && !suppressError\)/
    );
  });
});
