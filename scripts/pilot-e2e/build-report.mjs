// Builds artifacts/pilot-e2e/final-report.md and final-report.json from the captured evidence.
import { spawnSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { artifactsDir, repoRoot } from './lib.mjs';

const A = (p) => join(artifactsDir, p);
const rel = (p) => relative(repoRoot, p).replace(/\\/g, '/');
const readJson = (p, fallback = null) => {
  try { return JSON.parse(readFileSync(A(p), 'utf8')); } catch { return fallback; }
};
const existsRel = (p) => existsSync(p);
const fmt = (v) => (v === null || v === undefined ? '' : String(v).replace(/\|/g, '\\|').replace(/\r?\n/g, ' '));

const runSummary = readJson('run-summary.json', {});
const teardown = readJson('teardown.json', {});
const wpfBlock1 = readJson('wpf/wpf-results-block1.json', []) || [];
const wpfBlock3 = readJson('wpf/wpf-results-block3.json', []) || [];
const wpfAll = [...wpfBlock1, ...wpfBlock3];
const playwright = readJson('web/playwright-report.json', null);
const block4Pdfs = readJson('block4-pdfs.json', null);
const pdfAudit = readJson('pdfs/pdf-audit.json', null);
const block4Backup = readJson('block4-backup-restore.json', null);
const state = readJson('state.json', {});

function collectPlaywrightSpecs(node, out = []) {
  if (!node || typeof node !== 'object') return out;
  if (Array.isArray(node.suites)) for (const s of node.suites) collectPlaywrightSpecs(s, out);
  if (Array.isArray(node.specs)) for (const s of node.specs) out.push(s);
  return out;
}
function summarizeSpec(spec) {
  const results = (spec.tests || []).flatMap((t) => t.results || []);
  const failedResult = results.find((r) => ['failed', 'timedOut', 'interrupted'].includes(r.status));
  const status = spec.ok && !failedResult ? 'PASS' : 'FAIL';
  const durationMs = results.reduce((acc, r) => acc + (r.duration || 0), 0);
  const errors = results
    .flatMap((r) => (r.errors || []).map((e) => String(e.message || e.value || '')))
    .map((s) => s.replace(/\u001b\[[0-9;]*m/g, '').slice(0, 1200));
  const attachments = results
    .flatMap((r) => (r.attachments || []).map((a) => a.path).filter(Boolean));
  return { title: spec.title || '', status, durationMs, errors, attachments };
}
const webSpecs = collectPlaywrightSpecs(playwright?.suites ? playwright : (playwright || []))
  .map(summarizeSpec)
  .map((s) => {
    const m = /^(\d\.\d)/.exec(s.title);
    return { ...s, id: m ? m[1] : s.title.slice(0, 12) };
  })
  .sort((a, b) => a.id.localeCompare(b.id));

const git = (args) => {
  const r = spawnSync('git', args, { cwd: repoRoot, encoding: 'utf8' });
  return { status: r.status, stdout: (r.stdout || '').trim(), stderr: (r.stderr || '').trim() };
};
const gitHead = git(['rev-parse', 'HEAD']);
const gitDiff = git(['diff', '--name-only']);
const gitDiffCached = git(['diff', '--cached', '--name-only']);
const gitStatus = git(['status', '--short']);
const statusLines = gitStatus.stdout ? gitStatus.stdout.split(/\r?\n/).filter(Boolean) : [];
const trackedChanges = statusLines.filter((l) => !l.startsWith('??'));
const diffNames = gitDiff.stdout ? gitDiff.stdout.split(/\r?\n/).filter(Boolean) : [];
const cachedDiffNames = gitDiffCached.stdout ? gitDiffCached.stdout.split(/\r?\n/).filter(Boolean) : [];
// Scope hygiene for the production-fix task: every tracked modification must be an intended
// production fix, backend/WPF/Web test, or explicit test-harness/fixture alignment. Packages,
// project files, migrations, appsettings and docs must remain untouched.
const allowedScopePatterns = [
  /^Backend\.API\/Controllers\/(AuthController|CashDrawerController|DailyClosureController|ShiftsController)\.cs$/,
  /^Sales\.Module\/(DTOs\/(DailyClosureResponseDto|DailyClosureRefundDtos|ShiftDtos|SaleRequestDtos)\.cs|Interfaces\/IDailyClosureService\.cs|Services\/(CheckoutCalculationService|DailyClosureService(\.Receipts|\.Rules)?|ClosurePdfGenerator|ShiftReportMapper|SalesService\.(Checkout(\.Change)?|Finalize|HoldOrders))\.cs)$/,
  /^Desktop\.Client\.Core\/(Services\/(ICashDrawerService|IDailyClosureClientService|DailyClosureClientService)\.cs|ViewModels\/(CheckoutViewModel\.Payments|DailyClosureViewModel(\.Refunds)?)\.cs)$/,
  /^Desktop\.Client\/Views\/DailyClosureView\.xaml$/,
  /^Web\.Frontend\/src\/(pages\/RegisterClosePage\.jsx|services\/shiftApi\.js|components\/(checkout\/CheckoutModal\.highChangeParity\.test\.js|register\/DailyClosureRefundsSection\.(jsx|css|test\.jsx))|pages\/RegisterClosePage\.refunds\.test\.jsx|services\/shiftApi\.dailyClosurePreview\.test\.js)$/,
  /^CommandCenter\.Tests\/(AuthenticationTests\.cs|Unit\/(CheckoutCalculationServiceTests|CheckoutMultiLegChangeTests|DailyClosureServiceUnitTests|LogoutDeviceIsolationTests|Phase4FinancialIntegrityAndPreviewTests|SalesReturnCashRefundTests|PilotFixBackend\w+|PilotFixWpf\w+)\.cs)$/,
  /^Web\.Frontend\/playwright\.config\.js$/,
  /^Web\.Frontend\/e2e\/pilot-counter-script\.spec\.js$/,
  /^scripts\/pilot-e2e\/(seed-pilot|build-report)\.mjs$/,
  /^tests\/PilotUiAutomation\/Scenarios\.cs$/,
];
const outOfScopeChanges = [...diffNames, ...cachedDiffNames].filter((p) => !allowedScopePatterns.some((rx) => rx.test(p)));
const untrackedTestFiles = statusLines.filter((l) => l.startsWith('??')).map((l) => l.slice(3).trim());
const untrackedOutOfScope = untrackedTestFiles.filter((p) =>
  !/^(artifacts\/|odd\/tasks\/|CommandCenter\.Tests\/Unit\/PilotFix|Desktop\.Client\.Core\/ViewModels\/DailyClosureViewModel\.Refunds\.cs|Sales\.Module\/DTOs\/DailyClosureRefundDtos\.cs|Web\.Frontend\/src\/|scripts\/pilot-e2e\/|tests\/PilotUiAutomation\/)/.test(p));
const gitIntegrityPass = outOfScopeChanges.length === 0 && untrackedOutOfScope.length === 0;
const gitEvidence = {
  head: gitHead.stdout,
  diffNames: diffNames,
  diffCachedNames: cachedDiffNames,
  statusLines,
  trackedChanges,
  outOfScopeChanges,
  untrackedOutOfScope,
  taskBaselineNote: 'El baseline de S3 (zero production changes) corresponde a la tarea E2E previa; esta tarea aplica los fixes de producción solicitados y solo debe tocar los archivos de alcance previstos, sin packages/migraciones/docs.',
  pass: gitIntegrityPass,
};
writeFileSync(A('git-integrity.json'), JSON.stringify(gitEvidence, null, 2), 'utf8');

// Matrix rows.
const rows = [];
for (const r of [...wpfAll].sort((a, b) => String(a.Id).localeCompare(String(b.Id)))) {
  const status = r.Status === 'PASS' ? 'PASS' : (r.Status || 'FAIL');
  const failed = (r.Assertions || []).filter((a) => a.Passed === false);
  rows.push({
    id: r.Id,
    name: r.Name,
    status,
    durationMs: r.DurationMs || 0,
    evidence: (r.Evidence || []).map((p) => rel(p)),
    detail: failed.length ? failed.map((a) => `${a.Name}: ${a.Detail || ''}`).join(' ; ').slice(0, 500) : 'OK',
    assertions: { total: (r.Assertions || []).length, failed: failed.map((a) => ({ name: a.Name, detail: a.Detail || '' })) },
    data: r.Data || {},
    error: r.Error || null,
  });
}
for (const s of webSpecs) {
  const evidenceFiles = [];
  const webDir = A('web');
  if (existsSync(webDir)) {
    // include matching block2 evidence json and screenshots belonging to this scenario
    try {
      const files = spawnSync('cmd.exe', ['/c', `dir /b "${webDir}"`], { encoding: 'utf8' }).stdout.split(/\r?\n/).filter(Boolean);
      for (const f of files) {
        if (f.startsWith(`block2-${s.id.replace('.', '-')}`) && !f.endsWith('.json')) evidenceFiles.push(rel(join(webDir, f)));
      }
      const prefixMap = { '2.1': ['block2-1-lan.json'], '2.2': ['block2-2-rounding.json'], '2.3': ['block2-3-change.json'], '2.4': ['block2-4-session-rate.json'] };
      for (const jf of prefixMap[s.id] || []) if (existsSync(join(webDir, jf))) evidenceFiles.push(rel(join(webDir, jf)));
    } catch { /* ignore */ }
  }
  rows.push({
    id: s.id,
    name: s.title,
    status: s.status,
    durationMs: s.durationMs,
    evidence: evidenceFiles,
    detail: s.status === 'PASS' ? 'OK' : s.errors.slice(0, 2).join(' | ').slice(0, 600),
    assertions: { total: 0, failed: s.errors.map((e) => ({ name: 'Playwright expect', detail: e })) },
    error: s.errors.join('\n').slice(0, 2000) || null,
  });
}
rows.push({
  id: '4.1',
  name: 'Block 4.1 PDF receipts (sale, return, Report Z): download/audit/render/print attempt',
  status: block4Pdfs ? (block4Pdfs.passed ? 'PASS' : 'FAIL') : 'NOT_RUN',
  durationMs: 0,
  evidence: ['artifacts/pilot-e2e/block4-pdfs.json', 'artifacts/pilot-e2e/pdfs/pdf-audit.json', 'artifacts/pilot-e2e/pdfs/manifest.json', 'artifacts/pilot-e2e/pdfs/print-attempt.json'],
  detail: block4Pdfs
    ? `pdfs=${block4Pdfs.pdfCount} headersOk=${block4Pdfs.allHeadersOk} audit=${block4Pdfs.textAuditPassed} renderedPages=${block4Pdfs.renderedPages} print available=${block4Pdfs.printAttempt?.available}`
    : 'block4-pdfs no ejecutado',
  assertions: { total: 0, failed: [] },
});
rows.push({
  id: '4.2',
  name: 'Block 4.2 Manual backup + pg_restore into commandcenter_pilot_restore_check + row counts',
  status: block4Backup ? (block4Backup.passed ? 'PASS' : 'FAIL') : 'NOT_RUN',
  durationMs: 0,
  evidence: ['artifacts/pilot-e2e/block4-backup-restore.json', 'artifacts/pilot-e2e/backup'],
  detail: block4Backup
    ? `backupStatus=${block4Backup.backupApi?.backupLog?.status} file=${block4Backup.backupApi?.backupLog?.fileName} bytes=${block4Backup.dumpFile?.sizeBytes} sha256Match=${block4Backup.dumpFile?.sha256MatchesApi} restoreExit=${block4Backup.restore?.exitCode} countsMatch=${block4Backup.rowCounts?.countsMatch}`
    : 'block4-backup-restore no ejecutado',
  assertions: { total: 0, failed: [] },
});
{
  const pa = block4Pdfs?.printAttempt;
  rows.push({
    id: '4.1-MANUAL',
    name: 'Hardware: impresión física en impresora térmica (corte/avance/legibilidad) y flujo de impresión virtual Microsoft Print to PDF',
    status: pa?.attempted && pa?.success ? 'PASS' : 'MANUAL_HARDWARE',
    durationMs: 0,
    evidence: ['artifacts/pilot-e2e/pdfs/print-attempt.json', 'artifacts/pilot-e2e/pdfs/render'],
    detail: pa
      ? `spooler=${pa.spooler ?? 'unknown'}; virtualPrinterAvailable=${pa.available}; attempted=${pa.attempted}; notes=${(pa.notes || []).join('; ')}; thermal roll => MANUAL_HARDWARE`
      : 'Verificación manual de impresora térmica real (MANUAL_HARDWARE).',
    assertions: { total: 0, failed: [] },
  });
  rows.push({
    id: '4.2-MANUAL',
    name: 'Infraestructura: UPS de servidor/router, IP estática / reserva DHCP y enlace de red',
    status: 'MANUAL_HARDWARE',
    durationMs: 0,
    evidence: ['artifacts/pilot-e2e/run-summary.json'],
    detail: (runSummary.lanIp ? `IP LAN usada en esta corrida: ${runSummary.lanIp}. ` : '') + 'Verificación física de UPS/router e IP estática/DHCP reservation: MANUAL_HARDWARE. Nota: durante la sesión la IP LAN asignada por DHCP cambió (fue .36 y pasó a .54); el backend calcula AllowedHosts al arrancar, por lo que un cambio de IP exige reiniciar Backend.API (refuerza la necesidad de IP estática/DHCP reservation).',
    assertions: { total: 0, failed: [] },
  });
}

const rowOrder = ['1.1', '1.2', '1.3', '1.4', '1.5', '1.6', '1.7', '2.1', '2.2', '2.3', '2.4', '3.1', '3.2', '4.1', '4.2', '4.1-MANUAL', '4.2-MANUAL'];
rows.sort((a, b) => {
  const ia = rowOrder.indexOf(a.id);
  const ib = rowOrder.indexOf(b.id);
  return (ia < 0 ? 999 : ia) - (ib < 0 ? 999 : ib);
});

const counts = rows.reduce((acc, row) => {
  acc[row.status] = (acc[row.status] || 0) + 1;
  return acc;
}, {});

// Curated root-cause notes for known product findings (no production code was modified).
const curatedFindings = [];
const rowById = Object.fromEntries(rows.map((r) => [r.id, r]));
const hasFailedAssertion = (id, text) => (rowById[id]?.assertions?.failed || []).some((f) => `${f.name} ${f.detail}`.toLowerCase().includes(text.toLowerCase()));

if (rowById['1.7']?.status === 'FAIL') {
  curatedFindings.push({
    id: '1.7',
    title: 'WPF checkout rechaza pago USD en exceso para venta de $1 ("Monto Excedido") y no permite calcular/registrar vuelto',
    evidence: 'Captura 1-7-usd-overpayment-blocked.png; assert "WPF checkout accepts $10 USD payment for $1 sale to compute high change". Parte A (cambio de cliente a crédito, crédito disponible/vencimiento/estado crediticio visibles) PASS.',
    rootCause: 'Desktop.Client.Core/ViewModels/CheckoutViewModel.Payments.cs (AddPayment) rechaza el pago cuando ambos montos (USD y Bs.S) exceden el restante: "Monto Excedido | El monto ingresado excede el saldo restante de la venta.". El backend también limita RoundingAdjustment a [-1000, 1000] en Core/DTOs/SaleRequestDtos.cs:32.',
  });
}
if (rowById['2.3']?.status === 'FAIL') {
  curatedFindings.push({
    id: '2.3',
    title: 'Ventas con vuelto > 1.000 Bs.S fallan al completar: backend rechaza RoundingAdjustment fuera de [-1000, 1000]',
    evidence: 'artifacts/pilot-e2e/web/block2-3-change.json y capturas block2-3-*: $10 pagado $20 -> HTTP 400 {"errors":{"RoundingAdjustment":["El ajuste de redondeo está fuera de los límites operacionales (-1000 a 1000)."]}} (preview roundingAdjustment 9399.20); $1 pagado $10 -> HTTP 400 (preview 8459.28). El caso bajo tope $0.07 pagado $1 con vuelto por Pago Móvil (referencia obligatoria) completó OK.',
    rootCause: 'Core/DTOs/SaleRequestDtos.cs:32 ([Range(-1000,1000)] sobre RoundingAdjustment) rechaza el vuelto alto aunque la UI calcule totales exactos sin tope de 1.000 Bs.S.',
  });
}
if (rowById['2.4']?.status === 'FAIL') {
  curatedFindings.push({
    id: '2.4',
    title: 'Logout no revoca el JWT anterior (token viejo sigue devolviendo HTTP 200 en /api/sales/start)',
    evidence: 'artifacts/pilot-e2e/web/block2-4-session-rate.json: sincronización de logout entre pestañas PASS y guardia de tasa 0 PASS; llamada con token previo al logout devolvió HTTP 200 (se esperaba 401).',
    rootCause: 'Backend.API/Controllers/AuthController.cs: el logout limpia cookie/sesión local del cliente pero no rota el security stamp ni invalida el bearer token emitido; [RequireSecurityStampValidation] no lo rechaza.',
  });
}
if (rowById['3.2']?.status === 'FAIL') {
  if (hasFailedAssertion('3.2', 'Igualar todo') || (rowById['3.2']?.data?.igualarTodoError)) {
    curatedFindings.push({
      id: '3.2',
      title: 'WPF "Igualar todo" copia esperados electrónicos negativos al declarado y el servidor rechaza el cierre con HTTP 400',
      evidence: 'Captura 3-2-igualar-todo-negative-400.png / 3-2-confirm-dialog.png; error: "El monto declarado para \'Pago Móvil\' no puede ser negativo." (el Pago Móvil neto del turno es negativo por devolución/vuelto electrónico). Luego se declararon valores válidos manualmente y el cierre se procesó.',
      rootCause: 'Desktop.Client.Core/ViewModels/DailyClosureViewModel.cs (EqualizeAll/EqualizeRow) asigna ActualAmountBsS = ExpectedAmountBsS incluso para métodos electrónicos con esperado negativo; el servidor valida en Sales.Module/Services/DailyClosureService.Rules.cs (RecalculateTotals) que el monto declarado no sea negativo.',
    });
  }
  if (hasFailedAssertion('3.2', 'Devoluciones electrónicas')) {
    curatedFindings.push({
      id: '3.2',
      title: 'WPF no muestra la sección "Devoluciones electrónicas" tras un cierre exitoso (el POST no devuelve electronicRefunds)',
      evidence: 'La respuesta persistida GET /api/dailyclosure/by-date y el PDF Reporte Z sí listan la devolución DEV-... de Pago Móvil con referencia; la sección WPF queda oculta tras el cierre normal.',
      rootCause: 'El POST /api/dailyclosure responde CloseShiftResult (sin electronicRefunds) y DailyClosureViewModel solo puebla ElectronicRefunds desde LastCreatedClosure (POST) o la recuperación por conflicto; el endpoint by-date sí lo incluye.',
    });
  }
  curatedFindings.push({
    id: '3.2',
    title: 'Fila WPF "Efectivo USD" del cierre diario declara en Bs.S pero el backend interpreta el declarado USD como moneda nativa',
    evidence: `Fila Efectivo USD muestra Esperado 939,92 Bs.S pero el backend multiplica el declarado por la tasa (declared * rate) en BuildDeclaredDetails; "Igualar todo" enviaría 939,92 como USD (≈883.372,80 Bs.S). En la corrida se declaró manualmente el valor nativo USD (${fmt(rowById['3.2']?.data?.declaredInput_4)}) y el detalle quedó cuadrado en Bs.S (${JSON.stringify(rowById['3.2']?.data?.closureDetailUsd || {})}).`,
    rootCause: 'Desktop.Client.Core/ViewModels/DailyClosureViewModel.cs LockDetailRow/ConfirmClosure envía ActualAmountBsS crudo; Sales.Module/Services/DailyClosureService.Rules.cs (BuildDeclaredDetails) convierte declared.Amount * exchangeRate para métodos USD y calcula el esperado con ExpectedAmountUsd.',
  });
}

// Backend log excerpt for failures.
let backendExcerpt = [];
for (const logPath of [A('backend/backend.log'), A('backend/backend.err.log')]) {
  if (!existsSync(logPath)) continue;
  try {
    const lines = readFileSync(logPath, 'utf8').split(/\r?\n/);
    const matched = lines.filter((l) => /RoundingAdjustment|ajuste de redondeo|no puede ser negativo|Bad Request|status=400|400 Bad/i.test(l));
    backendExcerpt.push(...matched.slice(-8));
  } catch { /* ignore */ }
}

const overall = {
  counts,
  wpfFail: wpfAll.filter((r) => r.Status !== 'PASS').map((r) => r.Id),
  webFail: webSpecs.filter((s) => s.status !== 'PASS').map((s) => s.id),
  block4Fail: ['4.1', '4.2'].filter((id) => rowById[id]?.status !== 'PASS'),
  gitIntegrityPass,
  teardownOk: Boolean(teardown.ok),
  fatalError: runSummary.fatalError || null,
};

const jsonReport = {
  generatedAt: new Date().toISOString(),
  runSummary,
  overall,
  gitIntegrity: gitEvidence,
  teardown,
  matrix: rows,
  webSpecs,
  curatedFindings,
  block4: { pdfs: block4Pdfs, pdfAudit, backupRestore: block4Backup },
  backendExcerpt,
  stateSummary: {
    apiBase: state.apiBase,
    rate: state.rate,
    db: state.db,
    products: state.products,
    paymentMethods: state.paymentMethods,
  },
};
writeFileSync(A('final-report.json'), JSON.stringify(jsonReport, null, 2), 'utf8');

// Markdown report (Spanish, neutral technical register).
const md = [];
md.push('# Pilot E2E — Reporte final (WPF + Web + PostgreSQL aislado)');
md.push('');
md.push(`Generado: ${new Date().toISOString()}`);
md.push('');
md.push('## Resumen ejecutivo');
md.push('');
md.push(`- Rama/HEAD: \`${gitEvidence.head || 'n/d'}\` — sin commits automáticos; cambios acotados al fix de producción y harness/fixture de prueba.`);
md.push(`- IP LAN usada: \`${runSummary.lanIp || 'n/d'}\`; API LAN: \`${runSummary.apiBase || 'n/d'}\`; Web LAN: \`${runSummary.webUrl || 'n/d'}\`; DB aislada: \`commandcenter_pilot_e2e\`.`);
md.push(`- Resultados: ${Object.entries(counts).map(([k, v]) => `${k}=${v}`).join(', ')}.`);
md.push(`- Higiene de alcance Git: ${gitIntegrityPass ? 'PASS' : 'FAIL'} (cambios versionados=${diffNames.length}, fuera de alcance=${outOfScopeChanges.length}, untracked fuera de alcance=${untrackedOutOfScope.length}).`);
md.push(`- Teardown DBs temporales: ${teardown.ok ? 'PASS' : (teardown.keepDbs ? 'OMITIDO (-KeepDbs)' : 'FAIL')} (restantes=${teardown.remainingTempDatabases}).`);
if (runSummary.fatalError) md.push(`- ERROR FATAL de orquestación: ${fmt(runSummary.fatalError)}`);
md.push('');

md.push('## Matriz de resultados');
md.push('');
md.push('| ID | Escenario | Estado | Duración (ms) | Detalle | Evidencia |');
md.push('| --- | --- | --- | ---: | --- | --- |');
for (const row of rows) {
  const ev = (row.evidence || []).slice(0, 4).map((e) => `\`${e}\``).join('<br>');
  md.push(`| ${fmt(row.id)} | ${fmt(row.name)} | **${fmt(row.status)}** | ${row.durationMs || ''} | ${fmt((row.detail || '').slice(0, 260))} | ${ev} |`);
}
md.push('');

md.push('## Hallazgos (FAIL) y análisis de causa raíz');
md.push('');
if (curatedFindings.length === 0 && rows.every((r) => r.status !== 'FAIL')) {
  md.push('Sin fallos.');
}
for (const f of curatedFindings) {
  md.push(`### ${f.id} — ${f.title}`);
  md.push('');
  md.push(`- **Evidencia:** ${f.evidence}`);
  md.push(`- **Causa raíz (código de producción, no modificado):** ${f.rootCause}`);
  md.push('');
}
for (const row of rows.filter((r) => r.status === 'FAIL' && !curatedFindings.some((f) => f.id === r.id))) {
  md.push(`### ${row.id} — ${row.name}`);
  md.push('');
  const failed = row.assertions?.failed || [];
  if (failed.length) {
    for (const f of failed.slice(0, 8)) md.push(`- **Assert fallido:** ${fmt(f.name)} — ${fmt(String(f.detail || '').slice(0, 500))}`);
  } else if (row.error) {
    md.push('```');
    md.push(String(row.error).slice(0, 1500));
    md.push('```');
  }
  md.push('');
}
if (backendExcerpt.length) {
  md.push('### Extracto de log Backend.API');
  md.push('');
  md.push('```');
  md.push(...backendExcerpt.map((l) => String(l).slice(0, 260)));
  md.push('```');
  md.push('');
}

md.push('## Block 4 — Evidencia detallada');
md.push('');
if (block4Pdfs) {
  md.push('### 4.1 PDFs descargados/auditados/renderizados');
  md.push('');
  md.push(`- Estado: **${block4Pdfs.passed ? 'PASS' : 'FAIL'}**; PDFs=${block4Pdfs.pdfCount}; headers %PDF- OK=${block4Pdfs.allHeadersOk}; auditoría de texto=${block4Pdfs.textAuditPassed}; páginas renderizadas=${block4Pdfs.renderedPages}.`);
  for (const p of block4Pdfs.pdfs || []) {
    md.push(`  - \`${p.file}\` — ${p.description || p.id}; HTTP ${p.httpStatus}; ${p.contentType}; ${p.sizeBytes} bytes; header ${p.header}; endpoint: \`${p.endpoint}\``);
  }
  if (pdfAudit?.results) {
    for (const r of pdfAudit.results) {
      md.push(`  - Auditoría \`${r.file}\`: pages=${r.pages}; dates=${(r.dateMatches || []).slice(0, 2).join(', ')}; money=${(r.moneyMatches || []).slice(0, 3).join(', ')}; passed=${r.passed}; checks=${Object.entries(r.checks || {}).map(([k, v]) => `${k}:${v}`).join(', ')}`);
    }
  }
  const pa = block4Pdfs.printAttempt;
  md.push(`- Intento impresión virtual: available=${pa?.available}, attempted=${pa?.attempted}, success=${pa?.success}, spooler=${pa?.spooler ?? 'n/d'}, notas=${(pa?.notes || []).join('; ')}.`);
  md.push(`- Render PNG: ver \`artifacts/pilot-e2e/pdfs/render/\` (${block4Pdfs.renderedPages || 0} páginas).`);
  md.push(`- Impresora térmica física (corte/avance/legibilidad): **MANUAL_HARDWARE**.`);
  md.push('');
} else {
  md.push('- 4.1: sin datos de ejecución.');
  md.push('');
}
if (block4Backup) {
  md.push('### 4.2 Backup manual + pg_restore + conteos de filas');
  md.push('');
  md.push(`- Estado: **${block4Backup.passed ? 'PASS' : 'FAIL'}**; API \`/api/admin/backups/run\` HTTP ${block4Backup.backupApi?.httpStatus}; status=${block4Backup.backupApi?.backupLog?.status}; archivo=\`${block4Backup.backupApi?.backupLog?.fileName}\`; bytes=${block4Backup.dumpFile?.sizeBytes}; sha256 coincide=${block4Backup.dumpFile?.sha256MatchesApi}.`);
  md.push(`- Restauración en \`${block4Backup.restore?.database}\` con pg_restore: exit=${block4Backup.restore?.exitCode} (${block4Backup.restore?.succeeded ? 'OK' : 'FALLÓ'}). Comando: \`${block4Backup.restore?.command}\`.`);
  md.push('');
  md.push('| Tabla | Fuente | Restaurada | Coincide |');
  md.push('| --- | ---: | ---: | --- |');
  for (const t of block4Backup.rowCounts?.tables || []) {
    md.push(`| ${t.table} | ${t.source} | ${t.restored} | ${t.match ? 'SÍ' : 'NO'} |`);
  }
  md.push('');
  md.push(`- Teardown: ${block4Backup.teardown}`);
  md.push('- UPS servidor/router e IP estática / DHCP reservation: **MANUAL_HARDWARE**.');
  md.push('');
} else {
  md.push('- 4.2: sin datos de ejecución.');
  md.push('');
}

md.push('## Teardown y bases temporales');
md.push('');
md.push('```json');
md.push(JSON.stringify(teardown, null, 2));
md.push('```');
md.push('');

md.push('## Integridad e higiene Git (alcance del fix)');
md.push('');
md.push(`- \`git rev-parse HEAD\`: \`${gitEvidence.head}\``);
md.push(`- \`git diff --name-only\`: ${gitEvidence.diffNames.length ? '`' + gitEvidence.diffNames.join('`, `') + '`' : '(vacío)'}`);
md.push(`- \`git diff --cached --name-only\`: ${gitEvidence.diffCachedNames.length ? '`' + gitEvidence.diffCachedNames.join('`, `') + '`' : '(vacío)'}`);
md.push(`- Archivos versionados modificados: ${diffNames.length}; fuera de alcance: ${outOfScopeChanges.length ? '`' + outOfScopeChanges.join('`, `') + '`' : '(ninguno)'}.`);
md.push(`- Nota: el baseline S3 de "cero cambios de producción" correspondía a la tarea E2E previa; esta tarea aplica los fixes de producción solicitados sin tocar packages, `+"`*.csproj`"+`, migraciones, appsettings ni docs.`);
md.push('- `git status --short`:');
md.push('```');
md.push(gitEvidence.statusLines.join('\n'));
md.push('```');
md.push('');

md.push('## Comandos reproducibles (PowerShell)');
md.push('');
md.push('```powershell');
md.push('# Corrida completa limpia (reset DB, build Release, backend, proxies, seed, WPF/Web/Block4, teardown, reporte):');
md.push('pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/pilot-e2e/run-pilot-e2e.ps1');
md.push('');
md.push('# Pasos individuales equivalentes (pwsh 7, desde la raíz del repo):');
md.push('$pw = ((Get-Content .env | Where-Object { $_ -match "^DB_PASSWORD=" } | Select-Object -First 1) -split "=",2)[1].Trim().Trim(\'"\')');
md.push('$env:PGPASSWORD = $pw');
md.push('& "C:\\Program Files\\PostgreSQL\\18\\bin\\psql.exe" -U postgres -h localhost -d postgres -v ON_ERROR_STOP=1 -c \'DROP DATABASE IF EXISTS "commandcenter_pilot_e2e" WITH (FORCE); CREATE DATABASE "commandcenter_pilot_e2e";\'');
md.push('# Backend.API (Release) con DB aislada, backup en artifacts/pilot-e2e/backup y seed password:');
md.push('$env:ASPNETCORE_ENVIRONMENT="Development"; $env:PORT="5000"; $env:DB_PASSWORD=$pw;');
md.push('$env:ConnectionStrings__DefaultConnection="Host=localhost;Port=5432;Database=commandcenter_pilot_e2e;Username=postgres;Password=$pw";');
md.push('$env:SystemSettings__AdminSeedPassword="PilotSeed!2026"; $env:BcvSettings__AutoSyncIntervalMinutes="0";');
md.push('$env:Backup__Enabled="true"; $env:Backup__Directory="$PWD\\artifacts\\pilot-e2e\\backup"; $env:Backup__PostgresBinPath="C:\\Program Files\\PostgreSQL\\18\\bin"; $env:Backup__ProcessTimeoutMinutes="5"');
md.push('Start-Process Backend.API\\bin\\Release\\net10.0\\Backend.API.exe -WorkingDirectory Backend.API\\bin\\Release\\net10.0');
md.push('Start-Process node.exe -ArgumentList "scripts/pilot-e2e/tcp-proxy.mjs --host=<LAN_IP> --port=5050 --targetHost=127.0.0.1 --targetPort=5000 --controlPort=5051 --log=artifacts/pilot-e2e/proxy/lan-proxy.log"');
md.push('Start-Process node.exe -ArgumentList "scripts/pilot-e2e/tcp-proxy.mjs --host=127.0.0.1 --port=5100 --targetHost=127.0.0.1 --targetPort=5001 --controlPort=5101 --log=artifacts/pilot-e2e/wpf/proxy.log"');
md.push('node scripts/pilot-e2e/seed-pilot.mjs --api=http://<LAN_IP>:5050 --db=commandcenter_pilot_e2e');
md.push('$env:VITE_API_URL="http://<LAN_IP>:5050"; Start-Process cmd.exe -ArgumentList "/c npm --prefix Web.Frontend run dev -- --host 0.0.0.0 --port 5173 --strictPort"');
md.push('# WPF Block 1 + Block 3 (harness FlaUI/UIA3; requiere sesión interactiva):');
md.push('$env:PILOT_DB_CONNECTION="Host=localhost;Port=5432;Database=commandcenter_pilot_e2e;Username=postgres;Password=$pw"');
md.push('tests\\PilotUiAutomation\\bin\\Release\\net10.0-windows\\PilotUiAutomation.exe --repo="$PWD" --only=1.1,1.2,1.3,1.4,1.5,1.6,1.7');
md.push('# Web Playwright móvil por LAN:');
md.push('$env:PILOT_WEB_URL="http://<LAN_IP>:5173"; Push-Location Web.Frontend; npx playwright test --config playwright.pilot.config.js; Pop-Location');
md.push('# WPF Block 3:');
md.push('tests\\PilotUiAutomation\\bin\\Release\\net10.0-windows\\PilotUiAutomation.exe --repo="$PWD" --only=3.1,3.2');
md.push('# Block 4:');
md.push('node scripts/pilot-e2e/block4-pdfs.mjs');
md.push('node scripts/pilot-e2e/block4-backup-restore.mjs');
md.push('# Reporte:');
md.push('node scripts/pilot-e2e/build-report.mjs');
md.push('```');
md.push('');
md.push('## Notas MANUAL_HARDWARE');
md.push('');
md.push('- Impresora térmica real: verificar corte/avance y legibilidad del rollo (el entorno no tiene impresora física).');
md.push('- Impresión virtual `Microsoft Print to PDF`: si el servicio Spooler/impresora no está disponible en el host, se registra como MANUAL_HARDWARE (ver `artifacts/pilot-e2e/pdfs/print-attempt.json`).');
md.push('- UPS del servidor/router y configuración de IP estática / reserva DHCP: verificación física. Nota de esta corrida: la IP LAN asignada por DHCP cambió de 192.168.1.36 a 192.168.1.54 durante la sesión; el backend calcula `AllowedHosts` al arrancar, por lo que un cambio de IP requiere reiniciar Backend.API.');
md.push('');

writeFileSync(A('final-report.md'), md.join('\n'), 'utf8');
console.log(`[report] overall=${JSON.stringify(overall)}`);
process.exit(0);
