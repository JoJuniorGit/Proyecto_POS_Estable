import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import {
  apiLog, apiRequest, artifactsDir, ensureDir, extractLoginToken, loadState, psql, saveState,
} from './lib.mjs';

const args = Object.fromEntries(
  process.argv.slice(2).map((arg) => {
    const [key, ...rest] = arg.replace(/^--/, '').split('=');
    return [key, rest.join('=') || 'true'];
  })
);

const API_BASE = args.api || process.env.PILOT_API_BASE || 'http://192.168.1.36:5000';
const DB = args.db || process.env.PILOT_DB || 'commandcenter_pilot_e2e';
const RATE = 939.92;

const ADMIN_USER = 'admin';
const ADMIN_SEED_PASSWORD = process.env.PILOT_ADMIN_SEED_PASSWORD || 'PilotSeed!2026';
const ADMIN_PASSWORD = process.env.PILOT_ADMIN_PASSWORD || 'P1lot!Segur@2026';
const CASHIER_CEDULA = 'Cajero';
const CASHIER_PASSWORD = process.env.PILOT_CASHIER_PASSWORD || 'PilotCashier!2026';

const logDir = ensureDir(join(artifactsDir, 'seed'));

function checkpoint(label, detail) {
  console.log(`[seed] ${label}${detail ? `: ${typeof detail === 'string' ? detail : JSON.stringify(detail)}` : ''}`);
}

async function loginAdmin() {
  const already = await apiRequest(API_BASE, 'POST', '/api/auth/login', {
    body: { Cedula: ADMIN_USER, Password: ADMIN_PASSWORD },
    allowStatuses: [200, 401, 403],
  });
  if (already.status === 200 && extractLoginToken(already.data)) return extractLoginToken(already.data);

  const first = await apiRequest(API_BASE, 'POST', '/api/auth/login', {
    body: { Cedula: ADMIN_USER, Password: ADMIN_SEED_PASSWORD },
    allowStatuses: [200, 401, 403],
  });
  if (first.status === 403) {
    await apiRequest(API_BASE, 'POST', '/api/auth/change-password', {
      body: { Cedula: ADMIN_USER, CurrentPassword: ADMIN_SEED_PASSWORD, NewPassword: ADMIN_PASSWORD },
    });
  } else if (first.status !== 200) {
    throw new Error(`Admin login failed (seed and rotated password rejected): ${first.text}`);
  }
  const second = await apiRequest(API_BASE, 'POST', '/api/auth/login', {
    body: { Cedula: ADMIN_USER, Password: first.status === 403 ? ADMIN_PASSWORD : ADMIN_SEED_PASSWORD },
  });
  const token = extractLoginToken(second.data);
  if (!token) throw new Error(`Login did not return token: ${JSON.stringify(second.data)}`);
  return token;
}

