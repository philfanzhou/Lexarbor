// Synthetic acceptance tests for frontend browser report verification;
// no browser, build or network required.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  collectDiscoveredTests,
  summarizeDiscovery,
} from './run_frontend_browser_shard.mjs';
import { InvalidReport, verify } from './verify_frontend_browser_reports.mjs';

const VERIFY = fileURLToPath(new URL('./verify_frontend_browser_reports.mjs', import.meta.url));
const COMMIT = 'a'.repeat(40);
const VERSION = '1.65.2';
const SHARDS = 4;
const EXPECTED_TOTAL = 8;

function idFor(number) {
  return `${number.toString(16).padStart(20, '0')}-${(number + 0x1000).toString(16).padStart(20, '0')}`;
}

function fixtureTests() {
  const make = (number, file, title) => ({
    id: idFor(number),
    project: 'chromium',
    file,
    title,
  });
  return [
    make(1, 'admin.spec.ts', 'restores an administrator session'),
    make(2, 'admin.spec.ts', 'creates a book'),
    make(3, 'audio-preview.spec.ts', 'expired 首次失败只重取一次'),
    make(4, 'audio-preview.spec.ts', 'error 首次失败只重取一次'),
    make(5, 'settings.spec.ts', 'settings overview'),
    make(6, 'settings.spec.ts', 'settings save'),
    make(7, 'version.spec.ts', 'version header'),
    make(8, 'version.spec.ts', 'version dialog'),
  ];
}

function passedResult() {
  return {
    workerIndex: 0,
    parallelIndex: 0,
    status: 'passed',
    duration: 12,
    errors: [],
    stdout: '',
    stderr: '',
    retry: 0,
    startTime: '2027-01-02T10:00:00.000Z',
    annotations: [],
    attachments: [],
  };
}

function buildRunReport(tests, shard, shards, version = VERSION) {
  const byFile = new Map();
  for (const item of tests) {
    if (!byFile.has(item.file)) {
      byFile.set(item.file, []);
    }
    byFile.get(item.file).push(item);
  }
  const suites = [...byFile.entries()].map(([file, fileTests]) => ({
    title: file,
    file,
    column: 1,
    line: 1,
    specs: fileTests.map((item, index) => ({
      title: item.title,
      ok: true,
      tags: [],
      id: item.id,
      file: item.file,
      line: 10 + index,
      column: 1,
      tests: [{
        timeout: 30000,
        annotations: [],
        expectedStatus: 'passed',
        projectId: 'chromium',
        projectName: item.project,
        results: [passedResult()],
        status: 'expected',
      }],
    })),
  }));
  return {
    config: {
      version,
      shard: { current: shard, total: shards },
      rootDir: '/repo/frontend/e2e',
      forbidOnly: true,
    },
    suites,
    errors: [],
    stats: {
      startTime: '2027-01-02T10:00:00.000Z',
      duration: 100,
      expected: tests.length,
      skipped: 0,
      unexpected: 0,
      flaky: 0,
    },
  };
}

function withTemporaryDirectory(callback) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'lexarbor-frontend-'));
  try {
    return callback(directory);
  } finally {
    fs.rmSync(directory, { recursive: true, force: true });
  }
}

function shardDirectory(root, index) {
  return path.join(root, `shard-${index}`);
}

function manifestFile(root, index) {
  return path.join(shardDirectory(root, index), 'manifest.json');
}

function reportFile(root, index) {
  return path.join(shardDirectory(root, index), 'report.json');
}

function readJson(file) {
  return JSON.parse(fs.readFileSync(file, 'utf8'));
}

function writeJson(file, value) {
  fs.writeFileSync(file, JSON.stringify(value, null, 2));
}

function digestText(text) {
  return createHash('sha256').update(Buffer.from(text, 'utf8')).digest('hex');
}

function rewriteReport(root, index, report) {
  const text = JSON.stringify(report, null, 2);
  fs.writeFileSync(reportFile(root, index), text, 'utf8');
  const manifest = readJson(manifestFile(root, index));
  manifest.report_sha256 = digestText(text);
  writeJson(manifestFile(root, index), manifest);
}

