// El texto largo de error de cámara debe salir UNA sola vez (en el visor/HUD); la barra de estado
// muestra solo "Cámara inactiva".
import { describe, it } from 'node:test';
import assert from 'node:assert';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { renderToString } from 'react-dom/server';
import React from 'react';
import BarcodeScannerHud from './BarcodeScannerHud.jsx';

const LONG = 'Permiso de cámara denegado: abra el candado del navegador y autorice la cámara.';
const hudProps = { videoRef: { current: null }, isOpen: false, isLaptop: false, starting: false, boundingBoxRef: { current: null } };

describe('BarcodeScannerModal — mensaje de cámara sin duplicar', () => {
  it('1. el HUD en error pinta el texto largo exactamente una vez', () => {
    const html = renderToString(
      <BarcodeScannerHud {...hudProps} status={{ type: 'error', text: LONG }} insecureContextMessage="x" />
    );
    assert.strictEqual(html.split(LONG).length - 1, 1);
  });

  it('2. la barra de estado del modal no repite status.text en error', () => {
    const dir = path.dirname(fileURLToPath(import.meta.url));
    const src = fs.readFileSync(path.join(dir, 'BarcodeScannerModal.jsx'), 'utf-8');
    assert.match(src, /status\.type === 'error' \? 'Cámara inactiva'/);
  });
});
