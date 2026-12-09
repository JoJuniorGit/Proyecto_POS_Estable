import { rawSnapshotArrays, snapshotChecksumFromRaw } from '../domain/checksum';
import type { LocalStore, SnapshotData } from '../db/store';
import type { HubApi } from '../api/client';
import { HubForbiddenError, HubUnavailableError, SessionExpiredError } from '../api/client';
import type { SyncPushItemResult, SyncSnapshotDto, SyncSnapshotProductDto } from '../api/types';
import { SYNC_ENTITY_TYPES } from '../api/payloads';

export const SNAPSHOT_PAGE_SIZE = 500;
export const PULL_PAGE_SIZE = 200;
export const PUSH_BATCH_SIZE = 200;
const MAX_SNAPSHOT_PAGES = 10_000;
const MAX_PULL_PAGES = 1_000;
const MAX_PUSH_BATCHES = 50;

export interface SyncResult {
  snapshotCompleted: boolean;
  pushed: number;
  pulled: number;
  applied: number;
  cursor: number;
}

export class SnapshotIntegrityError extends Error {}

/**
 * Protocol engine (handoff 01/02/03/04): snapshot + checksum, outbox push in two phases
 * (Product first, so a SKU merge retargets pending prices/sales), then pull by cursor.
 * Idempotent by clientChangeId; the hub stores the replayed result.
 */
export class SyncEngine {
  constructor(
    private readonly store: LocalStore,
    private readonly clock: () => Date = () => new Date(),
  ) {}

  async sync(api: HubApi, deviceId: string): Promise<SyncResult> {
    try {
      let snapshotCompleted = false;
      let state = await this.store.getSnapshotState();

      if (!state.hasSnapshot) {
        await this.bootstrapSnapshot(api, deviceId);
        state = await this.store.getSnapshotState();
        snapshotCompleted = true;
      }

      const pushed = await this.pushAll(api, deviceId);
      const methods = await api.getActivePaymentMethods();
      await this.store.replacePaymentMethods(methods);

      const { pulled, applied, cursor } = await this.pullAll(api, deviceId, state.cursor);
      await this.store.setSyncError(null);
      return { snapshotCompleted, pushed, pulled, applied, cursor };
    } catch (error) {
      const message =
        error instanceof HubUnavailableError || error instanceof SessionExpiredError || error instanceof HubForbiddenError
          ? error.message
          : error instanceof Error
            ? error.message
            : 'Error de sincronización.';
      await this.store.setSyncError(message);
      throw error;
    }
  }

  private async bootstrapSnapshot(api: HubApi, deviceId: string): Promise<void> {
    const products: SyncSnapshotProductDto[] = [];
    let categories: SyncSnapshotDto['categories'] = [];
    let settings: Record<string, string> = {};
    let exchangeRate: SyncSnapshotDto['exchangeRate'] = null;
    let serverSequence = 0;
    let snapshotVersion = '';
    let checksum = '';
    const rawProducts: unknown[] = [];
    const rawCategories: unknown[] = [];

    for (let page = 1; page <= MAX_SNAPSHOT_PAGES; page += 1) {
      const { data, text } = await api.getSnapshotPage(deviceId, page, SNAPSHOT_PAGE_SIZE);
      const raw = rawSnapshotArrays(text);
      if (page === 1) {
        categories = data.categories ?? [];
        settings = data.settings ?? {};
        exchangeRate = data.exchangeRate ?? null;
        rawCategories.push(...raw.categories);
      }
      products.push(...(data.products ?? []));
      rawProducts.push(...raw.products);
      serverSequence = Number(data.serverSequence ?? 0);
      snapshotVersion = data.snapshotVersion ?? '';
      checksum = data.checksum ?? '';
      if (!data.hasMore) break;
    }

    const computed = snapshotChecksumFromRaw(rawProducts, rawCategories);
    if (computed.toLowerCase() !== checksum.toLowerCase()) {
      throw new SnapshotIntegrityError(
        'El checksum del snapshot no coincide con el catálogo reconstruido; no se aplicó nada.',
      );
    }

    const snapshot: SnapshotData = {
      products,
      categories,
      settings,
      exchangeRate,
      serverSequence,
      snapshotVersion,
      checksum,
    };
    await this.store.applySnapshot(snapshot);
  }

  private async pushAll(api: HubApi, deviceId: string): Promise<number> {
    let pushed = 0;
    pushed += await this.pushPhase(api, deviceId, SYNC_ENTITY_TYPES.product);
    pushed += await this.pushPhase(api, deviceId, null);
    return pushed;
  }