function writeReports(root, tests, shards, mutate = null) {
  const shardTests = Array.from({ length: shards }, () => []);
  tests.forEach((item, index) => shardTests[index % shards].push(item));
  const discovery = summarizeDiscovery(tests);
  for (let index = 1; index <= shards; index += 1) {
    const directory = shardDirectory(root, index);
    fs.mkdirSync(directory, { recursive: true });
    const assigned = shardTests[index - 1];
    const reportText = JSON.stringify(buildRunReport(assigned, index, shards), null, 2);
    fs.writeFileSync(reportFile(root, index), reportText, 'utf8');
    writeJson(manifestFile(root, index), {
      shard: index,
      shards,
      commit: COMMIT,
      playwright_version: VERSION,
      discovered_total: tests.length,
      discovery,
      report_sha256: digestText(reportText),
      tests: assigned.map((item) => ({ ...item })),
      test_count: assigned.length,
    });
  }
  if (mutate !== null) {
    mutate({ root, tests, shardTests });
  }
}

function reportEntries(report) {
  const entries = [];
  function walk(suite) {
    for (const spec of suite.specs ?? []) {
      for (const test of spec.tests ?? []) {
        entries.push({ spec, test });
      }
    }
    for (const child of suite.suites ?? []) {
      walk(child);
    }
  }
  for (const suite of report.suites) {
    walk(suite);
  }
  return entries;
}

function recomputeStats(report) {
  const counts = { expected: 0, skipped: 0, unexpected: 0, flaky: 0 };
  for (const { test } of reportEntries(report)) {
    if (test.status === 'expected') {
      counts.expected += 1;
    } else if (test.status === 'skipped') {
      counts.skipped += 1;
    } else if (test.status === 'unexpected') {
      counts.unexpected += 1;
    } else if (test.status === 'flaky') {
      counts.flaky += 1;
    }
  }
  Object.assign(report.stats, counts);
}

function markSkipped(spec, test) {
  spec.ok = true;
  test.status = 'skipped';
  test.expectedStatus = 'skipped';
  test.results = [{ ...passedResult(), status: 'skipped' }];
}

function options(overrides = {}) {
  return {
    shards: SHARDS,
    expectedTotal: EXPECTED_TOTAL,
    commit: COMMIT,
    expectedVersion: VERSION,
    allowSkipped: [],
    ...overrides,
  };
}

function runVerifier(root, overrides = {}) {
  const opts = options(overrides);
  const args = [
    VERIFY, root,
    '--shards', String(opts.shards),
    '--expected-total', String(opts.expectedTotal),
    '--commit', opts.commit,
    '--expected-version', opts.expectedVersion,
  ];
  for (const testId of opts.allowSkipped) {
    args.push('--allow-skipped', testId);
  }
  return spawnSync(process.execPath, args, { encoding: 'utf8' });
}

test('complete passing shards verify against the expected total', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS);
    const result = runVerifier(directory);
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout,
      /Frontend browser tests: shards=4 total=8 executed=8 passed=8 skipped=0 flaky=0 status=passed/);
    const { shardTotals, totals } = verify(directory, options());
    assert.deepEqual(shardTotals.map((shard) => shard.total), [2, 2, 2, 2]);
    assert.deepEqual(totals, {
      total: 8, executed: 8, passed: 8, skipped: 0, flaky: 0,
    });
  });
});

test('parameterized tests with distinct identities are not treated as duplicates', () => {
  const tests = fixtureTests();
  const parameterized = tests.filter((item) => item.file === 'audio-preview.spec.ts');
  assert.equal(parameterized.length, 2);
  assert.notEqual(parameterized[0].id, parameterized[1].id);
  withTemporaryDirectory((directory) => {
    writeReports(directory, tests, SHARDS);
    const result = runVerifier(directory);
    assert.equal(result.status, 0, result.stderr);
  });
});

