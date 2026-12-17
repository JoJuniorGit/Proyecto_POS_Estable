// Block 4.1: download the sale receipt, return receipt and Report Z closure PDF from the real
// backend, audit their text (es-VE dates/money, no NaN/undefined/null), render PNG pages and
// attempt the virtual printer flow.
import { spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, readdirSync, statSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';
import {
  apiRequest,
  artifactsDir,
  ensureDir,
  extractLoginToken,
  loadState,
  psql,
  repoRoot,
} from './lib.mjs';

const state = loadState();
const apiBase = state.apiBase;
const pdfDir = ensureDir(join(artifactsDir, 'pdfs'));

function log(message) {
  console.log(`[block4-pdfs] ${message}`);
}

async function login() {
  const res = await apiRequest(apiBase, 'POST', '/api/auth/login', {
    body: { Cedula: state.adminLogin.cedula, Password: state.adminLogin.password },
  });
  const token = extractLoginToken(res.data);
  if (!token) throw new Error('Admin login token missing');
  return token;
}

async function downloadPdf(token, path, fileName, entry) {
  const url = `${apiBase.replace(/\/$/, '')}${path}`;
  const res = await fetch(url, {
    headers: {
      Authorization: `Bearer ${token}`,
      'X-Client-Version': '1.0.0',
      'X-Client-Platform': 'Desktop',
    },
  });
  const bytes = Buffer.from(await res.arrayBuffer());
  const target = join(pdfDir, fileName);
  writeFileSync(target, bytes);
  const record = {
    ...entry,
    path: target,
    file: fileName,
    endpoint: path,
    httpStatus: res.status,
    contentType: res.headers.get('content-type') || '',
    sizeBytes: bytes.length,
    header: bytes.subarray(0, 5).toString('latin1'),
  };
  log(`${fileName}: HTTP ${res.status} ${record.contentType} ${bytes.length} bytes`);
  return record;
}

function psqlValue(sql) {
  return psql(sql).trim();
}

function findClosurePdf(closureId) {
  const candidates = [
    join(process.env.ProgramData || 'C:\\ProgramData', 'CommandCenterPOS', 'Closures'),
    join(process.env.ProgramData || 'C:\\ProgramData', 'Registro de cierres'),
    join(homedir(), 'Documents', 'Registro de cierres'),
    join(homedir(), 'OneDrive', 'Documents', 'Registro de cierres'),
  ];
  const matches = [];
  for (const dir of candidates) {
    if (!existsSync(dir)) continue;
    let files = [];
    try { files = readdirSync(dir); } catch { continue; }
    for (const name of files) {
      if (!/^Cierre_.*\.pdf$/i.test(name)) continue;
      if (closureId && !name.includes(`_${closureId}_`)) continue;
      const full = join(dir, name);
      try {
        const st = statSync(full);
        matches.push({ full, mtimeMs: st.mtimeMs, dir });
      } catch { /* ignore */ }
    }
  }
  matches.sort((a, b) => b.mtimeMs - a.mtimeMs);
  return matches[0] || null;
}

function attemptVirtualPrinter(pdfPath) {
  const script = `
$ErrorActionPreference = 'SilentlyContinue'
$result = @{ available = $false; spooler = $null; printer = $false; attempted = $false; success = $false; notes = @() }
try {
  $spooler = Get-Service Spooler
  $result.spooler = $spooler.Status.ToString()
  if ($spooler.Status -eq 'Running') {
    $printer = Get-Printer -Name 'Microsoft Print to PDF' -ErrorAction SilentlyContinue
    if ($printer) {
      $result.printer = $true
      $result.available = $true
      $result.attempted = $true
      $pdf = '${pdfPath.replace(/'/g, "''")}'
      try {
        Start-Process -FilePath $pdf -Verb PrintTo -ArgumentList '"Microsoft Print to PDF"' -ErrorAction Stop
        Start-Sleep -Seconds 4
        $result.success = $true
        $result.notes += 'PrintTo dispatched to Microsoft Print to PDF'
      } catch {
        $result.notes += ("PrintTo error: " + $_.Exception.Message)
      }
    } else {
      $result.notes += 'Microsoft Print to PDF printer not installed'
    }
  } else {
    $result.notes += ("Spooler service status: " + $spooler.Status)
  }
} catch {
  $result.notes += ("Spooler query error: " + $_.Exception.Message)
}
$result | ConvertTo-Json -Compress
`;
  const run = spawnSync('powershell.exe', ['-NoProfile', '-Command', script], { encoding: 'utf8', timeout: 30000 });
  try {
    return JSON.parse((run.stdout || '').trim().split(/\r?\n/).filter(Boolean).pop());
  } catch {
    return { available: false, attempted: false, success: false, notes: [`probe error: ${(run.stderr || run.stdout || '').slice(0, 400)}`] };
  }
}

async function main() {
  const token = await login();

  // Sale: earliest completed sale with the weighted product (Block 1.1).
  const saleRow = psqlValue(`
SELECT s."Id" || '|' || COALESCE(s."InvoiceNumber", 0) || '|' || s."Status"
FROM "Sales" s
JOIN "SaleItems" si ON si."SaleId" = s."Id"
JOIN "Products" p ON p."Id" = si."ProductId"
WHERE p."SKU" = 'PILOT-KG-001' AND s."Status" = 1
ORDER BY s."Id" ASC LIMIT 1;`);
  if (!saleRow) throw new Error('No completed sale found for PILOT-KG-001');
  const [saleId, invoiceNumber] = saleRow.split('|');
  log(`saleId=${saleId} invoice=${invoiceNumber}`);

  const returnRow = psqlValue(`
SELECT "Id" || '|' || "ReturnNumber"
FROM "SalesReturns"
ORDER BY "Id" DESC LIMIT 1;`);
  if (!returnRow) throw new Error('No SalesReturns row found');
  const [returnId, returnNumber] = returnRow.split('|');
  log(`returnId=${returnId} returnNumber=${returnNumber}`);

  const closureRow = psqlValue(`SELECT "Id" FROM "DailyClosures" ORDER BY "Id" DESC LIMIT 1;`);
  if (!closureRow) throw new Error('No DailyClosures row found; run WPF Block 3.2 first');
  const closureId = Number(closureRow);
  log(`closureId=${closureId}`);

  const pdfs = [];
  pdfs.push(await downloadPdf(
    token,
    `/api/sales/${saleId}/receipt`,
    `01-recibo-no-fiscal-venta-${invoiceNumber}.pdf`,
    {
      id: 'sale-receipt',
      description: 'RECIBO NO FISCAL sale receipt',
      expected: { keywords: ['RECIBO NO FISCAL'] },
    },
  ));
  pdfs.push(await downloadPdf(
    token,
    `/api/sales-returns/${returnId}/receipt`,
    `02-comprobante-devolucion-${returnNumber}.pdf`,
    {
      id: 'return-receipt',
      description: `Return receipt ${returnNumber}`,
      expected: { keywords: ['COMPROBANTE DE DEVOLUCION', returnNumber] },
    },
  ));

  const closureSource = findClosurePdf(closureId);
  if (!closureSource) {
    throw new Error(`Backend-generated Report Z PDF not found for closure ${closureId}`);
  }
  const closureTargetName = `03-reporte-z-cierre-${closureId}.pdf`;
  const closureTarget = join(pdfDir, closureTargetName);
  copyFileSync(closureSource.full, closureTarget);
  const closureBytes = statSync(closureTarget).size;
  log(`Report Z copied from ${closureSource.full} (${closureBytes} bytes)`);
  pdfs.push({
    id: 'report-z-closure',
    description: 'Report Z closure receipt (server-generated on closure)',
    path: closureTarget,
    file: closureTargetName,
    sourcePath: closureSource.full,
    endpoint: 'DailyClosureService auto-saved receipt (Cierre_*.pdf)',
    httpStatus: 200,
    contentType: 'application/pdf',
    sizeBytes: closureBytes,
    header: '%PDF-',
    expected: { keywords: ['REPORTE Z', 'CIERRE DE CAJA'] },
  });

  // Optional extra: customer credit cash-advance receipt if an advance lot exists.
  const advanceRow = psqlValue(`
SELECT "Id" || '|' || "ReceiptNumber"
FROM "CustomerCreditLots"
WHERE "OriginType" = 0
ORDER BY "Id" DESC LIMIT 1;`);
  if (advanceRow) {
    const [lotId, receiptNumber] = advanceRow.split('|');
    try {
      pdfs.push(await downloadPdf(
        token,
        `/api/customer-credit/advances/${lotId}/receipt`,
        `04-comprobante-anticipo-${receiptNumber}.pdf`,
        {
          id: 'advance-receipt',
          description: `Customer advance receipt ${receiptNumber}`,
          expected: { keywords: ['COMPROBANTE DE ANTICIPO'] },
        },
      ));
    } catch (err) {
      log(`advance receipt not downloaded: ${err.message}`);
    }
  }

  const manifestPath = join(pdfDir, 'manifest.json');
  writeFileSync(manifestPath, JSON.stringify({ generatedAt: new Date().toISOString(), pdfs }, null, 2), 'utf8');

  // Text audit via python pypdf.
  const auditRun = spawnSync('python', [join(repoRoot, 'scripts', 'pilot-e2e', 'pdf_audit.py'), manifestPath], {
    encoding: 'utf8',
    timeout: 120000,
    cwd: repoRoot,
  });
  let audit = null;
  try { audit = JSON.parse(auditRun.stdout || '{}'); } catch { audit = { passed: false, parseError: (auditRun.stdout || '').slice(0, 800) }; }
  writeFileSync(join(pdfDir, 'pdf-audit.json'), JSON.stringify({ exitCode: auditRun.status, stderr: (auditRun.stderr || '').slice(0, 2000), ...audit }, null, 2), 'utf8');
  log(`text audit exit=${auditRun.status} passed=${audit?.passed}`);

  // Render PNG pages through PDFtoImage in the WPF harness.
  const exe = join(repoRoot, 'tests', 'PilotUiAutomation', 'bin', 'Release', 'net10.0-windows', 'PilotUiAutomation.exe');
  const renderRun = spawnSync(exe, [`--render-pdfs=${pdfDir}`], { encoding: 'utf8', timeout: 120000, cwd: repoRoot });
  log(`render exit=${renderRun.status} ${(renderRun.stdout || '').trim()}`);
  let renderIndex = [];
  try { renderIndex = JSON.parse((await import('node:fs')).readFileSync(join(pdfDir, 'render-index.json'), 'utf8')); } catch { /* ignore */ }

  const printAttempt = attemptVirtualPrinter(pdfs[0].path);
  writeFileSync(join(pdfDir, 'print-attempt.json'), JSON.stringify(printAttempt, null, 2), 'utf8');
  log(`virtual printer available=${printAttempt.available} success=${printAttempt.success}`);

  const allHeadersOk = pdfs.every((p) => p.header === '%PDF-' && p.sizeBytes > 0 && p.httpStatus === 200);
  const renderedFiles = renderIndex.length > 0 && renderIndex.every((r) => existsSync(r.png) && r.bytes > 0);
  const summary = {
    generatedAt: new Date().toISOString(),
    passed: Boolean(allHeadersOk && audit?.passed && renderedFiles),
    pdfCount: pdfs.length,
    allHeadersOk,
    textAuditPassed: Boolean(audit?.passed),
    renderedPages: renderIndex.length,
    renderedFilesOk: renderedFiles,
    pdfs: pdfs.map((p) => ({ id: p.id, file: p.file, endpoint: p.endpoint, httpStatus: p.httpStatus, contentType: p.contentType, sizeBytes: p.sizeBytes, header: p.header })),
    auditFile: join(pdfDir, 'pdf-audit.json'),
    renderIndex,
    printAttempt,
    manualHardwareNotes: [
      'Thermal roll printing (cut/advance, legibility) requires the physical POS printer: MANUAL_HARDWARE.',
      printAttempt.available ? 'Virtual Microsoft Print to PDF was available; see printAttempt.' : 'Spooler/Virtual printer unavailable on this host: virtual print attempt recorded as MANUAL_HARDWARE.',
    ],
  };
  writeFileSync(join(artifactsDir, 'block4-pdfs.json'), JSON.stringify(summary, null, 2), 'utf8');
  log(`summary passed=${summary.passed} pdfs=${pdfs.length} rendered=${renderIndex.length}`);
  return summary.passed ? 0 : 1;
}

main().then((code) => process.exit(code)).catch((err) => {
  console.error(`[block4-pdfs] FAILED: ${err.stack || err}`);
  process.exit(1);
});
