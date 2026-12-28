#!/usr/bin/env node
// Verify that backend test shards cover every discovered test method exactly once
// and that every shard passed with coverage matching the expected total.
import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const NS = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010';
export const PROJECTS = ['Lexarbor.Domain.Tests', 'Lexarbor.Service.Tests'];
const USAGE = 'usage: verify_backend_test_shards.mjs <results-dir> --shards <count> '
  + '--expected-total <n>';

export class InvalidReport extends Error {}

function decodeXml(value) {
  return value
    .replace(/&#x([0-9a-fA-F]+);/g, (_, hex) => String.fromCodePoint(Number.parseInt(hex, 16)))
    .replace(/&#([0-9]+);/g, (_, decimal) => String.fromCodePoint(Number.parseInt(decimal, 10)))
    .replace(/&quot;/g, '"')
    .replace(/&apos;/g, "'")
    .replace(/&lt;/g, '<')
    .replace(/&gt;/g, '>')
    .replace(/&amp;/g, '&');
}

function parseAttributes(text) {
  const attributes = {};
  const pattern = /([A-Za-z_][\w.:-]*)\s*=\s*"([^"]*)"/g;
  let match;
  while ((match = pattern.exec(text)) !== null) {
    if (Object.hasOwn(attributes, match[1])) {
      throw new InvalidReport();
    }
    attributes[match[1]] = decodeXml(match[2]);
  }
  return attributes;
}

function findElements(xml, tagName) {
  const elements = [];
  const pattern = new RegExp(`<${tagName}\\b`, 'g');
  let match;
  while ((match = pattern.exec(xml)) !== null) {
    let cursor = match.index + match[0].length;
    let quote = null;
    let tagEnd = -1;
    for (; cursor < xml.length; cursor += 1) {
      const character = xml[cursor];
      if (quote !== null) {
        if (character === quote) {
          quote = null;
        }
      } else if (character === '"' || character === "'") {
        quote = character;
      } else if (character === '>') {
        tagEnd = cursor;
        break;
      }
    }
    if (tagEnd < 0) {
      throw new InvalidReport();
    }
    let attributeText = xml.slice(match.index + match[0].length, tagEnd);
    const selfClosing = attributeText.trimEnd().endsWith('/');
    if (selfClosing) {
      attributeText = attributeText.trimEnd().slice(0, -1);
    }
    const attributes = parseAttributes(attributeText);
    if (selfClosing) {
      elements.push({ attributes, content: null });
      pattern.lastIndex = tagEnd + 1;
    } else {
      const closing = `</${tagName}>`;
      const closingIndex = xml.indexOf(closing, tagEnd + 1);
      if (closingIndex < 0) {
        throw new InvalidReport();
      }
      elements.push({ attributes, content: xml.slice(tagEnd + 1, closingIndex) });
      pattern.lastIndex = closingIndex + closing.length;
    }
  }
  return elements;
}

function readText(file) {
  try {
    return fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '');
  } catch {
    throw new InvalidReport();
  }
}

function parseInteger(value) {
  if (typeof value === 'number') {
    if (!Number.isInteger(value) || value < 0) {
      throw new InvalidReport();
    }
    return value;
  }
  if (typeof value !== 'string' || !/^[0-9]+$/.test(value)) {
    throw new InvalidReport();
  }
  return Number.parseInt(value, 10);
}