async function ensurePaymentMethods(token) {
  const all = (await apiRequest(API_BASE, 'GET', '/api/PaymentMethods', { token })).data;
  const byName = new Map(all.map((m) => [m.name, m]));

  const desired = [
    { legacyName: 'Efectivo', name: 'Efectivo Bs.S', isCash: true, requiresReference: false, allowsRefundPayout: true, order: 1, currency: 'VES' },
    { legacyName: null, name: 'Efectivo Bs.S Caja 2', isCash: true, requiresReference: false, allowsRefundPayout: true, order: 2, currency: 'VES' },
    { legacyName: 'Divisas (USD)', name: 'Efectivo USD', isCash: true, requiresReference: false, allowsRefundPayout: true, order: 3, currency: 'USD' },
    { legacyName: 'Transferencia / Pago Móvil', name: 'Pago Móvil', isCash: false, requiresReference: true, allowsRefundPayout: true, order: 4, currency: 'VES' },
    { legacyName: 'Tarjeta (Punto de Venta)', name: 'Punto de Venta', isCash: false, requiresReference: true, allowsRefundPayout: false, order: 5, currency: 'VES' },
  ];

  const result = {};
  for (const item of desired) {
    let existing = byName.get(item.name) || (item.legacyName ? byName.get(item.legacyName) : null);
    if (existing) {
      const payload = {
        Id: existing.id,
        Name: item.name,
        RequiresReference: item.requiresReference,
        IsCash: item.isCash,
        AllowsRefundPayout: item.allowsRefundPayout,
        DisplayOrder: item.order,
        IsActive: true,
      };
      const updated = await apiRequest(API_BASE, 'PUT', `/api/PaymentMethods/${existing.id}`, { token, body: payload });
      existing = updated.data;
      checkpoint(`updated payment method ${item.name}`, existing?.id ?? existing?.Id);
    } else {
      const created = await apiRequest(API_BASE, 'POST', '/api/PaymentMethods', {
        token,
        body: {
          Name: item.name,
          RequiresReference: item.requiresReference,
          IsCash: item.isCash,
          AllowsRefundPayout: item.allowsRefundPayout,
          DisplayOrder: item.order,
          IsActive: true,
          Currency: item.currency,
        },
      });
      existing = created.data;
      checkpoint(`created payment method ${item.name}`, existing?.id ?? existing?.Id);
    }
    result[item.name] = existing;
  }

  // Deactivate any other active methods so the POS list matches the pilot seed exactly.
  const allowedNames = new Set(desired.map((d) => d.name));
  const refreshed = (await apiRequest(API_BASE, 'GET', '/api/PaymentMethods', { token })).data;
  for (const method of refreshed) {
    if (!allowedNames.has(method.name) && method.isActive) {
      await apiRequest(API_BASE, 'PUT', `/api/PaymentMethods/${method.id}`, {
        token,
        body: {
          Id: method.id,
          Name: method.name,
          RequiresReference: method.requiresReference,
          IsCash: method.isCash,
          AllowsRefundPayout: method.allowsRefundPayout,
          DisplayOrder: method.displayOrder,
          IsActive: false,
        },
      });
      checkpoint(`deactivated extra payment method ${method.name}`, method.id);
    }
  }

  const active = (await apiRequest(API_BASE, 'GET', '/api/PaymentMethods/active', { token })).data;
  const activeNames = active.map((m) => m.name).sort();
  const expectedNames = desired.map((d) => d.name).sort();
  if (JSON.stringify(activeNames) !== JSON.stringify(expectedNames)) {
    throw new Error(`Active payment methods mismatch. Got ${JSON.stringify(activeNames)}, expected ${JSON.stringify(expectedNames)}`);
  }
  for (const m of active) {
    const wanted = desired.find((d) => d.name === m.name);
    if (wanted) {
      if (m.isCash !== wanted.isCash) throw new Error(`Payment method ${m.name} isCash=${m.isCash}, expected ${wanted.isCash}`);
      if (m.requiresReference !== wanted.requiresReference) throw new Error(`Payment method ${m.name} requiresReference=${m.requiresReference}, expected ${wanted.requiresReference}`);
    }
  }
  return Object.fromEntries(active.map((m) => [m.name, m]));
}

