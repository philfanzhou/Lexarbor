#!/usr/bin/env node
// Discover individual test cases (xUnit UIDs) from both projects, assign each
// test case to a deterministic shard balanced by measured case duration, and
// run only this shard's test cases. Each project runs in its own process, so
// every shard gets its own PostgreSQL container and its own database-creation
// lock without changing any test code.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const REPOSITORY = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
export const PROJECTS = [
  {
    name: 'Lexarbor.Domain.Tests',
    csproj: path.join('tests', 'Lexarbor.Domain.Tests', 'Lexarbor.Domain.Tests.csproj'),
  },
  {
    name: 'Lexarbor.Service.Tests',
    csproj: path.join('tests', 'Lexarbor.Service.Tests', 'Lexarbor.Service.Tests.csproj'),
  },
];
const USAGE = 'usage: run_backend_test_shard.mjs --shard <n> --shards <count> '
  + '--results-directory <dir> [--configuration Release]';

export const DEFAULT_WEIGHT_PER_TEST_MS = 1200;
export const DEFAULT_ASSIGNMENT_FLOOR_MS = 250;
export const TEST_UID_PATTERN = /^[0-9a-f]{64}$/;
const WEIGHT_KEY_PREFIXES = PROJECTS.map((project) => `${project.name}.`);
const SHARD_WEIGHTS_PATH = path.join(
  path.dirname(fileURLToPath(import.meta.url)),
  'backend-test-shard-weights.json',
);

export function loadShardWeights(file) {
  let raw;
  try {
    raw = fs.readFileSync(file, 'utf8');
  } catch {
    throw new Error('Shard weights are missing or unreadable.');
  }
  let parsed;
  try {
    parsed = JSON.parse(raw);
  } catch {
    throw new Error('Shard weights are not valid JSON.');
  }
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw new Error('Shard weights must map test case display names to milliseconds.');
  }
  const weights = new Map();
  for (const [displayName, value] of Object.entries(parsed)) {
    if (typeof displayName !== 'string' || displayName.length === 0
        || !WEIGHT_KEY_PREFIXES.some((prefix) => displayName.startsWith(prefix))
        || displayName.indexOf('.', WEIGHT_KEY_PREFIXES
          .find((prefix) => displayName.startsWith(prefix)).length) < 0) {
      throw new Error('Each shard weight key must be a fully qualified backend test display name.');
    }
    if (typeof value !== 'number' || !Number.isFinite(value) || value <= 0) {
      throw new Error('Each shard weight must be a positive number of milliseconds.');
    }
    weights.set(displayName, value);
  }
  if (weights.size === 0) {
    throw new Error('Shard weights are empty.');
  }
  return weights;
}

export function parseDiscoveredTests(output, projectRoot) {
  const text = String(output).replace(/^\uFEFF/, '');
  const start = text.indexOf('{');
  const end = text.lastIndexOf('}');
  if (start < 0 || end < start) {
    throw new Error(`Test discovery returned no JSON for ${projectRoot}.`);
  }
  let parsed;
  try {
    parsed = JSON.parse(text.slice(start, end + 1));
  } catch {
    throw new Error(`Test discovery returned invalid JSON for ${projectRoot}.`);
  }
  if (!parsed || !Array.isArray(parsed.tests) || parsed.tests.length === 0) {
    throw new Error(`Test discovery returned no tests for ${projectRoot}.`);
  }
  const prefix = `${projectRoot}.`;
  const tests = [];
  const seenUids = new Set();
  for (const test of parsed.tests) {
    if (!test || typeof test.uid !== 'string' || !TEST_UID_PATTERN.test(test.uid)
        || typeof test.displayName !== 'string' || test.displayName.length === 0) {
      throw new Error(`Test discovery returned a malformed test case for ${projectRoot}.`);
    }
    if (seenUids.has(test.uid)) {
      throw new Error(`Test discovery returned a duplicate test case UID for ${projectRoot}.`);
    }
    seenUids.add(test.uid);
    const beforeArguments = test.displayName.split('(', 1)[0];
    const separator = beforeArguments.lastIndexOf('.');
    if (!beforeArguments.startsWith(prefix) || separator < prefix.length
        || separator === beforeArguments.length - 1) {
      throw new Error('A discovered test name has no fully qualified method name.');
    }
    tests.push({
      project: projectRoot,
      uid: test.uid,
      displayName: test.displayName,
      method: beforeArguments,
    });
  }
  return tests;
}

