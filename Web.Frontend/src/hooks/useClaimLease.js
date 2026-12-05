import { useCallback, useEffect, useRef, useState } from 'react';
import { registerShutdownCleanup } from '../utils/shutdownRegistry';
import { isClaimConflictError } from '../utils/resourceLock';

const DEFAULT_HEARTBEAT_MS = 25000;

/**
 * Reusable exclusivity lease hook (Acquire -> Periodic Heartbeat -> Release -> Force Release).
 * Ensures lock cleanup on unmount, close, switch, or logout without orphan timers.
 */
export function useClaimLease({
  claimFn,
  heartbeatFn,
  releaseFn,
  onConflict,
  onLeaseLost,
  heartbeatMs = DEFAULT_HEARTBEAT_MS,
}) {
  const [activeResourceId, setActiveResourceId] = useState(null);
  const [activeClaim, setActiveClaim] = useState(null);

  const stateRef = useRef({ resourceId: null, claimToken: null });
  const callbacksRef = useRef({ claimFn, heartbeatFn, releaseFn, onConflict, onLeaseLost });
  callbacksRef.current = { claimFn, heartbeatFn, releaseFn, onConflict, onLeaseLost };

  const stopTimerRef = useRef(null);

  const stopHeartbeat = useCallback(() => {
    if (stopTimerRef.current) {
      clearInterval(stopTimerRef.current);
      stopTimerRef.current = null;
    }
  }, []);

  const clearState = useCallback(() => {
    stopHeartbeat();
    stateRef.current = { resourceId: null, claimToken: null };
    setActiveResourceId(null);
    setActiveClaim(null);
  }, [stopHeartbeat]);

  const releaseActive = useCallback(async () => {
    const { resourceId, claimToken } = stateRef.current;
    clearState();
    if (resourceId === null || resourceId === undefined) return;
    try {
      await callbacksRef.current.releaseFn(resourceId, { claimToken, force: false });
    } catch {
      // ignore cleanup failures
    }
  }, [clearState]);

  const startHeartbeat = useCallback((resourceId, claimToken) => {
    stopHeartbeat();
    if (!claimToken || !callbacksRef.current.heartbeatFn) return;

    stopTimerRef.current = setInterval(async () => {
      if (stateRef.current.resourceId !== resourceId || stateRef.current.claimToken !== claimToken) {
        stopHeartbeat();
        return;
      }

      try {
        const renewed = await callbacksRef.current.heartbeatFn(resourceId, claimToken);
        if (renewed && stateRef.current.resourceId === resourceId) {
          setActiveClaim(renewed);
        }
      } catch (err) {
        if (isClaimConflictError(err)) {
          clearState();
          callbacksRef.current.onLeaseLost?.(resourceId, err);
        }
      }
    }, heartbeatMs);
  }, [clearState, heartbeatMs, stopHeartbeat]);

  const acquire = useCallback(async (resourceId, options = {}) => {
    if (stateRef.current.resourceId !== null && stateRef.current.resourceId !== resourceId) {
      await releaseActive();
    }

    try {
      const claim = await callbacksRef.current.claimFn(resourceId, options);
      if (!claim) {
        clearState();
        return null;
      }

      const token = claim.claimToken ?? claim.ClaimToken ?? null;
      stateRef.current = { resourceId, claimToken: token };
      setActiveResourceId(resourceId);
      setActiveClaim(claim);
      startHeartbeat(resourceId, token);
      return claim;
    } catch (err) {
      clearState();
      if (isClaimConflictError(err)) {
        callbacksRef.current.onConflict?.(resourceId, err);
      }
      throw err;
    }
  }, [clearState, releaseActive, startHeartbeat]);

  const forceRelease = useCallback(async (resourceId) => {
    await callbacksRef.current.releaseFn(resourceId, { claimToken: null, force: true });
    if (stateRef.current.resourceId === resourceId) {
      clearState();
    }
  }, [clearState]);

  const clearAfterCompletion = useCallback((resourceId) => {
    if (resourceId === undefined || stateRef.current.resourceId === resourceId) {
      clearState();
    }
  }, [clearState]);

  const getTokenFor = useCallback((resourceId) => {
    if (stateRef.current.resourceId !== resourceId) return null;
    return stateRef.current.claimToken;
  }, []);

  useEffect(() => {
    const unregister = registerShutdownCleanup(() => {
      const { resourceId, claimToken } = stateRef.current;
      clearState();
      if (resourceId !== null && resourceId !== undefined) {
        Promise.resolve(callbacksRef.current.releaseFn(resourceId, { claimToken, force: false })).catch(() => {});
      }
    });

    return () => {
      unregister();
      const { resourceId, claimToken } = stateRef.current;
      clearState();
      if (resourceId !== null && resourceId !== undefined) {
        Promise.resolve(callbacksRef.current.releaseFn(resourceId, { claimToken, force: false })).catch(() => {});
      }
    };
  }, [clearState]);

  return {
    activeResourceId,
    activeClaim,
    activeClaimToken: activeClaim?.claimToken ?? stateRef.current.claimToken,
    acquire,
    releaseActive,
    forceRelease,
    clearAfterCompletion,
    getTokenFor,
  };
}
