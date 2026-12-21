import { describe, it } from 'node:test';
import assert from 'node:assert';
import {
  SIGNALR_REFRESH_DEBOUNCE_MS,
  createCoalescedTrigger,
} from './signalrDebounce.js';

function wait(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

describe('signalrDebounce — createCoalescedTrigger', () => {
  it('1. default debounce delay stays within 500-800 ms', () => {
    assert.ok(
      SIGNALR_REFRESH_DEBOUNCE_MS >= 500 && SIGNALR_REFRESH_DEBOUNCE_MS <= 800,
      `Expected delay in 500-800 ms, got ${SIGNALR_REFRESH_DEBOUNCE_MS}`
    );
  });

  it('2. coalesces a burst of events into a single trailing invocation', async () => {
    let calls = 0;
    const trigger = createCoalescedTrigger(() => {
      calls += 1;
    }, 30);

    trigger.schedule();
    trigger.schedule();
    trigger.schedule();
    assert.strictEqual(calls, 0);

    await wait(60);
    assert.strictEqual(calls, 1);
  });

  it('3. cancels a pending invocation before it fires', async () => {
    let calls = 0;
    const trigger = createCoalescedTrigger(() => {
      calls += 1;
    }, 30);

    trigger.schedule();
    trigger.cancel();

    await wait(60);
    assert.strictEqual(calls, 0);
  });

  it('4. fires once per separated burst', async () => {
    let calls = 0;
    const trigger = createCoalescedTrigger(() => {
      calls += 1;
    }, 25);

    trigger.schedule();
    trigger.schedule();
    await wait(50);
    assert.strictEqual(calls, 1);

    trigger.schedule();
    await wait(50);
    assert.strictEqual(calls, 2);
  });
});
