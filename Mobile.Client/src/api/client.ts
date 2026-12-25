import {
  API_PATHS,
  type CreateCreditDebtRequestDto,
  type CreateCreditDebtResultDto,
  type CreditPaymentRegisterRequestDto,
  type CreditPaymentResultDto,
  type CreditReceivableItemDto,
  type CreditReceivablesListDto,
  type CreditStatementDto,
  type CustomerSummaryDto,
  type ClaimPairingRequest,
  type ConfirmSupplierInvoiceRequestDto,
  type CreateInvoiceProductPayload,
  type CreateSupplierRequestDto,
  type CurrentBusinessDayDto,
  type HubProductHitDto,
  type HubSaleHistoryDto,
  type LinkInvoiceProductRequestDto,
  type LoginRequest,
  type LoginResultDto,
  type OcrExtractionResultDto,
  type OnlineSaleSummaryDto,
  type PagedResultDto,
  type PairingClaimResponse,
  type PaymentMethodDto,
  type PriceListApplyRequestDto,
  type PriceListApplyResultDto,
  type PriceListPreviewDto,
  type PricingPoliciesDto,
  type SalesAuditResponseDto,
  type ServerPairingInfo,
  type StageSupplierInvoiceRequestDto,
  type SupplierInvoiceDetailDto,
  type SupplierInvoiceLineMatchPreviewDto,
  type SupplierInvoiceMatchPreviewRequestDto,
  type SupplierLastUploadDto,
  type SupplierProductPriceDto,
  type SupplierSummaryDto,
  type SyncChange,
  type SyncPull,
  type SyncPullResponse,
  type SyncPushRequest,
  type SyncPushResponse,
  type SyncPushResult,
  type SyncPushResultResponse,
  type SyncSnapshotDto,
} from './types';

export const CLIENT_VERSION = '1.0.0';
const REQUEST_TIMEOUT_MS = 20_000;
const UPLOAD_TIMEOUT_MS = 120_000;

export interface UploadFile {
  uri: string;
  name: string;
  mimeType: string;
}

export class HubUnavailableError extends Error {}
export class SessionExpiredError extends Error {}
export class HubForbiddenError extends Error {}
export class VersionObsoleteError extends Error {}
export class HubRejectedError extends Error {
  constructor(
    message: string,
    readonly status: number,
  ) {
    super(message);
  }
}

export class HubApi {
  readonly baseUrl: string;

  constructor(
    baseUrl: string,
    private readonly token: string | null = null,
  ) {
    this.baseUrl = normalizeHubUrl(baseUrl);
  }

  async login(cedula: string, password: string): Promise<LoginResultDto> {
    const body: LoginRequest = { cedula, password, platform: 'Mobile' };
    return this.request<LoginResultDto>(API_PATHS.login, { method: 'POST', body, auth: false });
  }

  async claim(request: ClaimPairingRequest): Promise<PairingClaimResponse> {
    return this.request<PairingClaimResponse>(API_PATHS.pairingClaim, {
      method: 'POST',
      body: request,
      auth: false,
    });
  }

  async getPairingInfo(): Promise<ServerPairingInfo> {
    return this.request<ServerPairingInfo>(API_PATHS.pairingInfo, { method: 'GET', auth: false });
  }

  async getActivePaymentMethods(): Promise<PaymentMethodDto[]> {
    return this.request<PaymentMethodDto[]>(API_PATHS.paymentMethodsActive, { method: 'GET' });
  }

  async push(request: SyncPushRequest): Promise<SyncPushResultResponse> {
    const response = await this.request<SyncPushResponse>(API_PATHS.syncPush, {
      method: 'POST',
      body: request,
    });
    return {
      items: (response.items ?? []).filter(
        (item): item is SyncPushResult => typeof item.clientChangeId === 'string' && typeof item.status === 'string',
      ),
    };
  }

  async pull(deviceId: string, afterSequence: number, limit = 200): Promise<SyncPull> {
    const response = await this.request<SyncPullResponse>(
      `${API_PATHS.syncPull}?deviceId=${encodeURIComponent(deviceId)}&afterSequence=${afterSequence}&limit=${limit}`,
      { method: 'GET' },
    );
    return {
      changes: (response.changes ?? [])
        .filter(
          (change): change is SyncChange =>
            typeof change.clientChangeId === 'string' &&
            typeof change.entityType === 'string' &&
            typeof change.entitySyncId === 'string' &&
            typeof change.operation === 'string',
        )
        .map((change) => ({ ...change, payload: change.payload as unknown })),
      nextSequence: Number(response.nextSequence ?? afterSequence),
      hasMore: response.hasMore ?? false,
    };
  }