export function summarizeDiscovery(tests) {
  const methods = new Map();
  const ordered = [...tests].sort((left, right) =>
    (left.uid < right.uid ? -1 : left.uid > right.uid ? 1 : 0));
  const hash = createHash('sha256');
  for (const test of ordered) {
    hash.update(`${test.uid}\t${test.displayName}\t${test.method}\n`);
    methods.set(test.method, (methods.get(test.method) ?? 0) + 1);
  }
  return {
    test_count: tests.length,
    sha256: hash.digest('hex'),
    methods: Object.fromEntries([...methods.entries()].sort(([left], [right]) =>
      (left < right ? -1 : left > right ? 1 : 0))),
  };
}

export function assignShards(tests, shardCount, weights = new Map(),
  weightFloorMs = DEFAULT_ASSIGNMENT_FLOOR_MS) {
  if (!Number.isInteger(shardCount) || shardCount < 1) {
    throw new Error('Shard count must be a positive integer.');
  }
  if (!Array.isArray(tests) || tests.length === 0) {
    throw new Error('At least one test case is required.');
  }
  if (typeof weightFloorMs !== 'number' || !Number.isFinite(weightFloorMs)
      || weightFloorMs < 0) {
    throw new Error('Weight floor must be a non-negative number of milliseconds.');
  }
  const seenUids = new Set();
  const entries = tests.map((test) => {
    if (!test || typeof test.project !== 'string' || test.project.length === 0
        || typeof test.uid !== 'string' || !TEST_UID_PATTERN.test(test.uid)
        || typeof test.displayName !== 'string' || test.displayName.length === 0
        || typeof test.method !== 'string' || test.method.length === 0) {
      throw new Error('Every test case must have a project, UID, display name, and method.');
    }
    if (seenUids.has(test.uid)) {
      throw new Error('Test cases must have unique UIDs.');
    }
    seenUids.add(test.uid);
    const weight = weights.has(test.displayName)
      ? weights.get(test.displayName) : DEFAULT_WEIGHT_PER_TEST_MS;
    if (typeof weight !== 'number' || !Number.isFinite(weight) || weight <= 0) {
      throw new Error('Each test case weight must be a positive number of milliseconds.');
    }
    return { test, effectiveWeight: Math.max(weight, weightFloorMs) };
  });
  entries.sort((left, right) =>
    right.effectiveWeight - left.effectiveWeight
    || (left.test.method < right.test.method ? -1 : left.test.method > right.test.method ? 1 : 0)
    || (left.test.displayName < right.test.displayName ? -1
      : left.test.displayName > right.test.displayName ? 1 : 0)
    || (left.test.uid < right.test.uid ? -1 : left.test.uid > right.test.uid ? 1 : 0));

  const shards = Array.from({ length: shardCount }, () => ({
    tests: [],
    testCount: 0,
    weightMs: 0,
  }));
  for (const { test, effectiveWeight } of entries) {
    let target = 0;
    for (let index = 1; index < shardCount; index += 1) {
      if (shards[index].weightMs < shards[target].weightMs
          || (shards[index].weightMs === shards[target].weightMs
            && shards[index].testCount < shards[target].testCount)) {
        target = index;
      }
    }
    shards[target].tests.push({
      project: test.project,
      uid: test.uid,
      displayName: test.displayName,
      method: test.method,
    });
    shards[target].testCount += 1;
    shards[target].weightMs += effectiveWeight;
  }
  for (const shard of shards) {
    shard.tests.sort((left, right) =>
      (left.method < right.method ? -1 : left.method > right.method ? 1 : 0)
      || (left.displayName < right.displayName ? -1
        : left.displayName > right.displayName ? 1 : 0)
      || (left.uid < right.uid ? -1 : left.uid > right.uid ? 1 : 0));
    shard.weightMs = Math.round(shard.weightMs);
  }
  return shards;
}

