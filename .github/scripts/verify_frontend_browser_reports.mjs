#!/usr/bin/env node
// Verify that the frontend browser-test shards cover every discovered test case
// exactly once and that every shard produced a passing JSON report for the
// current commit and Playwright version.
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const REPOSITORY = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
export const TEST_ID_PATTERN = /^[0-9a-f]{20}-[0-9a-f]{20}$/;
const DIGEST_PATTERN = /^[0-9a-f]{64}$/;
const COMMIT_PATTERN = /^[0-9a-f]{40}$/;
const VERSION_PATTERN = /^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?$/;
const USAGE = 'usage: verify_frontend_browser_reports.mjs <reports-dir> --shards <count> '
  + '--expected-total <n> --commit <sha> [--expected-version <version>] '
  + '[--allow-skipped <test-id>]...';
const MANIFEST_KEYS = ['commit', 'discovered_total', 'discovery', 'playwright_version',
  'report_sha256', 'shard', 'shards', 'test_count', 'tests'];
const DISCOVERY_KEYS = ['files', 'sha256', 'test_count'];
const IDENTITY_KEYS = ['file', 'id', 'project', 'title'];
const RESULT_STATUSES = ['passed', 'failed', 'timedOut', 'skipped', 'interrupted'];

export class InvalidReport extends Error {}

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function requireKeys(object, keys) {
  if (!isPlainObject(object)
      || Object.keys(object).sort().join() !== [...keys].sort().join()) {
    throw new InvalidReport();
  }
}

function readText(file, message) {
  let text;
  try {
    text = fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '');
  } catch {
    throw new InvalidReport(message);
  }
  return text;
}

function readJson(file, message) {
  const text = readText(file, message);
  if (text.trim().length === 0) {
    throw new InvalidReport(message);
  }
  try {
    return JSON.parse(text);
  } catch {
    throw new InvalidReport(message);
  }
}

function compareTests(left, right) {
  for (const key of ['id', 'project', 'file', 'title']) {
    if (left[key] < right[key]) {
      return -1;
    }
    if (left[key] > right[key]) {
      return 1;
    }
  }
  return 0;
}

function identityKey(test) {
  return JSON.stringify([test.id, test.project, test.file, test.title]);
}

function sameCounts(left, right) {
  if (left.size !== right.size) {
    return false;
  }
  for (const [key, count] of left) {
    if (right.get(key) !== count) {
      return false;
    }
  }
  return true;
}

function normalizeIdentity(raw) {
  requireKeys(raw, IDENTITY_KEYS);
  if (typeof raw.id !== 'string' || !TEST_ID_PATTERN.test(raw.id)
      || typeof raw.project !== 'string' || raw.project.length === 0
      || raw.project.length > 200
      || typeof raw.file !== 'string' || raw.file.length === 0
      || raw.file.length > 1000
      || typeof raw.title !== 'string' || raw.title.length === 0
      || raw.title.length > 4000) {
    throw new InvalidReport();
  }
  return { id: raw.id, project: raw.project, file: raw.file, title: raw.title };
}

function hashIdentitySet(tests) {
  const ordered = [...tests].sort(compareTests);
  const hash = createHash('sha256');
  const files = new Map();
  for (const test of ordered) {
    hash.update(`${JSON.stringify([test.id, test.project, test.file, test.title])}\n`);
    files.set(test.file, (files.get(test.file) ?? 0) + 1);
  }
  return {
    sha256: hash.digest('hex'),
    files: new Map([...files.entries()].sort(([left], [right]) =>
      (left < right ? -1 : left > right ? 1 : 0))),
  };
}

