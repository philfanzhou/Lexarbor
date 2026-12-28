#!/usr/bin/env node
// Discover test classes from both projects, assign whole classes to deterministic
// shards balanced by measured class duration (falling back to a per-test estimate),
// and run only this shard's classes. Each project runs in its own process, so every
// shard gets its own PostgreSQL container and its own database-creation lock without
// changing any test code.
import { spawn } from 'node:child_process';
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
    throw new Error('Shard weights must map test classes to milliseconds.');
  }
  const weights = new Map();
  for (const [className, value] of Object.entries(parsed)) {
    if (!className || typeof value !== 'number' || !Number.isFinite(value) || value <= 0) {
      throw new Error('Each shard weight must be a positive number of milliseconds.');
    }
    weights.set(className, value);
  }
  if (weights.size === 0) {
    throw new Error('Shard weights are empty.');
  }
  return weights;
}

export function parseDiscoveredClasses(output, projectRoot) {
  const prefix = `${projectRoot}.`;
  const counts = new Map();
  for (const rawLine of output.split(/\r?\n/)) {
    const line = rawLine.trim();
    if (!line.startsWith(prefix)) {
      continue;
    }
    const beforeArguments = line.split('(', 1)[0];
    const separator = beforeArguments.lastIndexOf('.');
    if (separator < prefix.length || separator === beforeArguments.length - 1) {
      throw new Error('A discovered test name has no fully qualified class prefix.');
    }
    const className = beforeArguments.slice(0, separator);
    counts.set(className, (counts.get(className) ?? 0) + 1);
  }
  if (counts.size === 0) {
    throw new Error(`Test discovery returned no tests for ${projectRoot}.`);
  }
  return counts;
}

export function assignShards(classCounts, shardCount, weights = new Map()) {
  if (!Number.isInteger(shardCount) || shardCount < 1) {
    throw new Error('Shard count must be a positive integer.');
  }
  const shards = Array.from({ length: shardCount }, () => ({
    classes: {},
    testCount: 0,
    weightMs: 0,
  }));
  const ordered = [...classCounts.entries()].map(([className, count]) => ({
    className,
    count,
    weight: weights.has(className) ? weights.get(className) : count * DEFAULT_WEIGHT_PER_TEST_MS,
  })).sort((left, right) =>
    right.weight - left.weight
    || right.count - left.count
    || (left.className < right.className ? -1 : left.className > right.className ? 1 : 0));
  for (const { className, count, weight } of ordered) {
    let target = 0;
    for (let index = 1; index < shardCount; index += 1) {
      if (shards[index].weightMs < shards[target].weightMs
          || (shards[index].weightMs === shards[target].weightMs
            && shards[index].testCount < shards[target].testCount)) {
        target = index;
      }
    }
    shards[target].classes[className] = count;
    shards[target].testCount += count;
    shards[target].weightMs += weight;
  }
  for (const shard of shards) {
    shard.classes = Object.fromEntries(
      Object.entries(shard.classes).sort((left, right) =>
        (left[0] < right[0] ? -1 : left[0] > right[0] ? 1 : 0)),
    );
  }
  return shards;
}

function discoverTests(project, configuration) {
  return new Promise((resolve, reject) => {
    const child = spawn('dotnet', [
      'test', project.csproj,
      '--configuration', configuration,
      '--no-build', '--no-restore',
      '--list-tests', 'text', '--no-ansi',
    ], {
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
        resolve(parseDiscoveredClasses(stdout, project.name));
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
      sum + [...discovered.get(project.name).values()].reduce((left, right) => left + right, 0), 0),
    projects: Object.fromEntries(PROJECTS.map((project) => {
      const assigned = assignments.get(project.name)[options.shard - 1];
      return [project.name, { classes: assigned.classes, test_count: assigned.testCount }];
    })),
  };
  fs.writeFileSync(
    path.join(shardDirectory, 'manifest.json'),
    `${JSON.stringify(manifest, null, 2)}\n`,
    'utf8',
  );
  console.log(`Shard ${options.shard}/${options.shards} plan `
    + `(discovered ${manifest.discovered_total} tests):`);
  for (const project of PROJECTS) {
    const info = manifest.projects[project.name];
    console.log(`  ${project.name}: ${Object.keys(info.classes).length} classes, ${info.test_count} tests`);
  }

  const tempDirectory = fs.mkdtempSync(path.join(os.tmpdir(), 'lexarbor-shard-'));
  const running = [];
  try {
    for (const project of PROJECTS) {
      const classes = Object.keys(manifest.projects[project.name].classes).sort();
      if (classes.length === 0) {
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
        ...classes.flatMap((className) => ['--filter-class', className]),
      ];
      const logPath = path.join(tempDirectory, `${project.name}.log`);
      const logDescriptor = fs.openSync(logPath, 'w');
      console.log(`Starting ${project.name} with ${classes.length} classes...`);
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