test('empty, malformed and unexecuted reports are rejected', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS);
    fs.writeFileSync(reportFile(directory, 1), '');
    assert.throws(() => verify(directory, options()), InvalidReport);
    fs.writeFileSync(reportFile(directory, 1), '{}');
    assert.throws(() => verify(directory, options()), InvalidReport);
    const emptyReport = buildRunReport([], 1, SHARDS);
    rewriteReport(directory, 1, emptyReport);
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      for (const { spec, test } of reportEntries(report)) {
        markSkipped(spec, test);
      }
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
});

test('missing, duplicate and substituted report tests are rejected', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      const spec = report.suites[0].specs.pop();
      assert.ok(spec);
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      const spec = report.suites[0].specs[0];
      report.suites[0].specs.push(JSON.parse(JSON.stringify(spec)));
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      report.suites[0].specs[0].id = idFor(999);
      report.suites[0].specs[0].title = 'a different test with the same count';
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
});

test('a report from another run cannot masquerade as this run', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS);
    const report = readJson(reportFile(directory, 1));
    report.stats.startTime = '2027-01-01T00:00:00.000Z';
    writeJson(reportFile(directory, 1), report);
    assert.throws(() => verify(directory, options()), /match its manifest/);
  });
});

test('manifest identities must reproduce the discovery hash and agree across shards', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const manifest = readJson(manifestFile(root, 1));
      const replacement = readJson(manifestFile(root, 4)).tests[0];
      manifest.tests[0] = { ...replacement };
      writeJson(manifestFile(root, 1), manifest);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const manifest = readJson(manifestFile(root, 2));
      manifest.discovery.sha256 = 'b'.repeat(64);
      writeJson(manifestFile(root, 2), manifest);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
});

test('missing or extra shard directories are rejected', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS);
    fs.rmSync(shardDirectory(directory, 4), { recursive: true, force: true });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS);
    fs.mkdirSync(shardDirectory(directory, 5), { recursive: true });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
});

test('corrupted reports are rejected without echoing raw content', () => {
  const canary = 'SYNTHETIC_SECRET_VALUE';
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS);
    fs.writeFileSync(reportFile(directory, 1), `{"broken": "${canary}"`);
    const result = runVerifier(directory);
    assert.notEqual(result.status, 0);
    assert.match(result.stderr, /status=invalid/);
    assert.doesNotMatch(result.stdout + result.stderr, new RegExp(canary));
    assert.doesNotMatch(result.stdout + result.stderr, /verify_frontend_browser_reports\.mjs:/);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      report.errors = [{ message: canary }];
      rewriteReport(root, 1, report);
    });
    const result = runVerifier(directory);
    assert.notEqual(result.status, 0);
    assert.doesNotMatch(result.stdout + result.stderr, new RegExp(canary));
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      report.stats.expected += 1;
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
});

test('failed tests are rejected', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      const { spec, test } = reportEntries(report)[0];
      spec.ok = false;
      test.status = 'unexpected';
      test.results = [{ ...passedResult(), status: 'failed', errors: [{ message: 'boom' }] }];
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), /failed test/);
  });
});

test('unexpected skipped tests are rejected', () => {
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests(), SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      const { spec, test } = reportEntries(report)[0];
      markSkipped(spec, test);
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory, options()), /unexpected skipped/);
  });
});

test('allowed skipped tests are accepted only when present and other tests execute', () => {
  const tests = fixtureTests();
  const skipped = tests[1];
  withTemporaryDirectory((directory) => {
    writeReports(directory, tests, SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 2));
      const { spec, test } = reportEntries(report)[0];
      markSkipped(spec, test);
      recomputeStats(report);
      rewriteReport(root, 2, report);
    });
    const allowed = options({ allowSkipped: [skipped.id] });
    const { totals } = verify(directory, allowed);
    assert.deepEqual(totals, {
      total: 8, executed: 7, passed: 7, skipped: 1, flaky: 0,
    });
    const result = runVerifier(directory, { allowSkipped: [skipped.id] });
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /skipped=1 flaky=0 status=passed/);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, tests, SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 2));
      report.suites[0].specs.shift();
      recomputeStats(report);
      rewriteReport(root, 2, report);
    });
    assert.throws(() => verify(directory, options({ allowSkipped: [skipped.id] })),
      InvalidReport);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, tests, SHARDS, ({ root }) => {
      const report = readJson(reportFile(root, 1));
      for (const { spec, test } of reportEntries(report)) {
        markSkipped(spec, test);
      }
      recomputeStats(report);
      rewriteReport(root, 1, report);
    });
    assert.throws(() => verify(directory,
      options({ allowSkipped: [tests[0].id, tests[4].id] })), /did not execute any tests/);
  });
});