function normalizeDiscovery(raw) {
  requireKeys(raw, DISCOVERY_KEYS);
  if (!Number.isInteger(raw.test_count) || raw.test_count < 1
      || typeof raw.sha256 !== 'string' || !DIGEST_PATTERN.test(raw.sha256)
      || !isPlainObject(raw.files)) {
    throw new InvalidReport();
  }
  const files = new Map();
  let total = 0;
  for (const [file, count] of Object.entries(raw.files)) {
    if (file.length === 0 || file.length > 1000
        || !Number.isInteger(count) || count < 1) {
      throw new InvalidReport();
    }
    files.set(file, count);
    total += count;
  }
  if (files.size === 0 || total !== raw.test_count) {
    throw new InvalidReport();
  }
  return { testCount: raw.test_count, sha256: raw.sha256, files };
}

function discoverySignature(discovery) {
  return JSON.stringify([discovery.testCount, discovery.sha256,
    [...discovery.files.entries()].sort(([left], [right]) =>
      (left < right ? -1 : left > right ? 1 : 0))]);
}

function readManifest(shardDirectory, index, options) {
  const manifest = readJson(
    path.join(shardDirectory, 'manifest.json'),
    `shard ${index} manifest is missing or unreadable`,
  );
  try {
    requireKeys(manifest, MANIFEST_KEYS);
  } catch {
    throw new InvalidReport(`shard ${index} manifest is malformed`);
  }
  if (manifest.shard !== index || manifest.shards !== options.shards) {
    throw new InvalidReport(`shard ${index} manifest names the wrong shard`);
  }
  if (typeof manifest.commit !== 'string' || manifest.commit !== options.commit) {
    throw new InvalidReport(`shard ${index} manifest is from a different commit`);
  }
  if (typeof manifest.playwright_version !== 'string'
      || manifest.playwright_version !== options.expectedVersion) {
    throw new InvalidReport(`shard ${index} manifest is from a different Playwright version`);
  }
  if (typeof manifest.report_sha256 !== 'string'
      || !DIGEST_PATTERN.test(manifest.report_sha256)) {
    throw new InvalidReport(`shard ${index} manifest is malformed`);
  }
  if (!Number.isInteger(manifest.discovered_total) || manifest.discovered_total < 1
      || manifest.discovered_total !== options.expectedTotal) {
    throw new InvalidReport(`shard ${index} discovery total does not match the expected total`);
  }
  if (!Array.isArray(manifest.tests) || manifest.tests.length === 0
      || !Number.isInteger(manifest.test_count)
      || manifest.test_count !== manifest.tests.length) {
    throw new InvalidReport(`shard ${index} manifest test list is inconsistent`);
  }
  let discovery;
  try {
    discovery = normalizeDiscovery(manifest.discovery);
  } catch {
    throw new InvalidReport(`shard ${index} discovery summary is invalid`);
  }
  if (discovery.testCount !== options.expectedTotal) {
    throw new InvalidReport(`shard ${index} discovery total does not match the expected total`);
  }
  const tests = [];
  const ids = new Map();
  for (const raw of manifest.tests) {
    let test;
    try {
      test = normalizeIdentity(raw);
    } catch {
      throw new InvalidReport(`shard ${index} manifest test entry is invalid`);
    }
    const existing = ids.get(test.id);
    if (existing !== undefined && existing !== identityKey(test)) {
      throw new InvalidReport(`shard ${index} manifest test entry is invalid`);
    }
    ids.set(test.id, identityKey(test));
    tests.push(test);
  }
  return { discovery, tests, reportSha256: manifest.report_sha256 };
}

function readReport(file, expectedSha256, message) {
  let bytes;
  try {
    bytes = fs.readFileSync(file);
  } catch {
    throw new InvalidReport(message);
  }
  if (bytes.length === 0) {
    throw new InvalidReport(message);
  }
  const sha256 = createHash('sha256').update(bytes).digest('hex');
  if (sha256 !== expectedSha256) {
    throw new InvalidReport('a shard report does not match its manifest');
  }
  try {
    return JSON.parse(bytes.toString('utf8').replace(/^\uFEFF/, ''));
  } catch {
    throw new InvalidReport(message);
  }
}

