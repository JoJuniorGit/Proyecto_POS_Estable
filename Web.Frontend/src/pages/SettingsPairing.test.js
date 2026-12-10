import { describe, it } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import React from 'react';
import SettingsPairing, { buildPairingPayload, formatCertThumbprint } from './SettingsPairing';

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
