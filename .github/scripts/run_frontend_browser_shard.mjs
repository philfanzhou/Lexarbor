#!/usr/bin/env node
// Discover every frontend Playwright test, record the shard's assigned test set
// in a manifest for later verification, run the shard with a JSON report, and
// fail when the run leaves no usable report behind.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const REPOSITORY = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const FRONTEND = path.join(REPOSITORY, 'frontend');
export const PLAYWRIGHT_CLI = path.join(FRONTEND, 'node_modules', 'playwright', 'cli.js');
export const TEST_ID_PATTERN = /^[0-9a-f]{20}-[0-9a-f]{20}$/;
const COMMIT_PATTERN = /^[0-9a-f]{40}$/;
const VERSION_PATTERN = /^[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.-]+)?$/;
const USAGE = 'usage: run_frontend_browser_shard.mjs --shard <n> --shards <count> '
  + '--results-directory <dir> --commit <sha>';

export class DiscoveryError extends Error {}

function validateIdentity(test) {
  if (!test || typeof test !== 'object'
      || typeof test.id !== 'string' || !TEST_ID_PATTERN.test(test.id)
      || typeof test.project !== 'string' || test.project.length === 0
      || typeof test.file !== 'string' || test.file.length === 0
      || typeof test.title !== 'string' || test.title.length === 0) {
    throw new DiscoveryError('Playwright discovery returned an invalid test identity.');
  }
  return { id: test.id, project: test.project, file: test.file, title: test.title };
}

export function compareTests(left, right) {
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

export function summarizeDiscovery(tests) {
  if (!Array.isArray(tests) || tests.length === 0) {
    throw new DiscoveryError('Playwright discovery returned no tests.');
  }
  const ordered = tests.map(validateIdentity).sort(compareTests);
  const hash = createHash('sha256');
  const files = new Map();
  for (const test of ordered) {
    hash.update(`${JSON.stringify([test.id, test.project, test.file, test.title])}\n`);
    files.set(test.file, (files.get(test.file) ?? 0) + 1);
  }
  return {
    test_count: ordered.length,
    sha256: hash.digest('hex'),
    files: Object.fromEntries([...files.entries()].sort(([left], [right]) =>
      (left < right ? -1 : left > right ? 1 : 0))),
  };
}

function identityKey(test) {
  return JSON.stringify([test.id, test.project, test.file, test.title]);
}

export function collectDiscoveredTests(report) {
  if (!report || typeof report !== 'object' || Array.isArray(report)
      || !Array.isArray(report.suites) || !Array.isArray(report.errors)) {
    throw new DiscoveryError('Playwright discovery returned an invalid report.');
  }
  if (report.errors.length !== 0) {
    throw new DiscoveryError('Playwright discovery reported errors.');
  }
  const tests = [];
  const seenIds = new Map();
  function walk(suite) {
    if (!suite || typeof suite !== 'object' || Array.isArray(suite)) {
      throw new DiscoveryError('Playwright discovery returned an invalid suite.');
    }
    if (suite.suites !== undefined && !Array.isArray(suite.suites)) {
      throw new DiscoveryError('Playwright discovery returned an invalid suite.');
    }
    if (suite.specs !== undefined && !Array.isArray(suite.specs)) {
      throw new DiscoveryError('Playwright discovery returned an invalid suite.');
    }
    for (const spec of suite.specs ?? []) {
      if (!spec || typeof spec !== 'object' || !Array.isArray(spec.tests)) {
        throw new DiscoveryError('Playwright discovery returned an invalid test case.');
      }
      for (const test of spec.tests) {
        if (!test || typeof test !== 'object') {
          throw new DiscoveryError('Playwright discovery returned an invalid test case.');
        }
        const identity = validateIdentity({
          id: spec.id,
          project: test.projectName,
          file: spec.file,
          title: spec.title,
        });
        const key = identityKey(identity);
        const existing = seenIds.get(identity.id);
        if (existing !== undefined && existing !== key) {
          throw new DiscoveryError('Playwright discovery returned conflicting identities for one test id.');
        }
        seenIds.set(identity.id, key);
        tests.push(identity);
      }
    }
    for (const child of suite.suites ?? []) {
      walk(child);
    }
  }
  for (const suite of report.suites) {
    walk(suite);
  }
  if (tests.length === 0) {
    throw new DiscoveryError('Playwright discovery returned no tests.');
  }
  return tests;
}

function discover(args, description) {
  const result = spawnSync(
    process.execPath,
    [PLAYWRIGHT_CLI, 'test', '--list', '--reporter=json', ...args],
    {
      cwd: FRONTEND,
      encoding: 'utf8',
      maxBuffer: 64 * 1024 * 1024,
      env: { ...process.env, PLAYWRIGHT_JSON_OUTPUT_FILE: '' },
    },
  );
  if (result.error) {
    throw new DiscoveryError(`Playwright ${description} could not start.`);
  }
  if (result.status !== 0) {
    if (result.stderr) {
      process.stderr.write(result.stderr);
    }
    throw new DiscoveryError(`Playwright ${description} failed with exit code ${result.status}.`);
  }
  let report;
  try {
    report = JSON.parse((result.stdout ?? '').replace(/^\uFEFF/, ''));
  } catch {
    throw new DiscoveryError(`Playwright ${description} returned invalid JSON.`);
  }
  return collectDiscoveredTests(report);
}

function readInstalledPlaywrightVersion() {
  let pkg;
  try {
    pkg = JSON.parse(fs.readFileSync(
      path.join(FRONTEND, 'node_modules', 'playwright', 'package.json'),
      'utf8',
    ));
  } catch {
    throw new DiscoveryError('Playwright is not installed in frontend/node_modules.');
  }
  if (typeof pkg.version !== 'string' || !VERSION_PATTERN.test(pkg.version)) {
    throw new DiscoveryError('The installed Playwright version is unavailable.');
  }
  return pkg.version;
}

function sha256File(file) {
  return createHash('sha256').update(fs.readFileSync(file)).digest('hex');
}

function parseArguments(argv) {
  const options = {
    shard: null,
    shards: null,
    resultsDirectory: null,
    commit: null,
  };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    const value = argv[index + 1];
    if (argument === '--shard' && value !== undefined) {
      options.shard = Number(value);
      index += 1;
    } else if (argument === '--shards' && value !== undefined) {
      options.shards = Number(value);
      index += 1;
    } else if (argument === '--results-directory' && value !== undefined) {
      options.resultsDirectory = value;
      index += 1;
    } else if (argument === '--commit' && value !== undefined) {
      options.commit = value;
      index += 1;
    } else {
      throw new Error(USAGE);
    }
  }
  if (!Number.isInteger(options.shard) || !Number.isInteger(options.shards)
      || options.shards < 1 || options.shard < 1 || options.shard > options.shards
      || typeof options.resultsDirectory !== 'string' || options.resultsDirectory.length === 0
      || typeof options.commit !== 'string' || !COMMIT_PATTERN.test(options.commit)) {
    throw new Error(USAGE);
  }
  return options;
}