function normalizeReport(raw, index, options, allowedSkipped) {
  const malformed = () => new InvalidReport(`shard ${index} report is malformed`);
  if (!isPlainObject(raw)) {
    throw malformed();
  }
  const { config, suites, errors, stats } = raw;
  if (!isPlainObject(config) || !Array.isArray(suites) || !Array.isArray(errors)
      || !isPlainObject(stats)) {
    throw malformed();
  }
  if (errors.length !== 0) {
    throw new InvalidReport(`shard ${index} report contains errors`);
  }
  if (config.version !== options.expectedVersion) {
    throw new InvalidReport(`shard ${index} report is from a different Playwright version`);
  }
  if (!isPlainObject(config.shard) || config.shard.current !== index
      || config.shard.total !== options.shards) {
    throw new InvalidReport(`shard ${index} report names the wrong shard`);
  }
  for (const key of ['expected', 'skipped', 'unexpected', 'flaky']) {
    if (!Number.isInteger(stats[key]) || stats[key] < 0) {
      throw malformed();
    }
  }
  if (typeof stats.startTime !== 'string' || Number.isNaN(Date.parse(stats.startTime))
      || typeof stats.duration !== 'number' || !Number.isFinite(stats.duration)
      || stats.duration < 0) {
    throw malformed();
  }

  const entries = [];
  function walk(suite, depth) {
    if (!isPlainObject(suite) || depth > 100) {
      throw malformed();
    }
    if (suite.suites !== undefined && !Array.isArray(suite.suites)) {
      throw malformed();
    }
    if (suite.specs !== undefined && !Array.isArray(suite.specs)) {
      throw malformed();
    }
    for (const spec of suite.specs ?? []) {
      if (!isPlainObject(spec) || typeof spec.ok !== 'boolean'
          || !Array.isArray(spec.tests) || spec.tests.length === 0) {
        throw malformed();
      }
      for (const test of spec.tests) {
        if (!isPlainObject(test) || typeof test.projectName !== 'string'
            || typeof test.status !== 'string' || !Array.isArray(test.results)
            || test.results.length === 0) {
          throw malformed();
        }
        let identity;
        try {
          identity = normalizeIdentity({
            id: spec.id,
            project: test.projectName,
            file: spec.file,
            title: spec.title,
          });
        } catch {
          throw malformed();
        }
        entries.push({ ...identity, status: test.status, results: test.results });
      }
    }
    for (const child of suite.suites ?? []) {
      walk(child, depth + 1);
    }
  }
  for (const suite of suites) {
    walk(suite, 0);
  }

  let expectedCount = 0;
  let skippedCount = 0;
  let flakyCount = 0;
  for (const entry of entries) {
    for (const result of entry.results) {
      if (!isPlainObject(result) || typeof result.status !== 'string'
          || !RESULT_STATUSES.includes(result.status)) {
        throw malformed();
      }
    }
    const last = entry.results[entry.results.length - 1];
    if (entry.status === 'expected') {
      if (entry.results.some((result) => result.status !== 'passed')) {
        throw malformed();
      }
      expectedCount += 1;
    } else if (entry.status === 'flaky') {
      if (last.status !== 'passed'
          || !entry.results.slice(0, -1).some((result) => result.status !== 'passed')) {
        throw malformed();
      }
      flakyCount += 1;
    } else if (entry.status === 'skipped') {
      if (last.status !== 'skipped') {
        throw malformed();
      }
      if (!allowedSkipped.has(entry.id)) {
        throw new InvalidReport(`shard ${index} report contains an unexpected skipped test`);
      }
      skippedCount += 1;
    } else if (entry.status === 'unexpected') {
      throw new InvalidReport(`shard ${index} report contains a failed test`);
    } else {
      throw malformed();
    }
  }
  if (stats.expected !== expectedCount || stats.skipped !== skippedCount
      || stats.unexpected !== 0 || stats.flaky !== flakyCount
      || expectedCount + skippedCount + flakyCount !== entries.length) {
    throw new InvalidReport(`shard ${index} report statistics are invalid`);
  }
  if (expectedCount + flakyCount === 0) {
    throw new InvalidReport(`shard ${index} report did not execute any tests`);
  }
  return { entries, expectedCount, skippedCount, flakyCount };
}