function resolveProjectDll(project, configuration) {
  const projectDirectory = path.join(REPOSITORY, path.dirname(project.csproj));
  const configurationDirectory = path.join(projectDirectory, 'bin', configuration);
  let entries;
  try {
    entries = fs.readdirSync(configurationDirectory, { withFileTypes: true });
  } catch {
    throw new Error(`Could not find build output for ${project.name}.`);
  }
  const matches = entries
    .filter((entry) => entry.isDirectory())
    .map((entry) => path.join(configurationDirectory, entry.name, `${project.name}.dll`))
    .filter((file) => fs.existsSync(file));
  if (matches.length !== 1) {
    throw new Error(`Could not locate the built test assembly for ${project.name}.`);
  }
  return matches[0];
}

function discoverTests(project, configuration) {
  return new Promise((resolve, reject) => {
    let dll;
    try {
      dll = resolveProjectDll(project, configuration);
    } catch (error) {
      reject(error);
      return;
    }
    const child = spawn('dotnet', [dll, '--list-tests', 'json', '--no-ansi'], {
      cwd: REPOSITORY,
      env: { ...process.env, DOTNET_CLI_UI_LANGUAGE: 'en-US' },
    });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', (chunk) => { stdout += chunk; });
    child.stderr.on('data', (chunk) => { stderr += chunk; });
    child.on('error', () => reject(new Error(`Could not start test discovery for ${project.name}.`)));
    child.on('close', (code) => {
      if (code !== 0) {
        if (stdout) process.stderr.write(stdout);
        if (stderr) process.stderr.write(stderr);
        reject(new Error(`Test discovery failed for ${project.name} with exit code ${code}.`));
        return;
      }
      try {
        resolve(parseDiscoveredTests(stdout, project.name));
      } catch (error) {
        reject(error);
      }
    });
  });
}

function parseArguments(argv) {
  const options = { shard: null, shards: 4, configuration: 'Release', resultsDirectory: 'TestResults' };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    const value = argv[index + 1];
    if (argument === '--shard' && value !== undefined) {
      options.shard = Number(value);
      index += 1;
    } else if (argument === '--shards' && value !== undefined) {
      options.shards = Number(value);
      index += 1;
    } else if (argument === '--configuration' && value !== undefined) {
      options.configuration = value;
      index += 1;
    } else if (argument === '--results-directory' && value !== undefined) {
      options.resultsDirectory = value;
      index += 1;
    } else {
      throw new Error(USAGE);
    }
  }
  if (!Number.isInteger(options.shard) || !Number.isInteger(options.shards)
      || options.shards < 1 || options.shard < 1 || options.shard > options.shards) {
    throw new Error(USAGE);
  }
  return options;
}

function waitForProcess(child) {
  return new Promise((resolve) => {
    child.on('error', () => resolve(1));
    child.on('close', (code) => resolve(code ?? 1));
  });
}

