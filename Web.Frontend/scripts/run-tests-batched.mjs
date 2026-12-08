import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const MAX_BATCH_SIZE_LIMIT = 1000;
export const DEFAULT_MAX_BATCH_SIZE = MAX_BATCH_SIZE_LIMIT;
export const DEFAULT_RESUME_FROM = 1;
export const DEFAULT_MAX_FILES_PER_BATCH = 80;
export const DEFAULT_LOADER_PATH = './test/esbuild-jsx-loader.mjs';

const PACKAGE_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const DEFAULT_SRC_DIR = path.join(PACKAGE_ROOT, 'src');
const TEST_FILE_PATTERN = /\.test\.m?js$/;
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
 * Parses CLI flags for the batched web test runner.
 * @param {string[]} [argv]
 * @returns {{ maxBatchSize: number, resumeFrom: number, failFast: boolean }}
 */
export function parseCliArgs(argv = process.argv.slice(2)) {
  const options = {
    maxBatchSize: DEFAULT_MAX_BATCH_SIZE,
    resumeFrom: DEFAULT_RESUME_FROM,
    failFast: false,
  };

  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i];
    if (arg === '--') {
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

function spawnNodeTestBatch(batch, { packageRoot, discoveryBase, loaderPath, stdout, stderr }) {
  return new Promise((resolve) => {
    const testArgs =
      discoveryBase === packageRoot
        ? batch.files
        : batch.files.map((file) => path.resolve(discoveryBase, file));
    const args = ['--import', loaderPath, '--test', ...testArgs];
    // Clear inherited node:test context so unit tests invoking runBatchedTests can spawn child node --test runs.
    const childEnv = { ...process.env };
    delete childEnv.NODE_TEST_CONTEXT;
    const child = spawn(process.execPath, args, {
      cwd: packageRoot,
      env: childEnv,
      stdio: ['ignore', 'pipe', 'pipe'],
    });

    let stdoutText = '';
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
      resolve({ exitCode: 1, stdout: stdoutText });
    });
    child.on('close', (code) => {
      resolve({ exitCode: code ?? 1, stdout: stdoutText });
    });
  });
}

function logConsolidatedSummary({
  log,
  batches,
  executedBatches,
  resumeFrom,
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
      const reason = failed.exceedsHardLimit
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

  const discoveryBase = options.packageRoot ?? (options.srcDir ? srcDir : PACKAGE_ROOT);
  const files = discoverTestFiles(srcDir, discoveryBase);
  const totals = createEmptyTotals();

  if (files.length === 0) {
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

  const entries = files.map((file) => {
    const content = fs.readFileSync(path.resolve(discoveryBase, file), 'utf8');
    return { file, estimatedTests: estimateTestCount(content) };
  });

  const batches = partitionTestFiles(entries, { maxBatchSize, maxFilesPerBatch });
  log(
    `Plan de ejecución (${files.length} archivos en ${batches.length} lotes, maxBatchSize=${maxBatchSize}, maxFilesPerBatch=${maxFilesPerBatch}):`,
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
      spawnNodeTestBatch(batch, { packageRoot, discoveryBase, loaderPath, stdout, stderr }));

  for (let i = resumeFrom - 1; i < batches.length; i += 1) {
    const batch = batches[i];
    executedBatches += 1;
    log(
      `\n>>> Ejecutando lote ${batch.batchNumber}/${batches.length} (${batch.files.length} archivos, ~${batch.estimatedTests} pruebas estimadas)`,
    );

    const result = await executeBatch(batch, { packageRoot, loaderPath });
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

    const exitCode = result?.exitCode ?? 1;
    const isFailed = exitCode !== 0 || summary.fail > 0 || summary.cancelled > 0 || exceedsHardLimit;
    if (isFailed) {
      failedBatches.push({
        batchNumber: batch.batchNumber,
        exitCode: exitCode !== 0 ? exitCode : 1,
        exceedsHardLimit,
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