export function lockedPlaywrightVersion() {
  let lock;
  try {
    lock = JSON.parse(readText(
      path.join(REPOSITORY, 'frontend', 'package-lock.json'),
      'Playwright version is unavailable',
    ));
  } catch {
    throw new InvalidReport('Playwright version is unavailable');
  }
  const version = lock?.packages?.['node_modules/playwright']?.version;
  if (typeof version !== 'string' || !VERSION_PATTERN.test(version)) {
    throw new InvalidReport('Playwright version is unavailable');
  }
  return version;
}

export function verify(reportsDirectory, options) {
  if (!options || !Number.isInteger(options.shards) || options.shards < 1
      || !Number.isInteger(options.expectedTotal) || options.expectedTotal < 1
      || typeof options.commit !== 'string' || !COMMIT_PATTERN.test(options.commit)
      || typeof options.expectedVersion !== 'string'
      || !VERSION_PATTERN.test(options.expectedVersion)
      || !Array.isArray(options.allowSkipped ?? [])) {
    throw new InvalidReport('invalid arguments');
  }
  const allowSkippedList = options.allowSkipped ?? [];
  for (const testId of allowSkippedList) {
    if (typeof testId !== 'string' || !TEST_ID_PATTERN.test(testId)) {
      throw new InvalidReport('invalid arguments');
    }
  }
  const allowedSkipped = new Set(allowSkippedList);

  const root = path.resolve(reportsDirectory);
  let entries;
  try {
    entries = fs.readdirSync(root, { withFileTypes: true });
  } catch {
    throw new InvalidReport('reports directory is missing');
  }
  const shardEntries = entries
    .filter((entry) => entry.isDirectory() && entry.name.startsWith('shard-'))
    .map((entry) => entry.name);
  const expectedEntries = Array.from({ length: options.shards }, (_, index) =>
    `shard-${index + 1}`);
  const shardSet = new Set(shardEntries);
  if (shardEntries.length !== expectedEntries.length
      || shardSet.size !== expectedEntries.length
      || expectedEntries.some((name) => !shardSet.has(name))) {
    throw new InvalidReport('shard directories do not match the expected shard count');
  }

  const assigned = [];
  const assignedIds = new Map();
  const shardTotals = [];
  let expectedDiscovery = null;
  let expectedDiscoverySignature = null;
  for (let index = 1; index <= options.shards; index += 1) {
    const shardDirectory = path.join(root, `shard-${index}`);
    const { discovery, tests, reportSha256 } = readManifest(shardDirectory, index, options);
    const signature = discoverySignature(discovery);
    if (expectedDiscovery === null) {
      expectedDiscovery = discovery;
      expectedDiscoverySignature = signature;
    } else if (signature !== expectedDiscoverySignature) {
      throw new InvalidReport(`shard ${index} discovered a different test case set`);
    }
    for (const test of tests) {
      const key = identityKey(test);
      const existing = assignedIds.get(test.id);
      if (existing !== undefined && existing !== key) {
        throw new InvalidReport(`shard ${index} manifest test entry is invalid`);
      }
      assignedIds.set(test.id, key);
      assigned.push(test);
    }
    const rawReport = readReport(
      path.join(shardDirectory, 'report.json'),
      reportSha256,
      `shard ${index} report is missing or unreadable`,
    );
    const report = normalizeReport(rawReport, index, options, allowedSkipped);
    const manifestCounts = new Map();
    for (const test of tests) {
      const key = identityKey(test);
      manifestCounts.set(key, (manifestCounts.get(key) ?? 0) + 1);
    }
    const reportCounts = new Map();
    for (const entry of report.entries) {
      const key = identityKey(entry);
      reportCounts.set(key, (reportCounts.get(key) ?? 0) + 1);
    }
    if (!sameCounts(manifestCounts, reportCounts)) {
      throw new InvalidReport(`shard ${index} report tests do not match the assigned test cases`);
    }
    shardTotals.push({
      total: report.entries.length,
      executed: report.expectedCount + report.flakyCount,
      passed: report.expectedCount + report.flakyCount,
      skipped: report.skippedCount,
      flaky: report.flakyCount,
    });
  }

  for (const testId of allowedSkipped) {
    if (!assignedIds.has(testId)) {
      throw new InvalidReport('an allowed skipped test is not in the discovered set');
    }
  }
  const recomputed = hashIdentitySet(assigned);
  if (assigned.length !== options.expectedTotal
      || expectedDiscovery.testCount !== options.expectedTotal
      || recomputed.sha256 !== expectedDiscovery.sha256
      || !sameCounts(recomputed.files, expectedDiscovery.files)) {
    throw new InvalidReport('assigned test cases do not match the discovered test set');
  }
  const totals = {
    total: 0,
    executed: 0,
    passed: 0,
    skipped: 0,
    flaky: 0,
  };
  for (const shard of shardTotals) {
    for (const key of Object.keys(totals)) {
      totals[key] += shard[key];
    }
  }
  if (totals.total !== options.expectedTotal || totals.executed < 1) {
    throw new InvalidReport('aggregate test counts do not match the expected total');
  }
  return { shardTotals, totals };
}

