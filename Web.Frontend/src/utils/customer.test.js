import { describe, it } from 'node:test';
import assert from 'node:assert';
import React from 'react';
import { renderToString } from 'react-dom/server';
import {
  GENERIC_CUSTOMER_DOCUMENT,
  GENERIC_CUSTOMER_NAME_PREFIXES,
  hasGenericCustomerMarker,
  isDefaultCustomer,
  isDefaultSaleCustomer,
} from './customer.js';
import { computeCheckoutGate } from '../components/checkout/CheckoutModal.jsx';
import { computeCreditCheckoutState, CREDIT_STATUS } from '../components/credit/creditLogic.js';
import { isEligibleCustomer } from '../components/credit/RegisterAdvanceModal.jsx';
import CustomerSelectorCard from '../components/checkout/CustomerSelectorCard.jsx';

describe('Exact generic customer detection [Lote 15A]', () => {
  it('1. allows "Comercial General C.A." (isDefault: false, J-12345678) for credit and custody', () => {
    const comercialGeneral = {
      id: 15,
      name: 'Comercial General C.A.',
      cedulaOrRif: 'J-12345678',
      isDefault: false,
    };

    assert.strictEqual(GENERIC_CUSTOMER_DOCUMENT, 'V-00000000');
    assert.deepStrictEqual(GENERIC_CUSTOMER_NAME_PREFIXES, ['consumidor final', 'cliente general']);
    assert.strictEqual(hasGenericCustomerMarker(comercialGeneral), false);
    assert.strictEqual(isDefaultCustomer(comercialGeneral), false);

    const sale = {
      id: 50,
      customerId: 15,
      customerName: 'Comercial General C.A.',
      customerCedula: 'J-12345678',
      customer: comercialGeneral,
    };
    const isDefaultCust = isDefaultSaleCustomer(sale);
    assert.strictEqual(isDefaultCust, false);

    const custodyGate = computeCheckoutGate({
      preview: { isFullyPaid: true, roundingAdjustment: 0 },
      previewSignature: 'sig',
      currentSignature: 'sig',
      previewFailed: false,
      hasValidPayments: true,
      isOverrideSale: false,
      isDefaultCust,
      isPendingPickup: true,
    });
    assert.strictEqual(custodyGate.isCustodyAllowed, true);
    assert.strictEqual(custodyGate.canFinalize, true);

    const creditState = computeCreditCheckoutState({
      hasRegisteredCustomer: Boolean(sale.customerId) && !isDefaultCust,
      profile: {
        isActive: true,
        isCreditEnabled: true,
        creditStatus: CREDIT_STATUS.ACTIVE,
        overdueCount: 0,
        availableCreditUSD: 500,
      },
      isPreviewFresh: true,
      previewRemainingUSD: 40,
      previewRemainingBsS: 2000,
    });
    assert.strictEqual(creditState.profileBlockMessage, null);
    assert.strictEqual(creditState.canFinalize, true);
  });

  it('2. blocks "Cliente General" (isDefault: true), V-00000000, and "Consumidor Final"', () => {
    const blockedCustomers = [
      { id: 1, name: 'Cliente General', cedulaOrRif: 'V-00000000', isDefault: true },
      { id: 2, name: 'Cliente General', cedulaOrRif: 'J-99999999', isDefault: false },
      { id: 3, name: 'Consumidor Final', cedulaOrRif: 'V-00000000', isDefault: true },
      { id: 4, name: 'Juan Perez', cedulaOrRif: 'V-00000000', isDefault: false },
      { id: 5, name: 'Walk-in', cedulaOrRif: 'J-11111111', isDefault: true },
      null,
    ];

    for (const customer of blockedCustomers) {
      assert.strictEqual(isDefaultCustomer(customer), true);
      const sale = customer
        ? { id: 60, customerId: customer.id, customerName: customer.name, customerCedula: customer.cedulaOrRif, customer }
        : { id: 60, customerId: null, customerName: null };
      const isDefaultCust = isDefaultSaleCustomer(sale);
      assert.strictEqual(isDefaultCust, true);

      const custodyGate = computeCheckoutGate({
        preview: { isFullyPaid: true, roundingAdjustment: 0 },
        previewSignature: 'sig',
        currentSignature: 'sig',
        previewFailed: false,
        hasValidPayments: true,
        isOverrideSale: false,
        isDefaultCust,
        isPendingPickup: true,
      });
      assert.strictEqual(custodyGate.isCustodyAllowed, false);
      assert.strictEqual(custodyGate.canFinalize, false);

      const creditState = computeCreditCheckoutState({
        hasRegisteredCustomer: Boolean(sale.customerId) && !isDefaultCust,
        profile: { isActive: true, isCreditEnabled: true, creditStatus: CREDIT_STATUS.ACTIVE, overdueCount: 0, availableCreditUSD: 500 },
      });
      assert.strictEqual(creditState.canFinalize, false);
    }
  });

  it('3. CustomerSelectorCard renders Comercial General C.A. as real customer and blocks Cliente General', () => {
    const realHtml = renderToString(
      <CustomerSelectorCard
        currentCustomer={{ id: 15, name: 'Comercial General C.A.', cedulaOrRif: 'J-12345678', isDefault: false }}
        isPendingPickup
        onSelectCustomer={() => {}}
      />
    ).replace(/<!--[\s\S]*?-->/g, '');
    assert.match(realHtml, /Comercial General C\.A\./);
    assert.match(realHtml, /J-12345678/);
    assert.doesNotMatch(realHtml, /Mercancía en custodia requiere asignar un cliente identificado/);

    const defaultHtml = renderToString(
      <CustomerSelectorCard
        currentCustomer={{ id: 1, name: 'Cliente General', cedulaOrRif: 'V-00000000', isDefault: true }}
        isPendingPickup
        onSelectCustomer={() => {}}
      />
    ).replace(/<!--[\s\S]*?-->/g, '');
    assert.match(defaultHtml, /Consumidor Final \(V-00000000\)/);
    assert.match(defaultHtml, /Mercancía en custodia requiere asignar un cliente identificado/);
  });

  it('4. accented generic prefixes match, accented real businesses do not', () => {
    assert.strictEqual(
      hasGenericCustomerMarker({ id: 6, name: 'Cliente Generál', cedulaOrRif: 'J-99999999', isDefault: false }),
      true
    );
    assert.strictEqual(
      hasGenericCustomerMarker({ id: 7, name: 'Consumidór Final', cedulaOrRif: 'J-99999999', isDefault: false }),
      true
    );
    assert.strictEqual(
      hasGenericCustomerMarker({ id: 8, name: 'Comercial Generál C.A.', cedulaOrRif: 'J-12345678', isDefault: false }),
      false
    );
    assert.strictEqual(
      hasGenericCustomerMarker({ id: 15, name: 'Comercial General C.A.', cedulaOrRif: 'J-12345678', isDefault: false }),
      false
    );
  });

  it('5. RegisterAdvanceModal eligibility keeps Comercial General C.A. and excludes exact generic markers', () => {
    assert.strictEqual(
      isEligibleCustomer({ id: 15, name: 'Comercial General C.A.', cedulaOrRif: 'J-12345678', isDefault: false }),
      true
    );
    assert.strictEqual(
      isEligibleCustomer({ id: 2, name: 'Cliente General', cedulaOrRif: 'J-99999999', isDefault: false }),
      false
    );
    assert.strictEqual(
      isEligibleCustomer({ id: 3, name: 'Juan Perez', cedulaOrRif: 'V-00000000', isDefault: false }),
      false
    );
  });
});
