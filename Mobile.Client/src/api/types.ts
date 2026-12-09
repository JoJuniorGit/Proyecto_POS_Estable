import type { components } from './schema';

export type LoginRequest = components['schemas']['LoginRequest'];
export type LoginResultDto = components['schemas']['LoginResultDto'];
export type UserDto = components['schemas']['UserDto'];
export type ClaimPairingRequest = components['schemas']['ClaimPairingRequest'];
export type PairingClaimResponse = components['schemas']['PairingClaimResponse'];
export type ServerPairingInfo = components['schemas']['ServerPairingInfo'];
export type PaymentMethodDto = components['schemas']['PaymentMethodDto'];
export type SyncPushRequest = components['schemas']['SyncPushRequest'];
export type SyncPushItem = components['schemas']['SyncPushItem'];
export type SyncPushItemResult = components['schemas']['SyncPushItemResult'];
export type SyncPushResponse = components['schemas']['SyncPushResponse'];
export type SyncPullResponse = components['schemas']['SyncPullResponse'];
export type SyncChangeDto = components['schemas']['SyncChangeDto'];
export type SyncSnapshotDto = components['schemas']['SyncSnapshotDto'];
export type SyncSnapshotProductDto = components['schemas']['SyncSnapshotProductDto'];
export type SyncSnapshotCategoryDto = components['schemas']['SyncSnapshotCategoryDto'];
export type SyncSnapshotExchangeRateDto = components['schemas']['SyncSnapshotExchangeRateDto'];
export type SyncSnapshotPriceVersionDto = components['schemas']['SyncSnapshotPriceVersionDto'];

/** The C# DTOs have no [Required] metadata, so generated properties are optional. These aliases
 * only require the fields the sync protocol itself guarantees. */
type RequireFields<T, K extends keyof T> = T & Required<Pick<T, K>>;

export type SyncPushResult = RequireFields<SyncPushItemResult, 'clientChangeId' | 'status'>;
export type SyncChange = RequireFields<
  SyncChangeDto,
  'clientChangeId' | 'entityType' | 'entitySyncId' | 'operation'
> & { payload?: unknown };
export type SyncPull = {
  changes: SyncChange[];
  nextSequence: number;
  hasMore: boolean;
};
export type SyncPushResultResponse = { items: SyncPushResult[] };

export const API_PATHS = {
  login: '/api/Auth/login',
  pairingInfo: '/api/Pairing/info',
  pairingClaim: '/api/Pairing/claim',
  paymentMethodsActive: '/api/PaymentMethods/active',
  syncPush: '/api/sync/push',
  syncPull: '/api/sync/pull',
  syncSnapshot: '/api/sync/snapshot',
} as const;