export function readTrx(file) {
  const xml = readText(file);
  if (!/^\s*(<\?xml[^>]*\?>\s*)?<TestRun\b/.test(xml) || !xml.trimEnd().endsWith('</TestRun>')) {
    throw new InvalidReport();
  }
  const roots = findElements(xml, 'TestRun');
  if (roots.length !== 1 || roots[0].attributes.xmlns !== NS) {
    throw new InvalidReport();
  }
  const definitions = new Map();
  for (const unit of findElements(xml, 'UnitTest')) {
    const id = unit.attributes.id;
    const methods = findElements(unit.content ?? '', 'TestMethod');
    if (!id || definitions.has(id) || methods.length === 0
        || !methods[0].attributes.className || !methods[0].attributes.name) {
      throw new InvalidReport();
    }
    definitions.set(id, `${methods[0].attributes.className}.${methods[0].attributes.name}`);
  }
  const results = findElements(xml, 'UnitTestResult');
  if (results.length === 0 || definitions.size !== results.length) {
    throw new InvalidReport();
  }
  const seen = new Set();
  const methodCounts = new Map();
  let passed = 0;
  for (const result of results) {
    const id = result.attributes.testId;
    if (!id || !definitions.has(id) || seen.has(id)
        || result.attributes.outcome !== 'Passed') {
      throw new InvalidReport();
    }
    seen.add(id);
    const methodName = definitions.get(id);
    methodCounts.set(methodName, (methodCounts.get(methodName) ?? 0) + 1);
    passed += 1;
  }
  const summaries = findElements(xml, 'ResultSummary');
  if (summaries.length !== 1
      || !['Completed', 'Passed'].includes(summaries[0].attributes.outcome)) {
    throw new InvalidReport();
  }
  const counters = findElements(summaries[0].content ?? '', 'Counters');
  if (counters.length !== 1) {
    throw new InvalidReport();
  }
  const totals = {};
  for (const key of ['total', 'executed', 'passed', 'failed', 'notExecuted']) {
    totals[key] = parseInteger(counters[0].attributes[key]);
  }
  if (totals.total !== results.length || totals.executed !== passed
      || totals.passed !== passed || totals.failed !== 0 || totals.notExecuted !== 0) {
    throw new InvalidReport();
  }
  return { methodCounts, totals };
}

export function verifyCoverage(file) {
  const xml = readText(file);
  if (!/^\s*(<\?xml[^>]*\?>\s*)?<coverage\b/.test(xml)
      || !xml.trimEnd().endsWith('</coverage>')) {
    throw new InvalidReport();
  }
  const roots = findElements(xml, 'coverage');
  if (roots.length !== 1) {
    throw new InvalidReport();
  }
  const linesValid = parseInteger(roots[0].attributes['lines-valid']);
  const lineRate = Number(roots[0].attributes['line-rate']);
  if (linesValid <= 0 || !Number.isFinite(lineRate) || lineRate < 0 || lineRate > 1) {
    throw new InvalidReport();
  }
}

