import { describe, test } from 'node:test';
import assert from 'node:assert';
import { renderToString } from 'react-dom/server';
import { AuthProvider } from '../../context/AuthContext';
import { MonetaryProfileProvider } from '../../context/MonetaryProfileContext';
import ResourceLockBadge from './ResourceLockBadge';
import ResourceLockBanner from './ResourceLockBanner';
import OrderDetailModal from './OrderDetailModal';

describe('ResourceLock components [SSR]', () => {
  test('ResourceLockBadge renders violet own-session badge and amber foreign-lock badge', () => {
    const mineHtml = renderToString(
      <ResourceLockBadge activeClaim={{ isActive: true, isOwnedByCurrentSession: true, claimedByTerminal: 'Caja Web' }} />
    );
    assert.match(mineHtml, /rsc-lock-badge--mine/);
    assert.match(mineHtml, /En gestión \(tú\)/);

    const otherHtml = renderToString(
      <ResourceLockBadge
        activeClaim={{
          isActive: true,
          isOwnedByCurrentSession: false,
          claimedByUser: 'Luis',
          claimedByTerminal: 'CAJA-04',
        }}
      />
    );
    assert.match(otherHtml, /rsc-lock-badge--other/);
    assert.match(otherHtml, /En gestión · Luis \/ CAJA-04/);
  });

  test('ResourceLockBanner renders force-release action only when canForceRelease is true', () => {
    const claim = {
      isActive: true,
      isOwnedByCurrentSession: false,
      claimedByUser: 'Ana',
      claimedByTerminal: 'CAJA-02',
    };

    const cashierHtml = renderToString(
      <ResourceLockBanner activeClaim={claim} canForceRelease={false} onForceRelease={() => {}} />
    );
    assert.match(cashierHtml, /Modo solo lectura/);
    assert.doesNotMatch(cashierHtml, /Forzar liberación/);

    const adminHtml = renderToString(
      <ResourceLockBanner activeClaim={claim} canForceRelease onForceRelease={() => {}} />
    );
    assert.match(adminHtml, /Forzar liberación/);
  });

  test('OrderDetailModal renders injected lockBanner inside body', () => {
    const html = renderToString(
      <AuthProvider>
        <MonetaryProfileProvider initialProfile={{ mode: 'Dual', primaryCurrencyCode: 'USD', secondaryCurrencyCode: 'VES' }}>
          <OrderDetailModal
            isOpen
            onClose={() => {}}
            detail={{
              title: 'Factura N° 000010',
              customerName: 'Cliente Demo',
              operatorLabel: 'Cajero',
              operatorName: 'Ana',
              items: [],
              primaryTotal: 50,
              localTotal: 2500,
            }}
            lockBanner={(
              <ResourceLockBanner
                activeClaim={{
                  isActive: true,
                  isOwnedByCurrentSession: false,
                  claimedByUser: 'Ana',
                  claimedByTerminal: 'CAJA-02',
                }}
                canForceRelease
                onForceRelease={() => {}}
              />
            )}
          />
        </MonetaryProfileProvider>
      </AuthProvider>
    );

    assert.match(html, /resource-lock-banner/);
    assert.match(html, /Forzar liberación/);
  });
});