  async getSnapshotPage(
    deviceId: string,
    page: number,
    pageSize: number,
  ): Promise<{ data: SyncSnapshotDto; text: string }> {
    const path = `${API_PATHS.syncSnapshot}?deviceId=${encodeURIComponent(deviceId)}&page=${page}&pageSize=${pageSize}`;
    const { response, text } = await this.raw(path, { method: 'GET' });
    return { data: JSON.parse(text) as SyncSnapshotDto, text };
  }

  async getSuppliers(): Promise<SupplierSummaryDto[]> {
    return this.request<SupplierSummaryDto[]>(API_PATHS.suppliers, { method: 'GET' });
  }

  /** 8.212 (S3): alta de proveedor desde los datos detectados por OCR (POST /api/suppliers). */
  async createSupplier(request: CreateSupplierRequestDto): Promise<SupplierSummaryDto> {
    return this.request<SupplierSummaryDto>(API_PATHS.suppliers, { method: 'POST', body: request });
  }

  async ocrExtract(file: UploadFile, supplierId?: number): Promise<OcrExtractionResultDto> {
    return this.multipart<OcrExtractionResultDto>(
      API_PATHS.ocrExtract,
      file,
      supplierId ? { supplierId: String(supplierId) } : {},
    );
  }

  async stageSupplierInvoice(request: StageSupplierInvoiceRequestDto): Promise<SupplierInvoiceDetailDto> {
    return this.request<SupplierInvoiceDetailDto>(API_PATHS.supplierInvoices, {
      method: 'POST',
      body: request,
    });
  }

  async confirmSupplierInvoice(
    invoiceId: number,
    request: ConfirmSupplierInvoiceRequestDto,
  ): Promise<SupplierInvoiceDetailDto> {
    return this.request<SupplierInvoiceDetailDto>(
      `${API_PATHS.supplierInvoices}/${invoiceId}/confirm`,
      { method: 'POST', body: request },
    );
  }

  async linkSupplierInvoiceLine(
    invoiceId: number,
    lineId: number,
    request: LinkInvoiceProductRequestDto,
  ): Promise<SupplierInvoiceDetailDto> {
    return this.request<SupplierInvoiceDetailDto>(
      `${API_PATHS.supplierInvoices}/${invoiceId}/lines/${lineId}/link-product`,
      { method: 'POST', body: request },
    );
  }

  async createProductFromInvoiceLine(
    invoiceId: number,
    lineId: number,
    request: CreateInvoiceProductPayload,
  ): Promise<SupplierInvoiceDetailDto> {
    return this.request<SupplierInvoiceDetailDto>(
      `${API_PATHS.supplierInvoices}/${invoiceId}/lines/${lineId}/create-product`,
      { method: 'POST', body: request },
    );
  }

  /** 8.241: catalog matches for the OCR/manual invoice preview (read-only). */
  async previewInvoiceMatches(
    request: SupplierInvoiceMatchPreviewRequestDto,
  ): Promise<SupplierInvoiceLineMatchPreviewDto[]> {
    return this.request<SupplierInvoiceLineMatchPreviewDto[]>(API_PATHS.supplierInvoiceMatchPreview, {
      method: 'POST',
      body: request,
    });
  }

  async priceListPreview(
    file: UploadFile,
    supplierId?: number,
    autoCreateMissing = false,
  ): Promise<PriceListPreviewDto> {
    const fields: Record<string, string> = {};
    if (supplierId) fields.supplierId = String(supplierId);
    if (autoCreateMissing) fields.autoCreateMissing = 'true';
    return this.multipart<PriceListPreviewDto>(API_PATHS.priceListPreview, file, fields);
  }

  async applyPriceList(request: PriceListApplyRequestDto): Promise<PriceListApplyResultDto> {
    return this.request<PriceListApplyResultDto>(API_PATHS.priceListApply, {
      method: 'POST',
      body: request,
    });
  }

  /** Precios por distribuidora: último precio de cada proveedor para el producto del hub. */
  async getSupplierPrices(productId: number): Promise<SupplierProductPriceDto[]> {
    return this.request<SupplierProductPriceDto[]>(`${API_PATHS.supplierPrices}/${productId}`, {
      method: 'GET',
    });
  }

