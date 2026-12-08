import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { Writable } from 'node:stream';
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  MAX_BATCH_SIZE_LIMIT,
  parseCliArgs,
  partitionTestFiles,
  parseNodeTestSummary,
  runBatchedTests,
} from './run-tests-batched.mjs';

function createNoopStream() {
  return new Writable({
    write(_chunk, _encoding, callback) {
      callback();
    },
  });
}

test('partitionTestFiles splits [3, 4, 3, 5, 2] within maxBatchSize=10 in deterministic order', () => {
  const entries = [
    { file: 'a.test.js', estimatedTests: 3 },
    { file: 'b.test.js', estimatedTests: 4 },
    { file: 'c.test.js', estimatedTests: 3 },
    { file: 'd.test.js', estimatedTests: 5 },
    { file: 'e.test.js', estimatedTests: 2 },
  ];

  const batches = partitionTestFiles(entries, { maxBatchSize: 10 });

  assert.equal(batches.length, 2);
  assert.deepEqual(batches[0], {
    batchNumber: 1,
    files: ['a.test.js', 'b.test.js', 'c.test.js'],
    estimatedTests: 10,
  });
  assert.deepEqual(batches[1], {
    batchNumber: 2,
    files: ['d.test.js', 'e.test.js'],
    estimatedTests: 7,
  });
  for (const batch of batches) {
    assert.ok(batch.estimatedTests <= 10);
  }
  assert.deepEqual(
    batches.flatMap((batch) => batch.files),
    entries.map((entry) => entry.file),
  );
});

test('partitionTestFiles isolates oversized file (15 > 10) into single-file batch while neighbors pack <= 10', () => {
  const entries = [
    { file: 'neighbor-1.test.js', estimatedTests: 4 },
    { file: 'neighbor-2.test.js', estimatedTests: 5 },
    { file: 'oversized.test.js', estimatedTests: 15 },
    { file: 'neighbor-3.test.js', estimatedTests: 6 },
    { file: 'neighbor-4.test.js', estimatedTests: 4 },
  ];

  const batches = partitionTestFiles(entries, { maxBatchSize: 10 });

  assert.equal(batches.length, 3);
  assert.deepEqual(batches[0], {
    batchNumber: 1,
    files: ['neighbor-1.test.js', 'neighbor-2.test.js'],
    estimatedTests: 9,
  });
  assert.deepEqual(batches[1], {
    batchNumber: 2,
    files: ['oversized.test.js'],
    estimatedTests: 15,
  });
  assert.equal(batches[1].files.length, 1);
  assert.deepEqual(batches[2], {
    batchNumber: 3,
    files: ['neighbor-3.test.js', 'neighbor-4.test.js'],
    estimatedTests: 10,
  });
  assert.ok(batches[0].estimatedTests <= 10);
  assert.ok(batches[2].estimatedTests <= 10);
  assert.deepEqual(
    batches.flatMap((batch) => batch.files),
    entries.map((entry) => entry.file),
  );
});

test('parseNodeTestSummary parses spec and TAP summary counts accurately', () => {
  const specOutput = [
    '✔ renders cart summary (2.1ms)',
    'ℹ tests 18',
    'ℹ suites 4',
    'ℹ pass 16',
    'ℹ fail 1',
    'ℹ cancelled 0',
    'ℹ skipped 1',
    'ℹ todo 0',
  ].join('\n');

  assert.deepEqual(parseNodeTestSummary(specOutput), {
    tests: 18,
    suites: 4,
    pass: 16,
    fail: 1,
    cancelled: 0,
    skipped: 1,
    todo: 0,
    hasSummary: true,
  });

  const tapOutputWithAnsi = [
    'TAP version 13',
    '\u001b[32m# tests 7\u001b[0m',
    '# suites 2',
    '# pass 5',
    '# fail 1',
    '# cancelled 1',
    '# skipped 0',
    '# todo 0',
  ].join('\n');

  assert.deepEqual(parseNodeTestSummary(tapOutputWithAnsi), {
    tests: 7,
    suites: 2,
    pass: 5,
    fail: 1,
    cancelled: 1,
    skipped: 0,
    todo: 0,
    hasSummary: true,
  });

  assert.equal(parseNodeTestSummary('').hasSummary, false);
});

