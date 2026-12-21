export const SIGNALR_REFRESH_DEBOUNCE_MS = 600;

/**
 * Coalesces bursts of SignalR events into a single trailing invocation.
 * Call `cancel()` in the effect cleanup to avoid firing after unmount.
 *
 * @param {() => void} callback
 * @param {number} [delayMs]
 * @returns {{ schedule: () => void, cancel: () => void }}
 */
export function createCoalescedTrigger(callback, delayMs = SIGNALR_REFRESH_DEBOUNCE_MS) {
  let timerId = null;

  const schedule = () => {
    if (timerId !== null) {
      clearTimeout(timerId);
    }
    timerId = setTimeout(() => {
      timerId = null;
      callback();
    }, delayMs);
  };

  const cancel = () => {
    if (timerId !== null) {
      clearTimeout(timerId);
      timerId = null;
    }
  };

  return { schedule, cancel };
}