async function main(argv) {
  const options = parseArguments(argv);
  const resultsRoot = path.resolve(options.resultsDirectory);
  const shardDirectory = path.join(resultsRoot, `shard-${options.shard}`);
  if (fs.existsSync(shardDirectory)) {
    throw new Error(`Refusing to reuse existing shard directory ${shardDirectory}.`);
  }
  fs.mkdirSync(shardDirectory, { recursive: true });

  const discovered = new Map(await Promise.all(PROJECTS.map(async (project) =>
    [project.name, await discoverTests(project, options.configuration)])));
  const weights = loadShardWeights(SHARD_WEIGHTS_PATH);
  const assignments = new Map(PROJECTS.map((project) =>
    [project.name, assignShards(discovered.get(project.name), options.shards, weights)]));
  const manifest = {
    shard: options.shard,
    shards: options.shards,
    configuration: options.configuration,
    discovered_total: PROJECTS.reduce((sum, project) =>
      sum + discovered.get(project.name).length, 0),
    discovery: Object.fromEntries(PROJECTS.map((project) =>
      [project.name, summarizeDiscovery(discovered.get(project.name))])),
    projects: Object.fromEntries(PROJECTS.map((project) => {
      const assigned = assignments.get(project.name)[options.shard - 1];
      return [project.name, {
        tests: assigned.tests.map(({ uid, displayName }) => ({ uid, displayName })),
        test_count: assigned.testCount,
        weight_ms: assigned.weightMs,
      }];
    })),
  };
  fs.writeFileSync(
    path.join(shardDirectory, 'manifest.json'),
    `${JSON.stringify(manifest, null, 2)}\n`,
    'utf8',
  );
  console.log(`Shard ${options.shard}/${options.shards} plan `
    + `(discovered ${manifest.discovered_total} test cases):`);
  for (const project of PROJECTS) {
    const all = discovered.get(project.name);
    const weighted = all.filter((test) => weights.has(test.displayName)).length;
    const info = manifest.projects[project.name];
    console.log(`  ${project.name}: ${info.test_count} test cases, `
      + `${info.weight_ms} ms planned weight (${weighted}/${all.length} cases weighted)`);
  }

  const tempDirectory = fs.mkdtempSync(path.join(os.tmpdir(), 'lexarbor-shard-'));
  const running = [];
  try {
    for (const project of PROJECTS) {
      const tests = manifest.projects[project.name].tests;
      if (tests.length === 0) {
        continue;
      }
      const projectResults = path.join(shardDirectory, project.name);
      fs.mkdirSync(projectResults, { recursive: true });
      const args = [
        'test', project.csproj,
        '--configuration', options.configuration,
        '--no-build', '--no-restore',
        '--results-directory', projectResults,
        '--',
        '--report-xunit-trx',
        '--coverage',
        '--coverage-output-format', 'cobertura',
        ...tests.flatMap((test) => ['--filter-uid', test.uid]),
      ];
      const logPath = path.join(tempDirectory, `${project.name}.log`);
      const logDescriptor = fs.openSync(logPath, 'w');
      console.log(`Starting ${project.name} with ${tests.length} test cases...`);
      const child = spawn('dotnet', args, { cwd: REPOSITORY, stdio: ['ignore', logDescriptor, logDescriptor] });
      fs.closeSync(logDescriptor);
      running.push({ name: project.name, child, logPath });
    }

    const failed = [];
    for (const run of running) {
      const code = await waitForProcess(run.child);
      console.log(`===== ${run.name} (exit code ${code}) =====`);
      process.stdout.write(fs.readFileSync(run.logPath, 'utf8'));
      if (code !== 0) {
        failed.push(run.name);
      }
    }
    if (failed.length > 0) {
      console.error(`Backend test shard ${options.shard} failed: ${failed.join(', ')}`);
      return 1;
    }
    console.log(`Backend test shard ${options.shard}/${options.shards} completed.`);
    return 0;
  } finally {
    for (const run of running) {
      if (run.child.exitCode === null && !run.child.killed) {
        run.child.kill();
      }
    }
    fs.rmSync(tempDirectory, { recursive: true, force: true });
  }
}

const entryPath = process.argv[1] ? path.resolve(process.argv[1]) : '';
const modulePath = process.argv[1] ? fileURLToPath(import.meta.url) : '';
if (entryPath === modulePath) {
  main(process.argv.slice(2)).then((code) => {
    process.exitCode = code;
  }).catch((error) => {
    console.error(`run_backend_test_shard: ${error.message}`);
    process.exitCode = 1;
  });
}