async function createProduct(token, spec) {
  const payload = {
    Name: spec.name,
    SKU: spec.sku,
    Description: 'Pilot E2E seeded product',
    CostPriceUSD: spec.cost,
    ProfitMarginRetail: spec.margin,
    ProfitMarginWholesale: spec.margin,
    MinWholesaleQuantity: 6,
    HasWholesale: false,
    StockQuantity: spec.stock,
    LowStockThreshold: 1,
    IsActive: true,
    IsFractional: spec.fractional,
    UnitOfMeasure: spec.unit,
  };
  const safeSku = spec.sku.replace(/'/g, "''");
  const existingIdRaw = psql(`SELECT "Id" FROM "Products" WHERE "SKU"='${safeSku}';`, { db: DB });
  let id = existingIdRaw || null;
  if (!id) {
    const created = await apiRequest(API_BASE, 'POST', '/api/products', { token, body: payload });
    id = created.data?.id ?? created.data?.Id;
    if (!id) throw new Error(`Product creation returned no id: ${created.text}`);
  }

  const price = Number(spec.price).toFixed(2);
  const cost = Number(spec.cost).toFixed(2);
  const bs = (Number(spec.price) * RATE).toFixed(2);
  psql(`UPDATE "Products" SET "PriceRetailUSD"=${price}, "PriceUSD"=${price}, "PriceWholesaleUSD"=${price}, "PriceBsS"=${bs}, "CostPriceUSD"=${cost}, "IsFractional"=${spec.fractional ? 'true' : 'false'}, "UnitOfMeasure"=${spec.unit} WHERE "SKU"='${safeSku}';`, { db: DB });

  const dbRow = psql(`SELECT "IsFractional" || '|' || "UnitOfMeasure" || '|' || "StockQuantity" || '|' || "PriceRetailUSD" FROM "Products" WHERE "SKU"='${safeSku}';`, { db: DB }).split('|');
  const isFracDb = ['true', 't'].includes(String(dbRow[0]).toLowerCase());
  if (isFracDb !== Boolean(spec.fractional) || Number(dbRow[1]) !== Number(spec.unit) || Number(dbRow[2]) !== Number(spec.stock) || Number(dbRow[3]) !== Number(spec.price)) {
    throw new Error(`Product ${spec.sku} DB mismatch: ${dbRow.join('|')}`);
  }
  const quick = (await apiRequest(API_BASE, 'GET', `/api/products/quick-check/${encodeURIComponent(spec.sku)}`, { token })).data;
  if (Number(quick.priceRetailUSD) !== Number(spec.price)) {
    throw new Error(`Product ${spec.sku} priceRetailUSD=${quick.priceRetailUSD}, expected ${spec.price}`);
  }
  if (Number(quick.stockQuantity) !== Number(spec.stock)) {
    throw new Error(`Product ${spec.sku} stockQuantity=${quick.stockQuantity}, expected ${spec.stock}`);
  }
  checkpoint(`product ${spec.sku}`, { id, price: quick.priceRetailUSD, stock: quick.stockQuantity, fractional: isFracDb, unit: Number(dbRow[1]) });
  return { id: Number(id), name: spec.name, sku: spec.sku, priceUsd: Number(spec.price), initialStock: Number(spec.stock) };
}

async function main() {
  ensureDir(logDir);
  checkpoint('start', { api: API_BASE, db: DB });

  const health = await apiRequest(API_BASE, 'GET', '/health', { allowStatuses: [200] }).catch(async (err) => {
    throw new Error(`Backend not healthy at ${API_BASE}/health: ${err.message}`);
  });
  checkpoint('health', health.data?.status || health.status);

  const adminToken = await loginAdmin();
  saveState({ adminLogin: { cedula: ADMIN_USER, password: ADMIN_PASSWORD } });
  checkpoint('admin login ok');

  // Cashier user (idempotent check by listing users).
  const users = (await apiRequest(API_BASE, 'GET', '/api/users', { token: adminToken })).data;
  const existingCashier = (Array.isArray(users) ? users : users?.items || []).find((u) => (u.cedula || '').toLowerCase() === CASHIER_CEDULA.toLowerCase() || (u.name || '').toLowerCase() === 'cajero');
  if (!existingCashier) {
    await apiRequest(API_BASE, 'POST', '/api/users', {
      token: adminToken,
      body: { Cedula: CASHIER_CEDULA, Name: 'Cajero', Password: CASHIER_PASSWORD, Role: 1 },
    });
    checkpoint('created cashier user');
  } else {
    checkpoint('cashier user exists', existingCashier.id);
  }
  const cashierLogin = await apiRequest(API_BASE, 'POST', '/api/auth/login', {
    body: { Cedula: CASHIER_CEDULA, Password: CASHIER_PASSWORD },
  });
  if (!extractLoginToken(cashierLogin.data)) throw new Error(`Cashier login failed: ${cashierLogin.text}`);
  checkpoint('cashier login ok');

  // Exchange rate fixed at 939.92 Bs.S/USD.
  await apiRequest(API_BASE, 'POST', '/api/exchange-rate', { token: adminToken, body: { Value: RATE } });
  const rateToday = (await apiRequest(API_BASE, 'GET', '/api/exchange-rate/today', { token: adminToken })).data;
  checkpoint('exchange rate', rateToday);

  const methods = await ensurePaymentMethods(adminToken);
  checkpoint('active methods', Object.values(methods).map((m) => `${m.id}:${m.name}:${m.currency}:cash=${m.isCash}:ref=${m.requiresReference}:refund=${m.allowsRefundPayout}`));

  const weighted = await createProduct(adminToken, { name: 'Pilot Queso Fresco', sku: 'PILOT-KG-001', price: 5.00, cost: 4.00, margin: 25, stock: 20, fractional: true, unit: 1 });
  const custody = await createProduct(adminToken, { name: 'Pilot Custodia Camisa', sku: 'PILOT-CUST-001', price: 2.00, cost: 1.50, margin: 33, stock: 10, fractional: false, unit: 0 });
  const cheap = await createProduct(adminToken, { name: 'Pilot Caramelo', sku: 'PILOT-CHEAP-001', price: 0.07, cost: 0.05, margin: 40, stock: 1000, fractional: false, unit: 0 });
  const one = await createProduct(adminToken, { name: 'Pilot Producto Dolar', sku: 'PILOT-ONE-001', price: 1.00, cost: 0.80, margin: 25, stock: 1000, fractional: false, unit: 0 });
  const ten = await createProduct(adminToken, { name: 'Pilot Producto Diez', sku: 'PILOT-TEN-001', price: 10.00, cost: 8.00, margin: 25, stock: 1000, fractional: false, unit: 0 });

  // Customer with active credit profile.
  const customerRes = await apiRequest(API_BASE, 'POST', '/api/sales/customers', {
    token: adminToken,
    body: { CedulaOrRif: 'V-19888777', Name: 'Cliente Pilot Credito', Phone: '04141234567' },
  });
  const customerId = customerRes.data?.id ?? customerRes.data?.Id;
  if (!customerId) throw new Error(`Customer creation failed: ${customerRes.text}`);
  await apiRequest(API_BASE, 'PUT', `/api/sales/customers/${customerId}/credit-profile`, {
    token: adminToken,
    body: {
      IsCreditEnabled: true,
      CreditLimitUSD: 200,
      PaymentTermDays: 30,
      CreditGraceDays: 0,
      CreditNotes: 'Perfil crediticio Pilot E2E',
    },
  });
  const creditProfile = (await apiRequest(API_BASE, 'GET', `/api/sales/customers/${customerId}/credit-profile`, { token: adminToken })).data;
  checkpoint('customer credit profile', creditProfile);

  // Cash advance transfer commission setting (same default used by production settings).
  psql(`
    INSERT INTO "SystemSettings" ("Key", "Value", "LastUpdated")
    VALUES ('CashAdvance.TransferCommissionPct', '7', NOW())
    ON CONFLICT ("Key") DO UPDATE SET "Value" = EXCLUDED."Value", "LastUpdated" = EXCLUDED."LastUpdated";
  `, { db: DB });

  // Opening shift with explicit physical method balances (must exist before any sale auto-creates one).
  const sessionRes = await apiRequest(API_BASE, 'POST', '/api/cashdrawer/open', {
    token: adminToken,
    idempotencyKey: crypto.randomUUID(),
    body: {
      OpeningBalanceLocal: 20000.00,
      OpeningBalanceUsd: 20.00,
      CurrentExchangeRate: RATE,
      MethodBalances: [
        { PaymentMethodId: methods['Efectivo Bs.S'].id, OpeningAmount: 20000.00 },
        { PaymentMethodId: methods['Efectivo Bs.S Caja 2'].id, OpeningAmount: 0.00 },
        { PaymentMethodId: methods['Efectivo USD'].id, OpeningAmount: 20.00 },
      ],
    },
  });
  const session = sessionRes.data;
  const cashSessionId = session?.id ?? session?.Id;
  if (!cashSessionId) throw new Error(`Open cash drawer failed: ${sessionRes.text}`);
  const activeSession = (await apiRequest(API_BASE, 'GET', '/api/cashdrawer/active-session', { token: adminToken })).data;
  const balances = activeSession?.physicalMethodBalances || activeSession?.PhysicalMethodBalances || [];
  const balanceMap = Object.fromEntries(balances.map((b) => [b.paymentMethodId ?? b.PaymentMethodId, Number(b.currentBalance ?? b.CurrentBalance)]));
  const expectBalances = [
    [methods['Efectivo Bs.S'].id, 20000],
    [methods['Efectivo Bs.S Caja 2'].id, 0],
    [methods['Efectivo USD'].id, 20],
  ];
  for (const [id, expected] of expectBalances) {
    if (balanceMap[id] !== expected) {
      throw new Error(`Opening balance mismatch for method ${id}: got ${balanceMap[id]}, expected ${expected}. balances=${JSON.stringify(balances)}`);
    }
  }
  checkpoint('cash session opened', { id: cashSessionId, balances });

  // Prior credit sale with open debt (OpenDebtUsd > 0).
  const startRes = await apiRequest(API_BASE, 'POST', '/api/sales/start', { token: adminToken });
  const creditSaleId = startRes.data?.id ?? startRes.data?.Id;
  await apiRequest(API_BASE, 'PUT', `/api/sales/${creditSaleId}/customer`, { token: adminToken, body: { CustomerId: Number(customerId) } });
  await apiRequest(API_BASE, 'POST', `/api/sales/${creditSaleId}/items`, {
    token: adminToken,
    idempotencyKey: crypto.randomUUID(),
    body: { ProductId: one.id, Quantity: 1, ExchangeRate: RATE },
  });
  await apiRequest(API_BASE, 'POST', `/api/sales/${creditSaleId}/complete-credit`, {
    token: adminToken,
    idempotencyKey: crypto.randomUUID(),
    body: { ExchangeRate: RATE, Payments: [] },
  });
  const openDebtRaw = psql(`SELECT COALESCE(SUM("BalanceUSD"),0) FROM "Receivables" WHERE "CustomerId"=${Number(customerId)} AND "BalanceUSD" > 0;`, { db: DB });
  const openDebtUsd = Number(openDebtRaw);
  if (!(openDebtUsd > 0)) throw new Error(`Prior credit sale did not leave OpenDebtUsd > 0 (got ${openDebtRaw})`);
  const creditSaleRow = psql(`SELECT "Id" || '|' || COALESCE("InvoiceNumber"::text,'') || '|' || "TotalUSD" FROM "Sales" WHERE "Id"=${Number(creditSaleId)};`, { db: DB });
  const [saleIdDb, invoiceNumber, totalUsd] = creditSaleRow.split('|');
  checkpoint('prior credit sale', { saleId: saleIdDb, invoiceNumber, totalUsd, openDebtUsd });

  const state = saveState({
    apiBase: API_BASE,
    db: DB,
    rate: RATE,
    adminLogin: { cedula: ADMIN_USER, password: ADMIN_PASSWORD },
    cashierLogin: { cedula: CASHIER_CEDULA, password: CASHIER_PASSWORD },
    paymentMethods: {
      bsId: methods['Efectivo Bs.S'].id,
      bsName: methods['Efectivo Bs.S'].name,
      caja2Id: methods['Efectivo Bs.S Caja 2'].id,
      caja2Name: methods['Efectivo Bs.S Caja 2'].name,
      usdId: methods['Efectivo USD'].id,
      usdName: methods['Efectivo USD'].name,
      pagoMovilId: methods['Pago Móvil'].id,
      pagoMovilName: methods['Pago Móvil'].name,
      puntoVentaId: methods['Punto de Venta'].id,
      puntoVentaName: methods['Punto de Venta'].name,
    },
    products: { weighted, custody, cheap, one, ten },
    customer: { id: Number(customerId), cedula: 'V-19888777', name: 'Cliente Pilot Credito', creditLimitUsd: 200 },
    priorCreditSale: { id: Number(saleIdDb), invoiceNumber: Number(invoiceNumber), totalUsd: Number(totalUsd), openDebtUsd },
    cashSession: {
      id: cashSessionId,
      openingLocal: 20000,
      openingUsd: 20,
      methodBalances: {
        [methods['Efectivo Bs.S'].id]: 20000,
        [methods['Efectivo Bs.S Caja 2'].id]: 0,
        [methods['Efectivo USD'].id]: 20,
      },
    },
  });

  writeFileSync(join(logDir, 'seed-log.json'), JSON.stringify({ apiLog, state }, null, 2), 'utf8');
  checkpoint('DONE', { statePath: join(artifactsDir, 'state.json') });
}

main().catch((err) => {
  console.error('[seed] FAILED:', err.stack || err.message);
  try {
    writeFileSync(join(logDir, 'seed-log.json'), JSON.stringify({ apiLog, error: String(err.message || err) }, null, 2), 'utf8');
  } catch { /* ignore */ }
  process.exit(1);
});
