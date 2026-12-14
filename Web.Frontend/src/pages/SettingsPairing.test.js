import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsPairing, { buildPairingPayload, formatCertThumbprint, isLoopbackAddress } from './SettingsPairing';

const THUMBPRINT = 'A1'.repeat(32);

const PAIRING_INFO = {
  isHttpsEnabled: true,
  httpsPort: 5001,
  primaryIpAddress: '192.168.1.10',
  qrPayload: `https://192.168.1.10:5001/?paired=true&pair=ABC123&thumbprint=${THUMBPRINT}`,
  certThumbprint: THUMBPRINT,
  networkInterfaces: [{ name: 'Wi-Fi', ipAddress: '192.168.1.10', isPrimary: true }],
};

describe('SettingsPairing TLS thumbprint', () => {
  it('formats the server thumbprint in groups of two', () => {
    assert.strictEqual(formatCertThumbprint(THUMBPRINT), 'A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1:A1');
  });

  it('preserves pair and thumbprint parameters when rebuilding the active payload', () => {
    const payload = buildPairingPayload('https://192.168.1.10:5001', PAIRING_INFO.qrPayload);

    assert.match(payload, /^https:\/\/192\.168\.1\.10:5001\/\?paired=true&pair=ABC123&thumbprint=A1A1/);
  });

  it('falls back to the plain payload when no QR payload is available', () => {
    assert.strictEqual(
      buildPairingPayload('https://192.168.1.10:5001', ''),
      'https://192.168.1.10:5001/?paired=true'
    );
  });

  it('renders the formatted thumbprint for manual comparison', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={PAIRING_INFO} setPairingInfo={() => {}} />
    );

    assert.match(html, /Huella TLS SHA-256/);
    assert.match(html, /A1:A1:A1:/);
  });

  it('renders safely when pairing info has no thumbprint', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={{ isHttpsEnabled: false }} setPairingInfo={() => {}} />
    );

    assert.doesNotMatch(html, /Huella TLS SHA-256/);
  });

  it('renders an explicit QR placeholder when HTTPS is unavailable', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={{ isHttpsEnabled: false }} setPairingInfo={() => {}} />
    );

    assert.match(html, /QR no disponible sin HTTPS/);
  });
});

describe('SettingsPairing HTTPS copy', () => {
  it('invites the operator formally when the QR is available', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={PAIRING_INFO} setPairingInfo={() => {}} />
    );

    assert.match(html, /Apunte con la cámara de su teléfono o tablet para abrir y sincronizar el Punto de Venta\./);
    assert.doesNotMatch(html, /Apunta con la cámara/);
  });

  it('replaces the invitation with an HTTPS instruction when HTTPS is unavailable', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={{ isHttpsEnabled: false }} setPairingInfo={() => {}} />
    );

    assert.doesNotMatch(html, /Apunte con la cámara/);
    assert.match(html, /Habilite HTTPS en el servidor/);
  });

  it('disables the URL copy button with a neutral class when no URL exists', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={{ isHttpsEnabled: false }} setPairingInfo={() => {}} />
    );

    assert.match(html, /class="[^"]*set-copy-btn--inactive[^"]*"[^>]*disabled/);
    assert.doesNotMatch(html, /ent-btn-primary/);
  });

  it('keeps the URL copy button primary when a URL exists', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={PAIRING_INFO} setPairingInfo={() => {}} />
    );

    assert.match(html, /ent-btn-primary[^"]*set-copy-btn/);
    assert.doesNotMatch(html, /set-copy-btn--inactive/);
  });

  it('renders the no-HTTPS URL state in muted sans-serif instead of the mono block', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={{ isHttpsEnabled: false }} setPairingInfo={() => {}} />
    );

    assert.match(html, /class="set-pairing-url-state"[^>]*>Habilite HTTPS en el servidor/);
    assert.doesNotMatch(html, /class="set-code"[^>]*>Habilite HTTPS en el servidor/);
  });
});

describe('SettingsPairing labels and loopback pill', () => {
  it('renders every label without a trailing colon', () => {
    const html = renderToString(
      <SettingsPairing
        pairingInfo={{
          ...PAIRING_INFO,
          networkInterfaces: [
            { name: 'Wi-Fi', ipAddress: '192.168.1.10', isPrimary: true },
            { name: 'Ethernet', ipAddress: '10.0.0.5' },
          ],
        }}
        setPairingInfo={() => {}}
      />
    );

    for (const label of [
      'Adaptador de Red',
      'Nombre del Servidor / Hostname',
      'Dirección IP Local',
      'URL Completa para Navegador',
      'Huella TLS SHA-256 del Servidor',
    ]) {
      assert.ok(html.includes(label), `missing label: ${label}`);
      assert.ok(!html.includes(`${label}:`), `label keeps trailing colon: ${label}`);
    }
  });

  it('marks a loopback IP as "Solo este equipo"', () => {
    const html = renderToString(
      <SettingsPairing
        pairingInfo={{ ...PAIRING_INFO, primaryIpAddress: '127.0.0.1' }}
        setPairingInfo={() => {}}
      />
    );

    assert.match(html, /Solo este equipo/);
  });

  it('does not mark a private LAN IP as local-only', () => {
    const html = renderToString(
      <SettingsPairing pairingInfo={PAIRING_INFO} setPairingInfo={() => {}} />
    );

    assert.doesNotMatch(html, /Solo este equipo/);
  });
});

describe('isLoopbackAddress', () => {
  it('detects loopback hosts', () => {
    for (const ip of ['localhost', '127.0.0.1', '127.1.2.3', '::1']) {
      assert.strictEqual(isLoopbackAddress(ip), true, `${ip} should be loopback`);
    }
  });

  it('rejects private LAN addresses and empty values', () => {
    for (const ip of ['192.168.1.10', '10.0.0.5', '']) {
      assert.strictEqual(isLoopbackAddress(ip), false, `${ip} should not be loopback`);
    }
  });
});