function parseArguments(argv) {
  const options = {
    reportsDirectory: null,
    shards: null,
    expectedTotal: null,
    commit: null,
    expectedVersion: null,
    allowSkipped: [],
  };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    const value = argv[index + 1];
    if (argument === '--shards' && value !== undefined) {
      options.shards = Number(value);
      index += 1;
    } else if (argument === '--expected-total' && value !== undefined) {
      options.expectedTotal = Number(value);
      index += 1;
    } else if (argument === '--commit' && value !== undefined) {
      options.commit = value;
      index += 1;
    } else if (argument === '--expected-version' && value !== undefined) {
      options.expectedVersion = value;
      index += 1;
    } else if (argument === '--allow-skipped' && value !== undefined) {
      options.allowSkipped.push(value);
      index += 1;
    } else if (!argument.startsWith('--') && options.reportsDirectory === null) {
      options.reportsDirectory = argument;
    } else {
      throw new InvalidReport('invalid arguments');
    }
  }
  if (options.reportsDirectory === null || !Number.isInteger(options.shards)
      || options.shards < 1 || !Number.isInteger(options.expectedTotal)
      || options.expectedTotal < 1 || typeof options.commit !== 'string'
      || !COMMIT_PATTERN.test(options.commit)) {
    throw new InvalidReport('invalid arguments');
  }
  if (options.expectedVersion === null) {
    options.expectedVersion = lockedPlaywrightVersion();
  }
  if (typeof options.expectedVersion !== 'string'
      || !VERSION_PATTERN.test(options.expectedVersion)) {
    throw new InvalidReport('invalid arguments');
  }
  return options;
}

function main(argv) {
  try {
    const options = parseArguments(argv);
    const { shardTotals, totals } = verify(options.reportsDirectory, options);
    for (const [offset, counts] of shardTotals.entries()) {
      console.log(`Frontend browser shard ${offset + 1}/${options.shards}: `
        + `total=${counts.total} executed=${counts.executed} passed=${counts.passed} `
        + `skipped=${counts.skipped} flaky=${counts.flaky} status=passed`);
    }
    console.log(`Frontend browser tests: shards=${options.shards} total=${totals.total} `
      + `executed=${totals.executed} passed=${totals.passed} skipped=${totals.skipped} `
      + `flaky=${totals.flaky} status=passed`);
    return 0;
  } catch (error) {
    const reason = error instanceof InvalidReport && error.message
      ? ` (${error.message})` : '';
    console.error(`Frontend browser tests: status=invalid${reason}`);
    return 1;
  }
}

const entryPath = process.argv[1] ? path.resolve(process.argv[1]) : '';
const modulePath = fileURLToPath(import.meta.url);
if (entryPath === modulePath) {
  process.exitCode = main(process.argv.slice(2));
}
