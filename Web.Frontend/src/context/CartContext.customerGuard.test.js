import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { updateCustomerWithGuard } from './CartContext.jsx';

function createDeferred() {
  let resolve;
  let reject;
  const promise = new Promise((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe('CartContext.updateCustomer race guard', () => {
  it('1. returns early without calling request or setters when saleId is falsy', async () => {
    const requestIdRef = { current: 0 };
    let called = false;
    const loadingCalls = [];
    const errorCalls = [];
    const saleCalls = [];

    const result = await updateCustomerWithGuard({
      saleId: null,
      customerId: 10,
      requestIdRef,
      updateCustomerRequest: async () => {
        called = true;
        return {};
      },
      setCurrentSale: (v) => saleCalls.push(v),
      setLoading: (v) => loadingCalls.push(v),
      setError: (v) => errorCalls.push(v),
    });

    assert.equal(result, undefined);
    assert.equal(called, false);
    assert.equal(requestIdRef.current, 0);
    assert.deepEqual(saleCalls, []);
    assert.deepEqual(loadingCalls, []);
    assert.deepEqual(errorCalls, []);
  });

  it('2. discards slower request A when faster request B resolves first', async () => {
    const requestIdRef = { current: 0 };
    const deferredA = createDeferred();
    const deferredB = createDeferred();
    let currentSale = { id: 7, customerId: null };
    const loadingHistory = [];
    const errorHistory = [];

    const setCurrentSale = (sale) => {
      currentSale = sale;
    };
    const setLoading = (value) => loadingHistory.push(value);
    const setError = (value) => errorHistory.push(value);

    const promiseA = updateCustomerWithGuard({
      saleId: 7,
      customerId: 10,
      requestIdRef,
      updateCustomerRequest: () => deferredA.promise,
      setCurrentSale,
      setLoading,
      setError,
    });

    const promiseB = updateCustomerWithGuard({
      saleId: 7,
      customerId: 20,
      requestIdRef,
      updateCustomerRequest: () => deferredB.promise,
      setCurrentSale,
      setLoading,
      setError,
    });

    const saleB = { id: 7, customerId: 20, customerName: 'Cliente B' };
    deferredB.resolve(saleB);
    const resultB = await promiseB;

    assert.deepEqual(resultB, saleB);
    assert.deepEqual(currentSale, saleB);
    assert.deepEqual(loadingHistory, [true, true, false]);
    assert.deepEqual(errorHistory, [null, null]);

    const saleA = { id: 7, customerId: 10, customerName: 'Cliente A' };
    deferredA.resolve(saleA);
    const resultA = await promiseA;

    assert.equal(resultA, null);
    assert.deepEqual(currentSale, saleB);
    assert.deepEqual(loadingHistory, [true, true, false]);
    assert.deepEqual(errorHistory, [null, null]);
  });

  it('3. ignores stale rejection when a newer request already took over, and sets error for active request', async () => {
    const requestIdRef = { current: 0 };
    const deferredA = createDeferred();
    const deferredB = createDeferred();
    const loadingHistory = [];
    const errorHistory = [];

    const promiseA = updateCustomerWithGuard({
      saleId: 7,
      customerId: 10,
      requestIdRef,
      updateCustomerRequest: () => deferredA.promise,
      setLoading: (v) => loadingHistory.push(v),
      setError: (v) => errorHistory.push(v),
    });

    const promiseB = updateCustomerWithGuard({
      saleId: 7,
      customerId: 20,
      requestIdRef,
      updateCustomerRequest: () => deferredB.promise,
      setLoading: (v) => loadingHistory.push(v),
      setError: (v) => errorHistory.push(v),
    });

    deferredA.reject(new Error('Fallo obsoleto A'));
    const resultA = await promiseA;

    assert.equal(resultA, undefined);
    assert.deepEqual(errorHistory, [null, null]);
    assert.deepEqual(loadingHistory, [true, true]);

    deferredB.reject(new Error('Fallo activo B'));
    const resultB = await promiseB;

    assert.equal(resultB, undefined);
    assert.deepEqual(errorHistory, [null, null, 'Fallo activo B']);
    assert.deepEqual(loadingHistory, [true, true, false]);
  });
});
