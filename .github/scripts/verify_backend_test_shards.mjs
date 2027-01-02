#!/usr/bin/env node
// Verify that backend test shards cover every discovered test case exactly once
// and that every shard passed with coverage matching the expected total.
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import process from 'node:process';
import { fileURLToPath } from 'node:url';

const NS = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010';
export const PROJECTS = ['Lexarbor.Domain.Tests', 'Lexarbor.Service.Tests'];
const USAGE = 'usage: verify_backend_test_shards.mjs <results-dir> --shards <count> '
  + '--expected-total <n>';
const UID_PATTERN = /^[0-9a-f]{64}$/;
const DIGEST_PATTERN = /^[0-9a-f]{64}$/;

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

function isPlainObject(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function requireKeys(object, keys) {
  if (!isPlainObject(object)
      || Object.keys(object).sort().join() !== [...keys].sort().join()) {
    throw new InvalidReport();
  }
}

function deriveMethod(displayName, project) {
  if (typeof displayName !== 'string' || displayName.length === 0) {
    throw new InvalidReport();
  }
  const beforeArguments = displayName.split('(', 1)[0];
  const prefix = `${project}.`;
  const separator = beforeArguments.lastIndexOf('.');
  if (!beforeArguments.startsWith(prefix) || separator < prefix.length
      || separator === beforeArguments.length - 1) {
    throw new InvalidReport();
  }
  return beforeArguments;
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

function normalizeDiscovery(raw) {
  requireKeys(raw, PROJECTS);
  const byProject = new Map();
  let total = 0;
  for (const project of PROJECTS) {
    const entry = raw[project];
    if (!isPlainObject(entry)) {
      throw new InvalidReport();
    }
    const testCount = parseInteger(entry.test_count);
    if (testCount < 1 || typeof entry.sha256 !== 'string'
        || !DIGEST_PATTERN.test(entry.sha256) || !isPlainObject(entry.methods)) {
      throw new InvalidReport();
    }
    const methodEntries = Object.entries(entry.methods);
    if (methodEntries.length === 0) {
      throw new InvalidReport();
    }
    const methods = new Map();
    let methodTotal = 0;
    const prefix = `${project}.`;
    for (const [methodName, rawCount] of methodEntries) {
      if (typeof methodName !== 'string' || !methodName.startsWith(prefix)
          || methodName.lastIndexOf('.') < prefix.length
          || methodName.lastIndexOf('.') === methodName.length - 1) {
        throw new InvalidReport();
      }
      const count = parseInteger(rawCount);
      if (count === 0) {
        throw new InvalidReport();
      }
      methods.set(methodName, count);
      methodTotal += count;
    }
    if (methodTotal !== testCount) {
      throw new InvalidReport();
    }
    byProject.set(project, {
      testCount,
      sha256: entry.sha256,
      methods,
    });
    total += testCount;
  }
  return { byProject, total };
}

function discoverySignature(discovery) {
  return JSON.stringify(PROJECTS.map((project) => {
    const entry = discovery.byProject.get(project);
    return [project, entry.testCount, entry.sha256,
      [...entry.methods.entries()].sort(([left], [right]) =>
        (left < right ? -1 : left > right ? 1 : 0))];
  }));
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
  const testNames = new Map();
  let passed = 0;
  for (const result of results) {
    const id = result.attributes.testId;
    const testName = result.attributes.testName;
    if (!id || !definitions.has(id) || seen.has(id)
        || result.attributes.outcome !== 'Passed'
        || typeof testName !== 'string' || testName.length === 0) {
      throw new InvalidReport();
    }
    seen.add(id);
    const methodName = definitions.get(id);
    methodCounts.set(methodName, (methodCounts.get(methodName) ?? 0) + 1);
    testNames.set(testName, (testNames.get(testName) ?? 0) + 1);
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
  return { methodCounts, testNames, totals };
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

  const assignedUids = new Set();
  const assignedTests = new Map(PROJECTS.map((project) => [project, []]));
  const aggregateMethods = new Map(PROJECTS.map((project) => [project, new Map()]));
  const aggregate = { total: 0, executed: 0, passed: 0, failed: 0, notExecuted: 0 };
  const shardTotals = [];
  let expectedDiscovery = null;
  let expectedDiscoverySignature = null;
  for (let index = 1; index <= shardCount; index += 1) {
    const shardDirectory = path.join(root, `shard-${index}`);
    let manifest;
    try {
      manifest = JSON.parse(readText(path.join(shardDirectory, 'manifest.json')));
    } catch {
      throw new InvalidReport(`shard ${index} manifest is missing or unreadable`);
    }
    if (!isPlainObject(manifest) || manifest.shard !== index || manifest.shards !== shardCount) {
      throw new InvalidReport(`shard ${index} manifest names the wrong shard`);
    }
    if (parseInteger(manifest.discovered_total) !== expectedTotal) {
      throw new InvalidReport(`shard ${index} discovery total does not match the expected total`);
    }
    let discovery;
    try {
      discovery = normalizeDiscovery(manifest.discovery);
    } catch {
      throw new InvalidReport(`shard ${index} discovery summary is invalid`);
    }
    if (discovery.total !== expectedTotal) {
      throw new InvalidReport(`shard ${index} discovery total does not match the expected total`);
    }
    const signature = discoverySignature(discovery);
    if (expectedDiscovery === null) {
      expectedDiscovery = discovery;
      expectedDiscoverySignature = signature;
    } else if (signature !== expectedDiscoverySignature) {
      throw new InvalidReport(`shard ${index} discovered a different test case set`);
    }
    requireKeys(manifest.projects, PROJECTS);
    let shardTotal = 0;
    for (const project of PROJECTS) {
      const entry = manifest.projects[project];
      if (!isPlainObject(entry) || !Array.isArray(entry.tests)
          || entry.tests.length === 0
          || parseInteger(entry.test_count) !== entry.tests.length
          || typeof entry.weight_ms !== 'number' || !Number.isInteger(entry.weight_ms)
          || entry.weight_ms < 0) {
        throw new InvalidReport(`shard ${index} ${project} manifest test list is inconsistent`);
      }
      const manifestMethodCounts = new Map();
      const manifestTestNames = new Map();
      for (const item of entry.tests) {
        if (!isPlainObject(item) || typeof item.uid !== 'string'
            || !UID_PATTERN.test(item.uid)
            || typeof item.displayName !== 'string') {
          throw new InvalidReport(`shard ${index} ${project} manifest test entry is invalid`);
        }
        if (assignedUids.has(item.uid)) {
          throw new InvalidReport(`shard ${index} ${project} test case is assigned twice`);
        }
        assignedUids.add(item.uid);
        let methodName;
        try {
          methodName = deriveMethod(item.displayName, project);
        } catch {
          throw new InvalidReport(`shard ${index} ${project} test name is invalid`);
        }
        manifestMethodCounts.set(methodName, (manifestMethodCounts.get(methodName) ?? 0) + 1);
        manifestTestNames.set(item.displayName, (manifestTestNames.get(item.displayName) ?? 0) + 1);
        assignedTests.get(project).push({
          uid: item.uid,
          displayName: item.displayName,
          method: methodName,
        });
      }
      if (manifestMethodCounts.size === 0) {
        throw new InvalidReport(`shard ${index} ${project} has no assigned tests`);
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
      const trx = readTrx(path.join(projectDirectory, trxFiles[0]));
      if (!sameCounts(trx.methodCounts, manifestMethodCounts)
          || !sameCounts(trx.testNames, manifestTestNames)) {
        throw new InvalidReport(`shard ${index} ${project} TRX tests do not match the assigned test cases`);
      }
      const projectAggregate = aggregateMethods.get(project);
      for (const [methodName, count] of manifestMethodCounts) {
        projectAggregate.set(methodName, (projectAggregate.get(methodName) ?? 0) + count);
      }
      for (const key of Object.keys(aggregate)) {
        aggregate[key] += trx.totals[key];
      }
      shardTotal += trx.totals.total;
    }
    shardTotals.push(shardTotal);
  }

  if (assignedUids.size !== expectedTotal
      || aggregate.total !== expectedTotal || aggregate.executed !== expectedTotal
      || aggregate.passed !== expectedTotal || aggregate.failed !== 0
      || aggregate.notExecuted !== 0) {
    throw new InvalidReport('aggregate test counts do not match the expected total');
  }
  for (const project of PROJECTS) {
    if (!sameCounts(aggregateMethods.get(project), expectedDiscovery.byProject.get(project).methods)) {
      throw new InvalidReport(`${project} test cases do not match the discovered method totals`);
    }
    const discovered = expectedDiscovery.byProject.get(project);
    const ordered = [...assignedTests.get(project)].sort((left, right) =>
      (left.uid < right.uid ? -1 : left.uid > right.uid ? 1 : 0));
    const hash = createHash('sha256');
    for (const test of ordered) {
      hash.update(`${test.uid}\t${test.displayName}\t${test.method}\n`);
    }
    if (ordered.length !== discovered.testCount
        || hash.digest('hex') !== discovered.sha256) {
      throw new InvalidReport(`${project} assigned test cases do not match the discovered test set`);
    }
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