  /** Último archivo de lista aplicado por proveedor (para los espacios de proveedores). */
  async getSupplierLastUploads(): Promise<SupplierLastUploadDto[]> {
    return this.request<SupplierLastUploadDto[]>(`${API_PATHS.supplierPrices}/last-uploads`, {
      method: 'GET',
    });
  }

  /** Resuelve el id del hub de un producto local por SKU (el catálogo local no guarda ids). */
  async findHubProductBySku(sku: string): Promise<HubProductHitDto | null> {
    const normalized = sku.trim().toUpperCase();
    if (!normalized) return null;
    const page = await this.request<PagedResultDto<HubProductHitDto>>(
      `${API_PATHS.products}?filter=${encodeURIComponent(normalized)}&page=1&pageSize=20`,
      { method: 'GET' },
    );
    const items = page.items ?? [];
    return (
      items.find((item) => (item.sku ?? '').trim().toUpperCase() === normalized)
      ?? (items.length === 1 ? items[0] : null)
    );
  }

  async getPricingPolicies(): Promise<PricingPoliciesDto> {
    return this.request<PricingPoliciesDto>(API_PATHS.pricingPolicies, { method: 'GET' });
  }

  async getCurrentBusinessDay(): Promise<CurrentBusinessDayDto> {
    return this.request<CurrentBusinessDayDto>(API_PATHS.currentBusinessDay, { method: 'GET' });
  }

  /** Historial de ventas del hub (Admin/Manager/Cashier). Filtra por BusinessDay y búsqueda. */
  async getSalesHistory(params: {
    page: number;
    pageSize: number;
    startDate?: string | null;
    endDate?: string | null;
    search?: string | null;
  }): Promise<PagedResultDto<HubSaleHistoryDto>> {
    let path = `${API_PATHS.salesHistory}?page=${params.page}&pageSize=${params.pageSize}`;
    if (params.startDate) path += `&startDate=${encodeURIComponent(params.startDate)}`;
    if (params.endDate) path += `&endDate=${encodeURIComponent(params.endDate)}`;
    const term = params.search?.trim();
    if (term) path += `&search=${encodeURIComponent(term)}`;
    return this.request<PagedResultDto<HubSaleHistoryDto>>(path, { method: 'GET' });
  }

  /** 8.253: Auditoría de ventas de una caja cerrada (Admin/Manager). Sin id, el hub elige la última. */
  async getSalesAudit(closureId: number | null = null): Promise<SalesAuditResponseDto> {
    const query = closureId !== null && closureId !== undefined
      ? `?closureId=${encodeURIComponent(String(closureId))}`
      : '';
    return this.request<SalesAuditResponseDto>(`${API_PATHS.salesAudit}${query}`, { method: 'GET' });
  }

  async getSaleHistoryDetail(saleId: number): Promise<HubSaleHistoryDto> {
    return this.request<HubSaleHistoryDto>(`${API_PATHS.salesHistory}/${saleId}/history-detail`, {
      method: 'GET',
    });
  }

  /** 8.254 (S1): cartera CxC en línea con deudores frecuentes. */
  async getCreditReceivables(params: {
    customerId?: number | null;
    page?: number;
    pageSize?: number;
    search?: string;
  } = {}): Promise<CreditReceivablesListDto> {
    const query: string[] = [];
    if (params.customerId !== null && params.customerId !== undefined) {
      query.push(`customerId=${encodeURIComponent(String(params.customerId))}`);
    }
    if (params.search?.trim()) query.push(`search=${encodeURIComponent(params.search.trim())}`);
    query.push(`page=${encodeURIComponent(String(params.page ?? 1))}`);
    query.push(`pageSize=${encodeURIComponent(String(params.pageSize ?? 50))}`);
    return this.request<CreditReceivablesListDto>(
      `${API_PATHS.creditReceivables}?${query.join('&')}`,
      { method: 'GET' },
    );
  }

  /** 8.254 (S2): alta de deuda de crédito desde CxC (productos o monto manual). */
  async createCreditDebt(request: CreateCreditDebtRequestDto): Promise<CreateCreditDebtResultDto> {
    const key = request.idempotencyKey || createIdempotencyKey('debt');
    return this.request<CreateCreditDebtResultDto>(API_PATHS.creditDebts, {
      method: 'POST',
      body: { ...request, idempotencyKey: key },
      headers: { 'Idempotency-Key': key },
    });
  }

