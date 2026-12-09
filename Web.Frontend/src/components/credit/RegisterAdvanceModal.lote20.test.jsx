import { describe, it } from 'node:test';
import assert from 'node:assert';
import { isEligibleCustomer } from './RegisterAdvanceModal.jsx';

describe('RegisterAdvanceModal — exact generic-customer eligibility (Lote 20)', () => {
  it('1. keeps "Comercial General C.A." as an eligible registered customer', () => {
    assert.strictEqual(
      isEligibleCustomer({
        id: 15,
        name: 'Comercial General C.A.',
        cedulaOrRif: 'J-12345678',
        isDefault: false,
        isActive: true,
      }),
      true
    );
  });

  it('2. excludes only exact generic markers and inactive customers', () => {
    assert.strictEqual(
      isEligibleCustomer({ id: 2, name: 'Cliente General', cedulaOrRif: 'J-99999999', isDefault: false }),
      false
    );
    assert.strictEqual(
      isEligibleCustomer({ id: 3, name: 'Juan Perez', cedulaOrRif: 'V-00000000', isDefault: false }),
      false
    );
    assert.strictEqual(
      isEligibleCustomer({ id: 1, name: 'Consumidor Final', cedulaOrRif: 'V-00000000', isDefault: true }),
      false
    );
    assert.strictEqual(
      isEligibleCustomer({ id: 4, name: 'Cliente Inactivo', cedulaOrRif: 'V-12345678', isDefault: false, isActive: false }),
      false
    );
  });
});
