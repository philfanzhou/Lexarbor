#!/usr/bin/env node
// Discover test classes and methods from both projects, assign whole classes and
// method-level splits of the heaviest classes to deterministic shards using the
// checked-in duration weights, and run only this shard's entries. Each project
// runs in its own process, so every shard gets its own PostgreSQL container and
// its own database-creation lock without changing any test code.
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const REPOSITORY = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
export const WEIGHTS_FILE = fileURLToPath(new URL('./backend_test_shard_weights.json', import.meta.url));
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

function compareKeys(left, right) {
  return left < right ? -1 : left > right ? 1 : 0;
}

export function loadWeights(file = WEIGHTS_FILE) {
  let parsed;
  try {
    parsed = JSON.parse(fs.readFileSync(file, 'utf8'));
  } catch {
    throw new Error('Shard weights file is missing or invalid.');
  }
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)
      || !parsed.classes || typeof parsed.classes !== 'object' || Array.isArray(parsed.classes)) {
    throw new Error('Shard weights file must contain a classes object.');
  }
  for (const [className, value] of Object.entries(parsed.classes)) {
    if (typeof value === 'number') {
      if (!Number.isInteger(value) || value < 1) {
        throw new Error(`Shard weight for ${className} must be a positive integer.`);
      }
    } else if (value && typeof value === 'object' && !Array.isArray(value)) {
      const entries = Object.entries(value);
      if (entries.length === 0) {
        throw new Error(`Shard method weights for ${className} must not be empty.`);
      }
      for (const [methodName, weight] of entries) {
        if (methodName.length === 0 || !Number.isInteger(weight) || weight < 1) {
          throw new Error(`Shard method weight for ${className} must be a positive integer.`);
        }
      }
    } else {
      throw new Error(`Shard weight for ${className} must be a positive integer or a method map.`);
    }
  }
  return parsed;
}

export function parseDiscoveredTests(output, projectRoot) {
  const prefix = `${projectRoot}.`;
  const classes = new Map();
  let total = 0;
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
    const methodName = beforeArguments.slice(separator + 1);
    if (className.length === 0 || methodName.length === 0) {
      throw new Error('A discovered test name has no fully qualified class prefix.');
    }
    let entry = classes.get(className);
    if (!entry) {
      entry = { count: 0, methods: new Map() };
      classes.set(className, entry);
    }
    entry.count += 1;
    entry.methods.set(methodName, (entry.methods.get(methodName) ?? 0) + 1);
    total += 1;
  }
  if (classes.size === 0) {
    throw new Error(`Test discovery returned no tests for ${projectRoot}.`);
  }
  return { classes, total };
}

export function assignShards(discoveredClasses, shardCount, classWeights = {}) {
  if (!Number.isInteger(shardCount) || shardCount < 1) {
    throw new Error('Shard count must be a positive integer.');
  }
  if (!classWeights || typeof classWeights !== 'object' || Array.isArray(classWeights)) {
    throw new Error('Class weights must be an object.');
  }
  const units = [];
  for (const [className, info] of discoveredClasses) {
    if (!info || typeof info !== 'object' || !Number.isInteger(info.count) || info.count < 1
        || !(info.methods instanceof Map)) {
      throw new Error('Discovered class counts are invalid.');
    }
    const configured = classWeights[className];
    if (configured !== undefined && configured !== null
        && typeof configured === 'object' && !Array.isArray(configured)) {
      for (const [methodName, count] of info.methods) {
        const weight = Object.hasOwn(configured, methodName) ? configured[methodName] : count;
        if (!Number.isInteger(weight) || weight < 1) {
          throw new Error(`Shard weight for ${className}.${methodName} must be a positive integer.`);
        }
        units.push({ key: `${className}.${methodName}`, className, methodName, testCount: count, weight });
      }
    } else {
      const weight = typeof configured === 'number' ? configured : info.count;
      if (!Number.isInteger(weight) || weight < 1) {
        throw new Error(`Shard weight for ${className} must be a positive integer.`);
      }
      units.push({ key: className, className, methodName: null, testCount: info.count, weight });
    }
  }
  const shards = Array.from({ length: shardCount }, () => ({ entries: [], testCount: 0, weight: 0 }));
  const ordered = [...units].sort((left, right) =>
    right.weight - left.weight || compareKeys(left.key, right.key));
  for (const unit of ordered) {
    let target = 0;
    for (let index = 1; index < shardCount; index += 1) {
      if (shards[index].weight < shards[target].weight) {
        target = index;
      }
    }
    const shard = shards[target];
    shard.entries.push({ class: unit.className, method: unit.methodName, test_count: unit.testCount });
    shard.testCount += unit.testCount;
    shard.weight += unit.weight;
  }
  for (const shard of shards) {
    shard.entries.sort((left, right) => compareKeys(left.class, right.class)
      || compareKeys(left.method ?? '', right.method ?? ''));
  }
  return shards;
}

export function buildFilterExpression(entries) {
  if (!Array.isArray(entries) || entries.length === 0) {
    throw new Error('A shard must have at least one filter entry.');
  }
  return entries.map((entry) => {
    if (!entry || typeof entry.class !== 'string' || entry.class.length === 0) {
      throw new Error('A filter entry needs a class name.');
    }
    if (entry.method === null || entry.method === undefined) {
      return `FullyQualifiedName~${entry.class}.`;
    }
    if (typeof entry.method !== 'string' || entry.method.length === 0) {
      throw new Error('A filter method name must be a non-empty string.');
    }
    return `FullyQualifiedName=${entry.class}.${entry.method}`;
  }).join('|');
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

  const weights = loadWeights();
  const discovered = new Map(await Promise.all(PROJECTS.map(async (project) =>
    [project.name, await discoverTests(project, options.configuration)])));
  const assignments = new Map(PROJECTS.map((project) =>
    [project.name, assignShards(discovered.get(project.name).classes, options.shards, weights.classes)]));
  const manifest = {
    shard: options.shard,
    shards: options.shards,
    configuration: options.configuration,
    discovered_total: PROJECTS.reduce((sum, project) => sum + discovered.get(project.name).total, 0),
    projects: Object.fromEntries(PROJECTS.map((project) => {
      const assigned = assignments.get(project.name)[options.shard - 1];
      return [project.name, { entries: assigned.entries, test_count: assigned.testCount }];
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
    console.log(`  ${project.name}: ${info.entries.length} entries, ${info.test_count} tests`);
  }

  const tempDirectory = fs.mkdtempSync(path.join(os.tmpdir(), 'lexarbor-shard-'));
  const running = [];
  try {
    for (const project of PROJECTS) {
      const entries = manifest.projects[project.name].entries;
      if (entries.length === 0) {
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
        '--filter', buildFilterExpression(entries),
      ];
      const logPath = path.join(tempDirectory, `${project.name}.log`);
      const logDescriptor = fs.openSync(logPath, 'w');
      console.log(`Starting ${project.name} with ${entries.length} entries...`);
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
