/**
 * Local store contract shared with the desktop offline store (handoffs 04-A/04-B/04-C).
 * Decimal values are TEXT (invariant) to avoid binary floating-point drift; ids are local
 * autoincrements, sync identities are UUIDv7 TEXT. The schema is idempotent: no migrations.
 */
export const SCHEMA_SQL = `
CREATE TABLE IF NOT EXISTS meta (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS products (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sync_id TEXT NOT NULL UNIQUE,
  sku TEXT NOT NULL,
  name TEXT NOT NULL,
  description TEXT NOT NULL DEFAULT '',
  is_active INTEGER NOT NULL DEFAULT 1,
  is_deleted INTEGER NOT NULL DEFAULT 0,
  is_fractional INTEGER NOT NULL DEFAULT 0,
  has_wholesale INTEGER NOT NULL DEFAULT 0,
  is_cash_advance INTEGER NOT NULL DEFAULT 0,
  is_group_header INTEGER NOT NULL DEFAULT 0,
  is_stock_shared INTEGER NOT NULL DEFAULT 0,
  has_independent_pricing INTEGER NOT NULL DEFAULT 0,
  unit_of_measure TEXT NOT NULL DEFAULT 'Und',
  min_wholesale_quantity TEXT NOT NULL DEFAULT '6',
  conversion_factor TEXT NOT NULL DEFAULT '1',
  group_key TEXT NULL,
  parent_sync_id TEXT NULL,
  stock_quantity TEXT NOT NULL DEFAULT '0',
  reserved_quantity TEXT NOT NULL DEFAULT '0',
  low_stock_threshold TEXT NOT NULL DEFAULT '0',
  price_usd TEXT NOT NULL DEFAULT '0',
  price_retail_usd TEXT NOT NULL DEFAULT '0',
  price_wholesale_usd TEXT NOT NULL DEFAULT '0',
  price_bs_s TEXT NOT NULL DEFAULT '0',
  profit_margin_retail TEXT NOT NULL DEFAULT '0',
  profit_margin_wholesale TEXT NOT NULL DEFAULT '0',
  rounding_rule_usd INTEGER NULL,
  rounding_rule_cash_bs INTEGER NULL,
  active_price_version_sync_id TEXT NULL,
  active_price_version_number INTEGER NULL,
  active_effective_at_utc TEXT NULL,
  active_created_at_utc TEXT NULL,
  created_at_utc TEXT NOT NULL DEFAULT '',
  updated_at_utc TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_products_sku ON products (sku);
CREATE INDEX IF NOT EXISTS ix_products_parent ON products (parent_sync_id);

CREATE TABLE IF NOT EXISTS categories (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sync_id TEXT NOT NULL UNIQUE,
  name TEXT NOT NULL,
  normalized_name TEXT NOT NULL,
  parent_sync_id TEXT NULL
);

CREATE TABLE IF NOT EXISTS product_categories (
  product_id INTEGER NOT NULL,
  category_id INTEGER NOT NULL,
  PRIMARY KEY (product_id, category_id)
);

CREATE TABLE IF NOT EXISTS price_versions (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sync_id TEXT NOT NULL UNIQUE,
  product_sync_id TEXT NOT NULL,
  version_number INTEGER NOT NULL DEFAULT 0,
  price_usd TEXT NOT NULL DEFAULT '0',
  price_retail_usd TEXT NOT NULL DEFAULT '0',
  price_wholesale_usd TEXT NOT NULL DEFAULT '0',
  profit_margin_retail TEXT NOT NULL DEFAULT '0',
  profit_margin_wholesale TEXT NOT NULL DEFAULT '0',
  rounding_rule_usd INTEGER NULL,
  rounding_rule_cash_bs INTEGER NULL,
  source TEXT NOT NULL DEFAULT 'Manual',
  source_ref_sync_id TEXT NULL,
  batch_sync_id TEXT NULL,
  effective_at_utc TEXT NOT NULL DEFAULT '',
  created_at_utc TEXT NOT NULL DEFAULT '',
  created_by INTEGER NULL,
  is_active INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_price_versions_product ON price_versions (product_sync_id);

CREATE TABLE IF NOT EXISTS settings (
  key TEXT PRIMARY KEY,
  value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS exchange_rates (
  sync_id TEXT PRIMARY KEY,
  rate TEXT NOT NULL,
  date TEXT NOT NULL,
  effective_at_utc TEXT NOT NULL,
  created_at_utc TEXT NOT NULL,
  source TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS outbox (
  client_change_id TEXT PRIMARY KEY,
  entity_type TEXT NOT NULL,
  entity_sync_id TEXT NOT NULL,
  operation TEXT NOT NULL,
  payload_json TEXT NOT NULL,
  base_sequence INTEGER NULL,
  created_at_utc TEXT NOT NULL,
  status TEXT NOT NULL DEFAULT 'pending',
  attempts INTEGER NOT NULL DEFAULT 0,
  last_error TEXT NULL,
  next_attempt_at_utc TEXT NULL,
  acknowledged_at_utc TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_outbox_status ON outbox (status, next_attempt_at_utc);

CREATE TABLE IF NOT EXISTS local_sales (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sync_id TEXT NOT NULL UNIQUE,
  status TEXT NOT NULL DEFAULT 'pending',
  occurred_at_utc TEXT NOT NULL,
  business_day TEXT NOT NULL,
  price_list_type TEXT NOT NULL DEFAULT 'Retail',
  sale_type TEXT NOT NULL DEFAULT 'Merchandise',
  applied_rate TEXT NOT NULL DEFAULT '0',
  subtotal TEXT NOT NULL DEFAULT '0',
  total_usd TEXT NOT NULL DEFAULT '0',
  total_bs_s TEXT NOT NULL DEFAULT '0',
  subtotal_bs_s TEXT NOT NULL DEFAULT '0',
  rounding_adjustment TEXT NOT NULL DEFAULT '0',
  final_paid_amount_bs_s TEXT NOT NULL DEFAULT '0',
  primary_currency_code TEXT NOT NULL DEFAULT 'USD',
  secondary_currency_code TEXT NULL,
  monetary_mode TEXT NOT NULL DEFAULT 'Dual',
  applied_rate_source TEXT NULL,
  cashier_id INTEGER NULL,
  customer_sync_id TEXT NULL,
  customer_name TEXT NULL,
  customer_cedula TEXT NULL,
  hub_sale_id INTEGER NULL,
  invoice_number INTEGER NULL,
  conflict_reason TEXT NULL,
  created_at_utc TEXT NOT NULL,
  confirmed_at_utc TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_local_sales_business_day ON local_sales (business_day, occurred_at_utc);

CREATE TABLE IF NOT EXISTS local_sale_items (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sale_id INTEGER NOT NULL,
  product_local_id INTEGER NOT NULL,
  product_sync_id TEXT NOT NULL,
  product_name TEXT NOT NULL,
  quantity TEXT NOT NULL,
  unit_price TEXT NOT NULL,
  subtotal TEXT NOT NULL,
  unit_price_bs_s TEXT NOT NULL,
  subtotal_bs_s TEXT NOT NULL,
  unit_cost_usd TEXT NULL,
  unit_cost_local TEXT NULL,
  rounding_rule_cash_bs TEXT NULL,
  is_custom_price INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_local_sale_items_sale ON local_sale_items (sale_id);

CREATE TABLE IF NOT EXISTS local_sale_payments (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sale_id INTEGER NOT NULL,
  payment_method_name TEXT NOT NULL,
  amount TEXT NOT NULL,
  amount_bs_s TEXT NOT NULL,
  exchange_rate TEXT NOT NULL,
  reference_number TEXT NULL,
  currency_code TEXT NULL,
  original_amount TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_local_sale_payments_sale ON local_sale_payments (sale_id);

CREATE TABLE IF NOT EXISTS local_stock_movements (
  sync_id TEXT PRIMARY KEY,
  sale_sync_id TEXT NOT NULL,
  product_sync_id TEXT NOT NULL,
  quantity_change TEXT NOT NULL,
  reason TEXT NOT NULL,
  movement_date_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_local_stock_movements_sale ON local_stock_movements (sale_sync_id);

CREATE TABLE IF NOT EXISTS payment_methods (
  id INTEGER PRIMARY KEY,
  name TEXT NOT NULL,
  is_cash INTEGER NOT NULL DEFAULT 0,
  is_active INTEGER NOT NULL DEFAULT 1,
  requires_reference INTEGER NOT NULL DEFAULT 0,
  currency TEXT NULL,
  display_order INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS merge_notices (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  local_sync_id TEXT NOT NULL,
  global_sync_id TEXT NOT NULL,
  sku TEXT NULL,
  created_at_utc TEXT NOT NULL,
  acknowledged INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_merge_notices_pending ON merge_notices (acknowledged);

CREATE TABLE IF NOT EXISTS aliases (
  device_id TEXT NOT NULL,
  entity_type TEXT NOT NULL,
  local_id INTEGER NOT NULL,
  global_sync_id TEXT NOT NULL,
  PRIMARY KEY (device_id, entity_type, local_id)
);

CREATE TABLE IF NOT EXISTS document_uploads (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  sync_id TEXT NOT NULL UNIQUE,
  kind TEXT NOT NULL,
  file_name TEXT NOT NULL,
  mime_type TEXT NOT NULL DEFAULT '',
  size_bytes INTEGER NOT NULL DEFAULT 0,
  local_uri TEXT NOT NULL,
  status TEXT NOT NULL DEFAULT 'pending',
  supplier_id INTEGER NULL,
  supplier_name TEXT NULL,
  batch_id TEXT NULL,
  preview_json TEXT NULL,
  hub_ref TEXT NULL,
  error TEXT NULL,
  created_at_utc TEXT NOT NULL,
  updated_at_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_document_uploads_status ON document_uploads (status, created_at_utc);
`;