test('runBatchedTests propagates exitCode === 1 when mocked runBatch reports a failure', async () => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'batched-mock-'));
  try {
    fs.writeFileSync(
      path.join(tmpDir, 'a.test.mjs'),
      "import test from 'node:test';\ntest('pass', () => {});\n",
    );
    fs.writeFileSync(
      path.join(tmpDir, 'b.test.mjs'),
      "import test from 'node:test';\ntest('fail', () => {});\n",
    );

    let callCount = 0;
    const outcome = await runBatchedTests({
      srcDir: tmpDir,
      maxBatchSize: 2,
      log: () => {},
      warn: () => {},
      runBatch: async (batch) => {
        callCount += 1;
        if (batch.batchNumber === 1) {
          return { exitCode: 0, stdout: 'ℹ tests 1\nℹ pass 1\nℹ fail 0\n' };
        }
        return { exitCode: 1, stdout: 'ℹ tests 1\nℹ pass 0\nℹ fail 1\n' };
      },
    });

    assert.equal(callCount, 2);
    assert.equal(outcome.exitCode, 1);
    assert.equal(outcome.executedBatches, 2);
    assert.equal(outcome.failedBatches.length, 1);
    assert.equal(outcome.failedBatches[0].batchNumber, 2);
    assert.equal(outcome.totals.tests, 2);
    assert.equal(outcome.totals.pass, 1);
    assert.equal(outcome.totals.fail, 1);
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});

test('runBatchedTests propagates exitCode === 1 for a real failing test file in os.tmpdir()', async () => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'batched-real-'));
  try {
    fs.writeFileSync(
      path.join(tmpDir, 'failing.test.mjs'),
      [
        "import test from 'node:test';",
        "import assert from 'node:assert/strict';",
        "test('intentional failing temp test', () => {",
        '  assert.equal(1, 2);',
        '});',
        '',
      ].join('\n'),
    );

    const outcome = await runBatchedTests({
      srcDir: tmpDir,
      maxBatchSize: 10,
      log: () => {},
      warn: () => {},
      stdout: createNoopStream(),
      stderr: createNoopStream(),
    });

    assert.equal(outcome.exitCode, 1);
    assert.equal(outcome.totalFiles, 1);
    assert.equal(outcome.totalBatches, 1);
    assert.equal(outcome.executedBatches, 1);
    assert.equal(outcome.failedBatches.length, 1);
    assert.equal(outcome.totals.tests, 1);
    assert.equal(outcome.totals.fail, 1);
    assert.equal(outcome.totals.pass, 0);
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});

test('hard max batch size limit (1..1000) rejects > 1000 in parseCliArgs, partitionTestFiles, and runBatchedTests', async () => {
  assert.equal(MAX_BATCH_SIZE_LIMIT, 1000);
  assert.equal(parseCliArgs(['--max-batch-size=1000']).maxBatchSize, 1000);

  assert.throws(
    () => parseCliArgs(['--max-batch-size=1001']),
    /between 1 and 1000/,
  );
  assert.throws(
    () => partitionTestFiles([], { maxBatchSize: 1001 }),
    /between 1 and 1000/,
  );
  await assert.rejects(
    () => runBatchedTests({ maxBatchSize: 1001 }),
    /between 1 and 1000/,
  );
});

test('runBatchedTests returns exitCode === 1 when a mocked batch executes > 1000 real tests', async () => {
  const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'batched-over-limit-'));
  try {
    fs.writeFileSync(
      path.join(tmpDir, 'dynamic.test.mjs'),
      "import test from 'node:test';\ntest('dynamic', () => {});\n",
    );

    const logs = [];
    const warnings = [];
    const outcome = await runBatchedTests({
      srcDir: tmpDir,
      maxBatchSize: MAX_BATCH_SIZE_LIMIT,
      log: (line) => logs.push(line),
      warn: (line) => warnings.push(line),
      runBatch: async () => ({
        exitCode: 0,
        stdout: 'ℹ tests 1001\nℹ pass 1001\nℹ fail 0\n',
      }),
    });

    assert.equal(outcome.exitCode, 1);
    assert.equal(outcome.failedBatches.length, 1);
    assert.equal(outcome.failedBatches[0].exceedsHardLimit, true);
    assert.equal(outcome.oversizedBatches.length, 1);
    assert.equal(outcome.oversizedBatches[0].exceedsHardLimit, true);
    assert.ok(warnings.some((line) => line.includes('límite máximo absoluto de 1000') || line.includes('límite máximo 1000')));
    assert.ok(logs.some((line) => line.includes('Error de límite máximo por lote')));
  } finally {
    fs.rmSync(tmpDir, { recursive: true, force: true });
  }
});