test('old commits, old Playwright versions and wrong shard reports are rejected', () => {
  const cases = [
    ['old commit', ({ root }) => {
      const manifest = readJson(manifestFile(root, 1));
      manifest.commit = 'b'.repeat(40);
      writeJson(manifestFile(root, 1), manifest);
    }],
    ['old manifest version', ({ root }) => {
      const manifest = readJson(manifestFile(root, 1));
      manifest.playwright_version = '1.64.0';
      writeJson(manifestFile(root, 1), manifest);
    }],
    ['old report version', ({ root }) => {
      const report = readJson(reportFile(root, 1));
      report.config.version = '1.64.0';
      rewriteReport(root, 1, report);
    }],
    ['wrong shard number', ({ root }) => {
      const report = readJson(reportFile(root, 1));
      report.config.shard.current = 2;
      rewriteReport(root, 1, report);
    }],
    ['wrong shard total', ({ root }) => {
      const report = readJson(reportFile(root, 1));
      report.config.shard.total = 3;
      rewriteReport(root, 1, report);
    }],
  ];
  for (const [label, mutate] of cases) {
    withTemporaryDirectory((directory) => {
      writeReports(directory, fixtureTests(), SHARDS, mutate);
      assert.throws(() => verify(directory, options()), InvalidReport, label);
    });
  }
});

test('new or removed tests cannot slip past the expected total', () => {
  const extra = {
    id: idFor(9),
    project: 'chromium',
    file: 'version.spec.ts',
    title: 'newly added test',
  };
  const tests = [...fixtureTests(), extra];
  withTemporaryDirectory((directory) => {
    writeReports(directory, tests, SHARDS);
    assert.throws(() => verify(directory, options()), InvalidReport);
    const { totals } = verify(directory, options({ expectedTotal: tests.length }));
    assert.equal(totals.total, tests.length);
  });
  withTemporaryDirectory((directory) => {
    writeReports(directory, fixtureTests().slice(0, 7), SHARDS);
    assert.throws(() => verify(directory, options()), InvalidReport);
  });
});

test('discovery parsing validates the Playwright list report', () => {
  const report = {
    config: { version: VERSION },
    suites: [{
      title: 'admin.spec.ts',
      file: 'admin.spec.ts',
      specs: [{
        id: idFor(1),
        file: 'admin.spec.ts',
        title: 'restores a session',
        tests: [{ projectName: 'chromium', status: 'skipped', expectedStatus: 'passed' }],
      }],
    }],
    errors: [],
    stats: { skipped: 1 },
  };
  const tests = collectDiscoveredTests(report);
  assert.deepEqual(tests, [{
    id: idFor(1),
    project: 'chromium',
    file: 'admin.spec.ts',
    title: 'restores a session',
  }]);
  assert.equal(summarizeDiscovery(tests).test_count, 1);
  assert.throws(() => collectDiscoveredTests({ suites: [], errors: [] }), /no tests/);
  assert.throws(() => collectDiscoveredTests({ ...report, errors: [{ message: 'x' }] }), /errors/);
  assert.throws(() => collectDiscoveredTests({
    ...report,
    suites: [{
      specs: [{
        id: idFor(1),
        file: 'admin.spec.ts',
        title: 'restores a session',
        tests: [{ projectName: '' }],
      }],
    }],
  }), /invalid test identity/);
});