function main(argv) {
  const options = parseArguments(argv);
  const resultsRoot = path.resolve(options.resultsDirectory);
  const shardDirectory = path.join(resultsRoot, `shard-${options.shard}`);
  if (fs.existsSync(shardDirectory)) {
    throw new Error(`Refusing to reuse existing shard directory ${shardDirectory}.`);
  }
  fs.mkdirSync(shardDirectory, { recursive: true });

  const fullTests = discover([], 'discovery');
  const shardTests = discover(
    [`--shard=${options.shard}/${options.shards}`],
    'shard discovery',
  );
  if (shardTests.length === 0) {
    throw new DiscoveryError(`Shard ${options.shard}/${options.shards} has no assigned tests.`);
  }
  const fullCounts = new Map();
  for (const test of fullTests) {
    const key = identityKey(test);
    fullCounts.set(key, (fullCounts.get(key) ?? 0) + 1);
  }
  const shardCounts = new Map();
  for (const test of shardTests) {
    const key = identityKey(test);
    shardCounts.set(key, (shardCounts.get(key) ?? 0) + 1);
  }
  for (const [key, count] of shardCounts) {
    if ((fullCounts.get(key) ?? 0) < count) {
      throw new DiscoveryError('The shard discovery is not a subset of the full discovery.');
    }
  }

  const manifest = {
    shard: options.shard,
    shards: options.shards,
    commit: options.commit,
    playwright_version: readInstalledPlaywrightVersion(),
    discovered_total: fullTests.length,
    discovery: summarizeDiscovery(fullTests),
    tests: shardTests,
    test_count: shardTests.length,
  };
  fs.writeFileSync(
    path.join(shardDirectory, 'manifest.json'),
    `${JSON.stringify(manifest, null, 2)}\n`,
    'utf8',
  );
  console.log(`Frontend browser shard ${options.shard}/${options.shards} plan `
    + `(discovered ${manifest.discovered_total} tests): `
    + `${shardTests.length} assigned tests.`);

  const reportPath = path.join(shardDirectory, 'report.json');
  const run = spawnSync(
    process.execPath,
    [PLAYWRIGHT_CLI, 'test', `--shard=${options.shard}/${options.shards}`],
    {
      cwd: FRONTEND,
      stdio: 'inherit',
      env: { ...process.env, PLAYWRIGHT_JSON_OUTPUT_FILE: reportPath },
    },
  );
  let reportExists = false;
  try {
    const stat = fs.statSync(reportPath);
    reportExists = stat.isFile() && stat.size > 0;
  } catch {
    reportExists = false;
  }
  if (reportExists) {
    manifest.report_sha256 = sha256File(reportPath);
    fs.writeFileSync(
      path.join(shardDirectory, 'manifest.json'),
      `${JSON.stringify(manifest, null, 2)}\n`,
      'utf8',
    );
  }
  if (run.error) {
    console.error(`Frontend browser shard ${options.shard}/${options.shards} could not start Playwright.`);
    return 1;
  }
  if (run.status !== 0) {
    console.error(`Frontend browser shard ${options.shard}/${options.shards} failed with exit code ${run.status}.`);
    return run.status ?? 1;
  }
  if (!reportExists) {
    console.error(`Frontend browser shard ${options.shard}/${options.shards} did not produce a JSON report.`);
    return 1;
  }
  console.log(`Frontend browser shard ${options.shard}/${options.shards} completed.`);
  return 0;
}

const entryPath = process.argv[1] ? path.resolve(process.argv[1]) : '';
const modulePath = fileURLToPath(import.meta.url);
if (entryPath === modulePath) {
  try {
    process.exitCode = main(process.argv.slice(2));
  } catch (error) {
    console.error(`run_frontend_browser_shard: ${error.message}`);
    process.exitCode = 1;
  }
}