  private async pushPhase(api: HubApi, deviceId: string, entityType: string | null): Promise<number> {
    let pushed = 0;
    for (let batch = 0; batch < MAX_PUSH_BATCHES; batch += 1) {
      let due = await this.store.getDueOutbox(PUSH_BATCH_SIZE, entityType ?? undefined);
      if (!entityType) {
        due = due.filter((item) => item.entityType !== SYNC_ENTITY_TYPES.product);
      }
      if (due.length === 0) break;

      const response = await api.push({
        deviceId,
        changes: due.map((item) => ({
          clientChangeId: item.clientChangeId,
          entityType: item.entityType,
          entitySyncId: item.entitySyncId,
          operation: item.operation,
          payload: JSON.parse(item.payloadJson),
          baseSequence: item.baseSequence,
        })),
      });

      const results = new Map<string, SyncPushItemResult>();
      for (const result of response.items ?? []) {
        if (!results.has(result.clientChangeId)) results.set(result.clientChangeId, result);
      }

      for (const item of due) {
        const result = results.get(item.clientChangeId);
        if (!result) {
          await this.store.markOutboxResult(
            item.clientChangeId,
            'pending',
            'El hub no devolvió resultado para el cambio; se reintentará.',
            new Date(this.clock().getTime() + 5 * 60_000).toISOString(),
            null,
          );
          continue;
        }
        pushed += 1;
        await this.applyPushResult(item, result);
      }

      if (due.length < PUSH_BATCH_SIZE) break;
    }
    return pushed;
  }

  private async applyPushResult(
    item: { clientChangeId: string; entityType: string; entitySyncId: string },
    result: SyncPushItemResult,
  ): Promise<void> {
    const now = this.clock().toISOString();
    const status = result.status ?? 'rejected';

    if (status === 'applied' || status === 'duplicate') {
      if (item.entityType === SYNC_ENTITY_TYPES.product) {
        const outcome = asRecord(result.result);
        if (outcome?.merged === true && typeof outcome.globalSyncId === 'string') {
          await this.store.mergeLocalProduct(item.entitySyncId, outcome.globalSyncId);
        }
        if (outcome?.stale === true) {
          await this.store.requestSnapshotRefresh();
        }
      }

      if (item.entityType === SYNC_ENTITY_TYPES.sale) {
        const outcome = asRecord(result.result);
        await this.store.markSaleSyncResult(
          item.entitySyncId,
          'confirmed',
          numberOrNull(outcome?.saleId),
          numberOrNull(outcome?.invoiceNumber),
          typeof outcome?.businessDay === 'string' ? outcome.businessDay : null,
          null,
          now,
        );
      }

      await this.store.markOutboxResult(item.clientChangeId, status, result.error ?? null, null, now);
      return;
    }

    if (status === 'conflict' || status === 'rejected') {
      const reason =
        result.error?.trim() ||
        (status === 'conflict'
          ? 'El hub dejó la venta en cuarentena.'
          : 'El hub rechazó el cambio; requiere revisión manual.');
      if (item.entityType === SYNC_ENTITY_TYPES.sale) {
        await this.store.markSaleSyncResult(
          item.entitySyncId,
          'quarantined',
          null,
          null,
          null,
          reason,
          null,
        );
      }
      await this.store.markOutboxResult(item.clientChangeId, status, reason, null, null);
      return;
    }

    await this.store.markOutboxResult(
      item.clientChangeId,
      'pending',
      `Estado de push desconocido: ${status}.`,
      new Date(this.clock().getTime() + 5 * 60_000).toISOString(),
      null,
    );
  }

  private async pullAll(
    api: HubApi,
    deviceId: string,
    startCursor: number,
  ): Promise<{ pulled: number; applied: number; cursor: number }> {
    let cursor = startCursor;
    let pulled = 0;
    let applied = 0;

    for (let page = 0; page < MAX_PULL_PAGES; page += 1) {
      const response = await api.pull(deviceId, cursor, PULL_PAGE_SIZE);
      if (!response.changes || response.changes.length === 0) break;
      for (const change of response.changes) {
        await this.store.applyChange(change);
        applied += 1;
      }
      pulled += response.changes.length;
      cursor = response.nextSequence ?? cursor;
      await this.store.setPullCursor(cursor, this.clock().toISOString());
      if (!response.hasMore) break;
    }

    return { pulled, applied, cursor };
  }
}

export function backoffDelayMs(consecutiveFailures: number, jitterMs = 0): number {
  if (consecutiveFailures <= 0) return 0;
  const base = Math.min(30_000 * 2 ** (consecutiveFailures - 1), 300_000);
  return base + Math.max(0, jitterMs);
}

function asRecord(value: unknown): Record<string, unknown> | null {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? (value as Record<string, unknown>)
    : null;
}

function numberOrNull(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}