export function verify(resultsDirectory, shardCount, expectedTotal) {
  if (!Number.isInteger(shardCount) || shardCount < 1
      || !Number.isInteger(expectedTotal) || expectedTotal < 1) {
    throw new InvalidReport('invalid arguments');
  }
  const root = path.resolve(resultsDirectory);
  let entries;
  try {
    entries = fs.readdirSync(root, { withFileTypes: true });
  } catch {
    throw new InvalidReport('results directory is missing');
  }
  const shardEntries = entries
    .filter((entry) => entry.isDirectory() && entry.name.startsWith('shard-'))
    .map((entry) => entry.name);
  const expectedEntries = Array.from({ length: shardCount }, (_, index) => `shard-${index + 1}`);
  const shardSet = new Set(shardEntries);
  if (shardEntries.length !== expectedEntries.length
      || shardSet.size !== expectedEntries.length
      || expectedEntries.some((name) => !shardSet.has(name))) {
    throw new InvalidReport('shard directories do not match the expected shard count');
  }

  const assigned = new Map(PROJECTS.map((project) => [project, new Map()]));
  const aggregate = { total: 0, executed: 0, passed: 0, failed: 0, notExecuted: 0 };
  const shardTotals = [];
  for (let index = 1; index <= shardCount; index += 1) {
    const shardDirectory = path.join(root, `shard-${index}`);
    let manifest;
    try {
      manifest = JSON.parse(readText(path.join(shardDirectory, 'manifest.json')));
    } catch {
      throw new InvalidReport(`shard ${index} manifest is missing or unreadable`);
    }
    if (manifest.shard !== index || manifest.shards !== shardCount) {
      throw new InvalidReport(`shard ${index} manifest names the wrong shard`);
    }
    if (parseInteger(manifest.discovered_total) !== expectedTotal) {
      throw new InvalidReport(`shard ${index} discovery total does not match the expected total`);
    }
    const projects = manifest.projects;
    if (!projects || typeof projects !== 'object' || Array.isArray(projects)
        || Object.keys(projects).sort().join() !== [...PROJECTS].sort().join()) {
      throw new InvalidReport(`shard ${index} manifest names the wrong projects`);
    }
    let shardTotal = 0;
    for (const project of PROJECTS) {
      const entry = projects[project];
      const methods = entry && typeof entry === 'object' && !Array.isArray(entry)
        && entry.methods && typeof entry.methods === 'object' && !Array.isArray(entry.methods)
        ? entry.methods : null;
      if (!methods || Object.keys(methods).length === 0) {
        throw new InvalidReport(`shard ${index} ${project} has no assigned methods`);
      }
      const normalized = new Map();
      let manifestTotal = 0;
      for (const [methodName, rawCount] of Object.entries(methods)) {
        const count = parseInteger(rawCount);
        if (count === 0 || assigned.get(project).has(methodName)) {
          throw new InvalidReport(`shard ${index} ${project} method is empty or assigned twice`);
        }
        assigned.get(project).set(methodName, count);
        normalized.set(methodName, count);
        manifestTotal += count;
      }
      if (manifestTotal === 0 || manifestTotal !== parseInteger(entry.test_count)) {
        throw new InvalidReport(`shard ${index} ${project} manifest test count is inconsistent`);
      }
      const projectDirectory = path.join(shardDirectory, project);
      let files;
      try {
        files = fs.readdirSync(projectDirectory);
      } catch {
        throw new InvalidReport(`shard ${index} ${project} results are missing`);
      }
      const trxFiles = files.filter((name) => name.endsWith('.trx')).sort();
      if (trxFiles.length !== 1) {
        throw new InvalidReport(`shard ${index} ${project} must produce one TRX file`);
      }
      const coverageFiles = files.filter((name) => name.endsWith('.cobertura.xml')).sort();
      if (coverageFiles.length === 0) {
        throw new InvalidReport(`shard ${index} ${project} has no coverage file`);
      }
      for (const coverageFile of coverageFiles) {
        verifyCoverage(path.join(projectDirectory, coverageFile));
      }
      const { methodCounts, totals } = readTrx(path.join(projectDirectory, trxFiles[0]));
      if (methodCounts.size !== normalized.size) {
        throw new InvalidReport(`shard ${index} ${project} TRX tests do not match the assigned methods`);
      }
      for (const [methodName, count] of normalized) {
        if (methodCounts.get(methodName) !== count) {
          throw new InvalidReport(`shard ${index} ${project} TRX tests do not match the assigned methods`);
        }
      }
      for (const key of Object.keys(aggregate)) {
        aggregate[key] += totals[key];
      }
      shardTotal += totals.total;
    }
    shardTotals.push(shardTotal);
  }

  if (aggregate.total !== expectedTotal || aggregate.executed !== expectedTotal
      || aggregate.passed !== expectedTotal || aggregate.failed !== 0
      || aggregate.notExecuted !== 0) {
    throw new InvalidReport('aggregate test counts do not match the expected total');
  }
  return { shardTotals, totals: aggregate };
}

function parseArguments(argv) {
  const options = { resultsDirectory: null, shards: null, expectedTotal: null };
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    const value = argv[index + 1];
    if (argument === '--shards' && value !== undefined) {
      options.shards = Number(value);
      index += 1;
    } else if (argument === '--expected-total' && value !== undefined) {
      options.expectedTotal = Number(value);
      index += 1;
    } else if (!argument.startsWith('--') && options.resultsDirectory === null) {
      options.resultsDirectory = argument;
    } else {
      throw new InvalidReport('invalid arguments');
    }
  }
  if (options.resultsDirectory === null || !Number.isInteger(options.shards)
      || options.shards < 1 || !Number.isInteger(options.expectedTotal)
      || options.expectedTotal < 1) {
    throw new InvalidReport('invalid arguments');
  }
  return options;
}

function main(argv) {
  try {
    const options = parseArguments(argv);
    const { shardTotals, totals } = verify(
      options.resultsDirectory, options.shards, options.expectedTotal,
    );
    for (const [offset, count] of shardTotals.entries()) {
      console.log(`Backend shard ${offset + 1}/${options.shards}: total=${count} `
        + `executed=${count} passed=${count} skipped=0 status=passed`);
    }
    console.log(`Backend test shards: shards=${options.shards} total=${totals.total} `
      + `executed=${totals.executed} passed=${totals.passed} skipped=${totals.notExecuted} `
      + 'status=passed');
    return 0;
  } catch (error) {
    const reason = error instanceof InvalidReport && error.message
      ? ` (${error.message})` : '';
    console.error(`Backend test shards: status=invalid${reason}`);
    return 1;
  }
}

const entryPath = process.argv[1] ? path.resolve(process.argv[1]) : '';
const modulePath = fileURLToPath(import.meta.url);
if (entryPath === modulePath) {
  process.exitCode = main(process.argv.slice(2));
}