  /** 8.254 (S3): abono CxC en línea (tasa resuelta server-side). */
  async registerCreditPayment(request: CreditPaymentRegisterRequestDto): Promise<CreditPaymentResultDto> {
    const key = request.idempotencyKey || createIdempotencyKey('pay');
    return this.request<CreditPaymentResultDto>(API_PATHS.creditPayments, {
      method: 'POST',
      body: { ...request, idempotencyKey: key },
      headers: { 'Idempotency-Key': key },
    });
  }

  /** 8.254: estado de cuenta dual en línea del cliente. */
  async getCreditStatement(customerId: number): Promise<CreditStatementDto> {
    return this.request<CreditStatementDto>(`/api/sales/customers/${customerId}/credit-statement`, {
      method: 'GET',
    });
  }

  /** 8.254: búsqueda de clientes registrados para nueva deuda o línea cobrable. */
  async getCustomers(query = ''): Promise<CustomerSummaryDto[]> {
    const trimmed = query.trim();
    const path = trimmed
      ? `${API_PATHS.customers}?query=${encodeURIComponent(trimmed)}`
      : API_PATHS.customers;
    const response = await this.request<{ items?: CustomerSummaryDto[] } | CustomerSummaryDto[]>(
      path,
      { method: 'GET' },
    );
    if (Array.isArray(response)) return response;
    return response?.items ?? [];
  }

  /** 8.254 (S7): venta en línea para carrito con línea cobrable de deuda. */
  async startOnlineSale(cashierId: number | null = null): Promise<OnlineSaleSummaryDto> {
    const path = cashierId !== null
      ? `${API_PATHS.salesStart}?cashierId=${encodeURIComponent(String(cashierId))}`
      : API_PATHS.salesStart;
    return this.request<OnlineSaleSummaryDto>(path, { method: 'POST' });
  }

  async addOnlineSaleItem(saleId: number, productId: number, quantity: number, exchangeRate: number): Promise<void> {
    const key = createIdempotencyKey('item');
    await this.request<unknown>(`/api/sales/${saleId}/items`, {
      method: 'POST',
      body: { productId, quantity, exchangeRate },
      headers: { 'Idempotency-Key': key },
    });
  }

  async updateOnlineSaleCustomer(saleId: number, customerId: number): Promise<void> {
    await this.request<unknown>(`/api/sales/${saleId}/customer`, {
      method: 'PUT',
      body: { customerId },
    });
  }

  async addOnlineReceivableLine(
    saleId: number,
    request: { receivableId: number; amountUSD: number; exchangeRate: number },
  ): Promise<void> {
    const key = createIdempotencyKey('debt-line');
    await this.request<unknown>(`/api/sales/${saleId}/receivable-lines`, {
      method: 'POST',
      body: request,
      headers: { 'Idempotency-Key': key },
    });
  }

  async completeOnlineSale(
    saleId: number,
    request: {
      exchangeRate: number;
      payments: Array<{
        paymentMethodId: number;
        amount: number;
        amountBsS: number;
        amountLocal: number;
        referenceNumber?: string | null;
      }>;
      roundingAdjustment: number;
      cashierId?: number | null;
      isPendingPickup?: boolean;
    },
  ): Promise<number> {
    const key = createIdempotencyKey('complete');
    const response = await this.request<number | string>(`/api/sales/${saleId}/complete`, {
      method: 'POST',
      body: { ...request, isPendingPickup: request.isPendingPickup ?? false },
      headers: { 'Idempotency-Key': key },
    });
    return Number(response);
  }

  private async request<T>(
    path: string,
    options: { method: 'GET' | 'POST' | 'PUT'; body?: unknown; auth?: boolean; headers?: Record<string, string> },
  ): Promise<T> {
    const { text } = await this.raw(path, options);
    return JSON.parse(text) as T;
  }

