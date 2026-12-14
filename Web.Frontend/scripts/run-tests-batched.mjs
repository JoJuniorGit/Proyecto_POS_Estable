import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const MAX_BATCH_SIZE_LIMIT = 1000;
export const DEFAULT_MAX_BATCH_SIZE = MAX_BATCH_SIZE_LIMIT;
export const DEFAULT_RESUME_FROM = 1;
export const DEFAULT_MAX_FILES_PER_BATCH = 80;
export const DEFAULT_LOADER_PATH = './test/esbuild-jsx-loader.mjs';
export const DEFAULT_TEST_TIMEOUT_MS = 15000;
export const DEFAULT_BATCH_TIMEOUT_MS = 90000;
export const DEFAULT_CONCURRENCY = Math.max(1, Math.min(4, os.cpus().length));

const PACKAGE_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const DEFAULT_SRC_DIR = path.join(PACKAGE_ROOT, 'src');
const TEST_FILE_PATTERN = /\.test\.(?:m?js|jsx)$/;
const TEST_CALL_PATTERN = /(?:^|[^\w$.])(?:it|test)(?:\.(?:skip|only|todo))?\s*\(/gm;
const SUMMARY_LINE_PATTERN =
  /^[ \t]*[ℹ#][ \t]+(tests|suites|pass|fail|cancelled|skipped|todo)[ \t]+(\d+)\b/gm;
// Strips SGR/CSI ANSI color sequences when child output includes terminal colors (e.g., FORCE_COLOR=1).
const ANSI_ESCAPE_PATTERN = new RegExp(`${String.fromCharCode(27)}\\[[0-?]*[ -/]*[@-~]`, 'g');
const SAFETY_MARGIN = 1.15;

function parsePositiveInt(rawValue, flagName) {
  if (typeof rawValue !== 'string' || !/^\d+$/.test(rawValue)) {
    throw new Error(`${flagName} must be an integer >= 1, received "${rawValue ?? ''}"`);
  }
  const parsed = Number(rawValue);
  if (!Number.isSafeInteger(parsed) || parsed < 1) {
    throw new Error(`${flagName} must be an integer >= 1, received "${rawValue}"`);
  }
  return parsed;
}

function validatePositiveInt(value, name) {
  if (!Number.isInteger(value) || value < 1) {
    throw new Error(`${name} must be an integer >= 1, received ${String(value)}`);
  }
}

function validateMaxBatchSize(value, name = 'maxBatchSize') {
  if (!Number.isInteger(value) || value < 1 || value > MAX_BATCH_SIZE_LIMIT) {
    throw new Error(
      `${name} must be an integer between 1 and ${MAX_BATCH_SIZE_LIMIT}, received ${String(value)}`,
    );
  }
}

function readFlagValue(arg, argv, index, flagPrefix) {
  if (arg.startsWith(`${flagPrefix}=`)) {
    return { value: arg.slice(flagPrefix.length + 1), consumedNext: false };
  }
  const next = argv[index + 1];
  if (next === undefined || next.startsWith('-')) {
    throw new Error(`Missing value for ${flagPrefix}`);
  }
  return { value: next, consumedNext: true };
}

/**
 * Parses CLI flags and optional positional focused test targets for the batched web test runner.
 * @param {string[]} [argv]
 * @returns {{ maxBatchSize: number, resumeFrom: number, failFast: boolean, testTimeoutMs: number, batchTimeoutMs: number, concurrency: number, testTargets: string[] }}
 */
export function parseCliArgs(argv = process.argv.slice(2)) {
  const options = {
    maxBatchSize: DEFAULT_MAX_BATCH_SIZE,
    resumeFrom: DEFAULT_RESUME_FROM,
    failFast: false,
    testTimeoutMs: DEFAULT_TEST_TIMEOUT_MS,
    batchTimeoutMs: DEFAULT_BATCH_TIMEOUT_MS,
    concurrency: DEFAULT_CONCURRENCY,
    testTargets: [],
  };

  let afterDoubleDash = false;
  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    if (!afterDoubleDash && arg === '--') {
      afterDoubleDash = true;
      continue;
    }
    if (afterDoubleDash) {
      options.testTargets.push(arg);
      continue;
    }
    if (arg === '--fail-fast') {
      options.failFast = true;
      continue;
    }
    if (arg === '--max-batch-size' || arg.startsWith('--max-batch-size=')) {
      const { value, consumedNext } = readFlagValue(arg, argv, i, '--max-batch-size');
      const parsed = parsePositiveInt(value, '--max-batch-size');
      validateMaxBatchSize(parsed, '--max-batch-size');
      options.maxBatchSize = parsed;
      if (consumedNext) i += 1;
      continue;
    }
    if (arg === '--resume-from' || arg.startsWith('--resume-from=')) {
      const { value, consumedNext } = readFlagValue(arg, argv, i, '--resume-from');
      options.resumeFrom = parsePositiveInt(value, '--resume-from');
      if (consumedNext) i += 1;
      continue;
    }
    if (arg === '--test-timeout-ms' || arg.startsWith('--test-timeout-ms=')) {
      const { value, consumedNext } = readFlagValue(arg, argv, i, '--test-timeout-ms');
      options.testTimeoutMs = parsePositiveInt(value, '--test-timeout-ms');
      if (consumedNext) i += 1;
      continue;
    }
    if (arg === '--batch-timeout-ms' || arg.startsWith('--batch-timeout-ms=')) {
      const { value, consumedNext } = readFlagValue(arg, argv, i, '--batch-timeout-ms');
      options.batchTimeoutMs = parsePositiveInt(value, '--batch-timeout-ms');
      if (consumedNext) i += 1;
      continue;
    }
    if (arg === '--concurrency' || arg.startsWith('--concurrency=')) {
      const { value, consumedNext } = readFlagValue(arg, argv, i, '--concurrency');
      options.concurrency = parsePositiveInt(value, '--concurrency');
      if (consumedNext) i += 1;
      continue;
    }
    if (!arg.startsWith('-')) {
      options.testTargets.push(arg);
      continue;
    }
    throw new Error(`Unknown argument: ${arg}`);
  }

  return options;
}

/**
 * Recursively discovers *.test.js and *.test.mjs files sorted deterministically.
 * @param {string} searchDir
 * @param {string} [baseDir]
 * @returns {string[]}
 */
export function discoverTestFiles(searchDir, baseDir = searchDir) {
  if (!fs.existsSync(searchDir)) {
    return [];
  }

  const discovered = [];
  const stack = [searchDir];

  while (stack.length > 0) {
    const currentDir = stack.pop();
    const entries = fs.readdirSync(currentDir, { withFileTypes: true });

    for (const entry of entries) {
      if (entry.isDirectory()) {
        if (entry.name !== 'node_modules' && entry.name !== '.git') {
          stack.push(path.join(currentDir, entry.name));
        }
        continue;
      }
      if (entry.isFile() && TEST_FILE_PATTERN.test(entry.name)) {
        const relativePath = path.relative(baseDir, path.join(currentDir, entry.name));
        discovered.push(relativePath.replaceAll('\\', '/'));
      }
    }
  }

  return discovered.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
}

/**
 * Conservatively estimates test cases in a file by counting test()/it() calls plus a 15% buffer.
 * @param {string} sourceText
 * @returns {number}
 */
export function estimateTestCount(sourceText) {
  if (typeof sourceText !== 'string' || sourceText.length === 0) {
    return 1;
  }
  const matches = sourceText.match(TEST_CALL_PATTERN);
  const rawCount = matches ? matches.length : 0;
  return Math.max(1, Math.ceil(rawCount * SAFETY_MARGIN));
}

/**
 * Groups ordered test file entries into batches bounded by estimated tests and file count.
 * @param {Array<{ file: string, estimatedTests: number }>} fileEntries
 * @param {{ maxBatchSize?: number, maxFilesPerBatch?: number }} [options]
 * @returns {Array<{ batchNumber: number, files: string[], estimatedTests: number }>}
 */
export function partitionTestFiles(fileEntries, options = {}) {
  const maxBatchSize = options.maxBatchSize ?? DEFAULT_MAX_BATCH_SIZE;
  const maxFilesPerBatch = options.maxFilesPerBatch ?? DEFAULT_MAX_FILES_PER_BATCH;
  validateMaxBatchSize(maxBatchSize, 'maxBatchSize');
  validatePositiveInt(maxFilesPerBatch, 'maxFilesPerBatch');

  const batches = [];
  let currentFiles = [];
  let currentEstimated = 0;

  for (const entry of fileEntries) {
    const estimated = Math.max(1, Math.trunc(entry.estimatedTests) || 1);
    const exceedsTests = currentEstimated + estimated > maxBatchSize;
    const exceedsFiles = currentFiles.length >= maxFilesPerBatch;

    if (currentFiles.length > 0 && (exceedsTests || exceedsFiles)) {
      batches.push({
        batchNumber: batches.length + 1,
        files: currentFiles,
        estimatedTests: currentEstimated,
      });
      currentFiles = [];
      currentEstimated = 0;
    }

    currentFiles.push(entry.file);
    currentEstimated += estimated;
  }

  if (currentFiles.length > 0) {
    batches.push({
      batchNumber: batches.length + 1,
      files: currentFiles,
      estimatedTests: currentEstimated,
    });
  }

  return batches;
}

/**
 * Parses node:test summary lines (spec or TAP format) from stdout.
 * @param {string} output
 * @returns {{ tests: number, suites: number, pass: number, fail: number, cancelled: number, skipped: number, todo: number, hasSummary: boolean }}
 */
export function parseNodeTestSummary(output) {
  const summary = {
    tests: 0,
    suites: 0,
    pass: 0,
    fail: 0,
    cancelled: 0,
    skipped: 0,
    todo: 0,
    hasSummary: false,
  };

  if (typeof output !== 'string' || output.length === 0) {
    return summary;
  }

  const clean = output.replace(ANSI_ESCAPE_PATTERN, '');
  SUMMARY_LINE_PATTERN.lastIndex = 0;

  for (let match = SUMMARY_LINE_PATTERN.exec(clean); match !== null; match = SUMMARY_LINE_PATTERN.exec(clean)) {
    const [, key, value] = match;
    summary[key] = Number(value);
    summary.hasSummary = true;
  }

  return summary;
}

function createEmptyTotals() {
  return {
    tests: 0,
    suites: 0,
    pass: 0,
    fail: 0,
    cancelled: 0,
    skipped: 0,
    todo: 0,
  };
}

function accumulateTotals(totals, summary) {
  totals.tests += summary.tests;
  totals.suites += summary.suites;
  totals.pass += summary.pass;
  totals.fail += summary.fail;
  totals.cancelled += summary.cancelled;
  totals.skipped += summary.skipped;
  totals.todo += summary.todo;
}

function normalizeTargetCase(value) {
  return process.platform === 'win32' ? value.toLowerCase() : value;
}

function filterTargetFiles(files, testTargets, discoveryBase) {
  if (!Array.isArray(testTargets) || testTargets.length === 0) {
    return { matchedFiles: files, unmatchedTargets: [] };
  }

  const baseName = path.basename(discoveryBase);
  const matchedSet = new Set();
  const unmatchedTargets = [];

  for (const rawTarget of testTargets) {
    const trimmed = typeof rawTarget === 'string' ? rawTarget.trim() : '';
    if (trimmed.length === 0) {
      unmatchedTargets.push(String(rawTarget ?? ''));
      continue;
    }

    let normalized = path.isAbsolute(trimmed)
      ? path.relative(discoveryBase, trimmed)
      : trimmed;
    normalized = normalized.replaceAll('\\', '/').replace(/^\.\//, '');
    if (baseName && normalized.startsWith(`${baseName}/`)) {
      normalized = normalized.slice(baseName.length + 1);
    }

    const needle = normalizeTargetCase(normalized);
    const hits = files.filter((file) => {
      const candidate = normalizeTargetCase(file);
      const fileBase = normalizeTargetCase(path.posix.basename(file));
      return candidate === needle || fileBase === needle || candidate.includes(needle);
    });

    if (hits.length === 0) {
      unmatchedTargets.push(rawTarget);
    } else {
      for (const hit of hits) {
        matchedSet.add(hit);
      }
    }
  }

  return {
    matchedFiles: files.filter((file) => matchedSet.has(file)),
    unmatchedTargets,
  };
}

function killProcessTree(child) {
  if (!child || typeof child.pid !== 'number' || child.pid <= 0) {
    return Promise.resolve();
  }

  if (process.platform === 'win32') {
    return new Promise((resolve) => {
      const killer = spawn('taskkill', ['/PID', String(child.pid), '/T', '/F'], {
        stdio: 'ignore',
        windowsHide: true,
      });
      killer.once('error', () => {
        try {
          child.kill('SIGKILL');
        } catch {
          // Process already exited.
        }
        resolve();
      });
      killer.once('close', () => resolve());
    });
  }

  try {
    process.kill(-child.pid, 'SIGKILL');
  } catch {
    try {
      child.kill('SIGKILL');
    } catch {
      // Process already exited.
    }
  }
  return Promise.resolve();
}

function spawnNodeTestBatch(
  batch,
  { packageRoot, discoveryBase, loaderPath, stdout, stderr, testTimeoutMs, batchTimeoutMs, concurrency },
) {
  return new Promise((resolve) => {
    const testArgs =
      discoveryBase === packageRoot
        ? batch.files
        : batch.files.map((file) => path.resolve(discoveryBase, file));
    const args = [
      '--import',
      loaderPath,
      '--test',
      `--test-timeout=${testTimeoutMs}`,
      `--test-concurrency=${concurrency}`,
      ...testArgs,
    ];
    // Clear inherited node:test context so unit tests invoking runBatchedTests can spawn child node --test runs.
    const childEnv = { ...process.env };
    delete childEnv.NODE_TEST_CONTEXT;
    const child = spawn(process.execPath, args, {
      cwd: packageRoot,
      env: childEnv,
      stdio: ['ignore', 'pipe', 'pipe'],
      detached: process.platform !== 'win32',
      windowsHide: true,
    });

    let stdoutText = '';
    let settled = false;
    let timedOut = false;
    let killPromise = null;
    let fallbackTimer = null;

    const finish = (code) => {
      if (settled) {
        return;
      }
      settled = true;
      clearTimeout(timeoutTimer);
      if (fallbackTimer !== null) {
        clearTimeout(fallbackTimer);
      }
      resolve({
        exitCode: timedOut ? 1 : (code ?? 1),
        stdout: stdoutText,
        timedOut,
      });
    };

    const timeoutTimer = setTimeout(() => {
      if (settled) {
        return;
      }
      timedOut = true;
      const fileLines = batch.files.map((file) => `      * ${file}`).join('\n');
      stderr.write(
        `[TIMEOUT] Lote ${batch.batchNumber} excedió --batch-timeout-ms=${batchTimeoutMs}ms (PID=${child.pid ?? 'desconocido'}):\n${fileLines}\n`,
      );
      killPromise = killProcessTree(child);
      fallbackTimer = setTimeout(() => {
        child.stdout?.destroy();
        child.stderr?.destroy();
        finish(1);
      }, 1500);
      fallbackTimer.unref();
    }, batchTimeoutMs);

    child.stdout.on('data', (chunk) => {
      const text = chunk.toString();
      stdoutText += text;
      stdout.write(chunk);
    });
    child.stderr.on('data', (chunk) => {
      stderr.write(chunk);
    });
    child.on('error', (error) => {
      stderr.write(`Error al iniciar lote ${batch.batchNumber}: ${error.message}\n`);
      finish(1);
    });
    child.on('close', (code) => {
      if (killPromise) {
        killPromise.finally(() => finish(code));
      } else {
        finish(code);
      }
    });
  });
}

function logConsolidatedSummary({
  log,
  batches,
  executedBatches,
  resumeFrom,
  batchTimeoutMs,
  totals,
  oversizedBatches,
  failedBatches,
}) {
  log('\n==================== RESUMEN CONSOLIDADO (WEB) ====================');
  log(
    `Lotes ejecutados: ${executedBatches}/${batches.length}${resumeFrom > 1 ? ` (reanudado desde lote ${resumeFrom})` : ''}`,
  );
  log(
    `Pruebas reales: ${totals.tests} | pass: ${totals.pass} | fail: ${totals.fail} | skipped: ${totals.skipped} | cancelled: ${totals.cancelled} | todo: ${totals.todo}`,
  );

  const limitExceededBatches = oversizedBatches.filter((item) => item.exceedsHardLimit);
  const warningOnlyBatches = oversizedBatches.filter((item) => !item.exceedsHardLimit);

  if (limitExceededBatches.length > 0) {
    log(
      `Error de límite máximo por lote: ${limitExceededBatches.length} lote(s) superaron el límite máximo de ${MAX_BATCH_SIZE_LIMIT} pruebas en ejecución real.`,
    );
  }

  if (warningOnlyBatches.length > 0) {
    log(
      `Advertencias de límite por lote: ${warningOnlyBatches.length} lote(s) superaron maxBatchSize en ejecución real.`,
    );
  }

  if (failedBatches.length > 0) {
    log('Lotes fallidos:');
    for (const failed of failedBatches) {
      const reason = failed.timedOut
        ? `TIMEOUT > ${batchTimeoutMs}ms, exit=${failed.exitCode}`
        : failed.exceedsHardLimit
          ? `exit=${failed.exitCode}, actualTests=${failed.summary.tests} > maxLimit=${MAX_BATCH_SIZE_LIMIT}`
          : `exit=${failed.exitCode}, fail=${failed.summary.fail}, cancelled=${failed.summary.cancelled}`;
      log(`  - Lote ${failed.batchNumber} (${reason}):`);
      for (const file of failed.files) {
        log(`      * ${file}`);
      }
    }
    log(`Para reanudar desde el primer lote fallido: --resume-from=${failedBatches[0].batchNumber}`);
  } else {
    log('Estado final: OK (0 lotes fallidos)');
  }
  log('===================================================================');
}

/**
 * Discovers, partitions, and sequentially runs frontend tests in bounded batches.
 * @param {object} [options]
 * @returns {Promise<{ exitCode: number, totalFiles: number, totalBatches: number, executedBatches: number, failedBatches: Array<object>, oversizedBatches: Array<object>, totals: object, batches: Array<object> }>}
 */
export async function runBatchedTests(options = {}) {
  const {
    maxBatchSize = DEFAULT_MAX_BATCH_SIZE,
    resumeFrom = DEFAULT_RESUME_FROM,
    failFast = false,
    maxFilesPerBatch = DEFAULT_MAX_FILES_PER_BATCH,
    testTimeoutMs = DEFAULT_TEST_TIMEOUT_MS,
    batchTimeoutMs = DEFAULT_BATCH_TIMEOUT_MS,
    concurrency = DEFAULT_CONCURRENCY,
    testTargets = [],
    srcDir = DEFAULT_SRC_DIR,
    packageRoot = PACKAGE_ROOT,
    loaderPath = DEFAULT_LOADER_PATH,
    runBatch = null,
    log = (line) => process.stdout.write(`${line}\n`),
    warn = (line) => process.stderr.write(`${line}\n`),
    stdout = process.stdout,
    stderr = process.stderr,
  } = options;

  validateMaxBatchSize(maxBatchSize, 'maxBatchSize');
  validatePositiveInt(resumeFrom, 'resumeFrom');
  validatePositiveInt(maxFilesPerBatch, 'maxFilesPerBatch');
  validatePositiveInt(testTimeoutMs, 'testTimeoutMs');
  validatePositiveInt(batchTimeoutMs, 'batchTimeoutMs');
  validatePositiveInt(concurrency, 'concurrency');

  const discoveryBase = options.packageRoot ?? (options.srcDir ? srcDir : PACKAGE_ROOT);
  const discoveredFiles = discoverTestFiles(srcDir, discoveryBase);
  const totals = createEmptyTotals();

  if (discoveredFiles.length === 0) {
    warn(`Error: No se encontraron archivos *.test.js ni *.test.mjs en "${srcDir}".`);
    return {
      exitCode: 1,
      totalFiles: 0,
      totalBatches: 0,
      executedBatches: 0,
      failedBatches: [],
      oversizedBatches: [],
      totals,
      batches: [],
    };
  }

  const { matchedFiles: files, unmatchedTargets } = filterTargetFiles(
    discoveredFiles,
    testTargets,
    discoveryBase,
  );
  if (unmatchedTargets.length > 0) {
    warn(
      `Error: Los siguientes filtros/rutas no coincidieron con ningún archivo de prueba en "${srcDir}": ${unmatchedTargets.join(', ')}`,
    );
    return {
      exitCode: 1,
      totalFiles: 0,
      totalBatches: 0,
      executedBatches: 0,
      failedBatches: [],
      oversizedBatches: [],
      totals,
      batches: [],
    };
  }

  const entries = files.map((file) => {
    const content = fs.readFileSync(path.resolve(discoveryBase, file), 'utf8');
    return { file, estimatedTests: estimateTestCount(content) };
  });

  const batches = partitionTestFiles(entries, { maxBatchSize, maxFilesPerBatch });
  log(
    `Plan de ejecución (${files.length} archivos en ${batches.length} lotes, maxBatchSize=${maxBatchSize}, maxFilesPerBatch=${maxFilesPerBatch}, testTimeoutMs=${testTimeoutMs}, batchTimeoutMs=${batchTimeoutMs}, concurrency=${concurrency}):`,
  );
  for (const batch of batches) {
    log(`Lote ${batch.batchNumber}/${batches.length}: ${batch.files.length} archivos, ~${batch.estimatedTests} pruebas estimadas`);
  }

  if (resumeFrom > batches.length) {
    warn(`Error: --resume-from=${resumeFrom} excede el total de lotes (${batches.length}).`);
    return {
      exitCode: 1,
      totalFiles: files.length,
      totalBatches: batches.length,
      executedBatches: 0,
      failedBatches: [],
      oversizedBatches: [],
      totals,
      batches,
    };
  }

  const failedBatches = [];
  const oversizedBatches = [];
  let executedBatches = 0;
  const executeBatch =
    runBatch ??
    ((batch) =>
      spawnNodeTestBatch(batch, {
        packageRoot,
        discoveryBase,
        loaderPath,
        stdout,
        stderr,
        testTimeoutMs,
        batchTimeoutMs,
        concurrency,
      }));

  for (let i = resumeFrom - 1; i < batches.length; i += 1) {
    const batch = batches[i];
    executedBatches += 1;
    log(
      `\n>>> Ejecutando lote ${batch.batchNumber}/${batches.length} (${batch.files.length} archivos, ~${batch.estimatedTests} pruebas estimadas)`,
    );

    const result = await executeBatch(batch, {
      packageRoot,
      loaderPath,
      testTimeoutMs,
      batchTimeoutMs,
      concurrency,
    });
    const summary = parseNodeTestSummary(result?.stdout ?? '');
    accumulateTotals(totals, summary);

    // Post-batch assertion: fail hard above MAX_BATCH_SIZE_LIMIT and warn on sub-limit dynamic inflation.
    const exceedsHardLimit = summary.tests > MAX_BATCH_SIZE_LIMIT;
    if (summary.tests > maxBatchSize || exceedsHardLimit) {
      oversizedBatches.push({
        batchNumber: batch.batchNumber,
        actualTests: summary.tests,
        maxBatchSize,
        exceedsHardLimit,
        files: batch.files,
      });
      const fileList = batch.files.map((file) => `  - ${file}`).join('\n');
      if (exceedsHardLimit) {
        warn(
          `[ERROR] Lote ${batch.batchNumber}/${batches.length} ejecutó ${summary.tests} pruebas reales (> límite máximo ${MAX_BATCH_SIZE_LIMIT}). Divida o reduzca los archivos de este lote:\n${fileList}`,
        );
      } else {
        warn(
          `[ADVERTENCIA] Lote ${batch.batchNumber}/${batches.length} ejecutó ${summary.tests} pruebas reales (> max-batch-size=${maxBatchSize}). Divida o reduzca los archivos de este lote:\n${fileList}`,
        );
      }
    }

    const timedOut = Boolean(result?.timedOut);
    if (timedOut) {
      const fileList = batch.files.map((file) => `  - ${file}`).join('\n');
      warn(
        `[TIMEOUT] Lote ${batch.batchNumber}/${batches.length} excedió --batch-timeout-ms=${batchTimeoutMs}ms:\n${fileList}`,
      );
    }

    const exitCode = result?.exitCode ?? 1;
    const isFailed = exitCode !== 0 || timedOut || summary.fail > 0 || summary.cancelled > 0 || exceedsHardLimit;
    if (isFailed) {
      failedBatches.push({
        batchNumber: batch.batchNumber,
        exitCode: exitCode !== 0 ? exitCode : 1,
        exceedsHardLimit,
        timedOut,
        files: batch.files,
        summary,
      });
      if (failFast) {
        warn(`--fail-fast activo: deteniendo ejecución tras falla en lote ${batch.batchNumber}.`);
        break;
      }
    }
  }

  logConsolidatedSummary({
    log,
    batches,
    executedBatches,
    resumeFrom,
    batchTimeoutMs,
    totals,
    oversizedBatches,
    failedBatches,
  });

  return {
    exitCode: failedBatches.length > 0 ? 1 : 0,
    totalFiles: files.length,
    totalBatches: batches.length,
    executedBatches,
    failedBatches,
    oversizedBatches,
    totals,
    batches,
  };
}

function isDirectCliInvocation() {
  if (!process.argv[1]) {
    return false;
  }
  const entryPath = path.resolve(process.argv[1]);
  const selfPath = path.resolve(fileURLToPath(import.meta.url));
  return process.platform === 'win32'
    ? entryPath.toLowerCase() === selfPath.toLowerCase()
    : entryPath === selfPath;
}

if (isDirectCliInvocation()) {
  try {
    const cliOptions = parseCliArgs(process.argv.slice(2));
    const outcome = await runBatchedTests(cliOptions);
    process.exitCode = outcome.exitCode;
  } catch (error) {
    process.stderr.write(`Error: ${error instanceof Error ? error.message : String(error)}\n`);
    process.exitCode = 1;
  }
}