  private async multipart<T>(
    path: string,
    file: UploadFile,
    fields: Record<string, string> = {},
  ): Promise<T> {
    const form = new FormData();
    form.append('file', { uri: file.uri, name: file.name, type: file.mimeType } as unknown as Blob);
    for (const [key, value] of Object.entries(fields)) {
      form.append(key, value);
    }

    const headers: Record<string, string> = {
      Accept: 'application/json',
      'X-Client-Version': CLIENT_VERSION,
    };
    if (this.token) headers.Authorization = `Bearer ${this.token}`;

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), UPLOAD_TIMEOUT_MS);
    let response: Response;
    try {
      response = await fetch(`${this.baseUrl}${path}`, {
        method: 'POST',
        headers,
        body: form,
        signal: controller.signal,
      });
    } catch {
      throw new HubUnavailableError('No se pudo conectar con el hub. Verifique la red y el endpoint.');
    } finally {
      clearTimeout(timeout);
    }

    const text = await response.text();
    if (!response.ok) throw this.mapError(response.status, text);
    return JSON.parse(text) as T;
  }

  private async raw(
    path: string,
    options: { method: 'GET' | 'POST' | 'PUT'; body?: unknown; auth?: boolean; headers?: Record<string, string> },
  ): Promise<{ response: Response; text: string }> {
    const auth = options.auth !== false;
    const headers: Record<string, string> = {
      Accept: 'application/json',
      'X-Client-Version': CLIENT_VERSION,
      ...(options.headers ?? {}),
    };
    if (options.body !== undefined) headers['Content-Type'] = 'application/json';
    if (auth && this.token) headers.Authorization = `Bearer ${this.token}`;

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), REQUEST_TIMEOUT_MS);
    let response: Response;
    try {
      response = await fetch(`${this.baseUrl}${path}`, {
        method: options.method,
        headers,
        body: options.body === undefined ? undefined : JSON.stringify(options.body),
        signal: controller.signal,
      });
    } catch {
      throw new HubUnavailableError('No se pudo conectar con el hub. Verifique la red y el endpoint.');
    } finally {
      clearTimeout(timeout);
    }

    const text = await response.text();
    if (!response.ok) throw this.mapError(response.status, text);
    return { response, text };
  }

  private mapError(status: number, body: string): Error {
    const detail = extractProblemDetail(body);
    if (status === 401) return new SessionExpiredError(detail ?? 'La sesión venció. Inicie sesión online.');
    if (status === 403) return new HubForbiddenError(detail ?? 'El hub rechazó el acceso del dispositivo.');
    if (status === 426) return new VersionObsoleteError(detail ?? 'La versión de la app es obsoleta.');
    if (status === 429) return new HubRejectedError(detail ?? 'Demasiados intentos. Espere unos minutos.', status);
    if (status >= 500) return new HubUnavailableError(detail ?? `El hub no está disponible (HTTP ${status}).`);
    return new HubRejectedError(detail ?? `El hub respondió HTTP ${status}.`, status);
  }
}

export function normalizeHubUrl(input: string): string {
  let value = input.trim();
  if (!value) throw new Error('La dirección del hub es obligatoria.');
  if (!/^https?:\/\//i.test(value)) {
    const host = value.split(/[/:]/)[0]?.toLowerCase() ?? '';
    const scheme = /^(localhost|127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.)/.test(host) ? 'http' : 'https';
    value = `${scheme}://${value}`;
  }
  const url = new URL(value);
  if (!url.hostname) throw new Error('La dirección del hub no es válida.');
  return `${url.protocol}//${url.host}${url.pathname.replace(/\/+$/, '')}`;
}

export function parsePairingPayload(payload: string): { hubUrl: string | null; code: string | null } {
  const value = payload.trim();
  if (!value) return { hubUrl: null, code: null };
  try {
    const url = new URL(value);
    const token = url.searchParams.get('pair');
    if (token) {
      const hubUrl = `${url.protocol}//${url.host}${url.pathname.replace(/\/+$/, '')}`;
      return { hubUrl, code: token };
    }
  } catch {
    // Not a URL: treat it as the short pairing code.
  }
  return { hubUrl: null, code: normalizePairingCode(value) };
}

export function normalizePairingCode(code: string): string {
  const compact = code.trim().toUpperCase().replace(/[^A-Z0-9]/g, '');
  return compact.length === 8 ? `${compact.slice(0, 4)}-${compact.slice(4)}` : code.trim().toUpperCase();
}

function createIdempotencyKey(prefix: string): string {
  const random = Math.random().toString(36).slice(2, 10);
  return `${prefix}-${Date.now()}-${random}`;
}

function extractProblemDetail(body: string): string | null {
  try {
    const parsed = JSON.parse(body) as Record<string, unknown>;
    for (const key of ['detail', 'message', 'title', 'error']) {
      const value = parsed[key];
      if (typeof value === 'string' && value.trim()) return value;
    }
  } catch {
    // Plain text body.
  }
  return body.trim() ? body.trim().slice(0, 300) : null;
}
