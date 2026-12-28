// Synthetic acceptance tests for backend test sharding; no build or database required.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  assignShards,
  buildFilterExpression,
  loadWeights,
  parseDiscoveredTests,
} from './run_backend_test_shard.mjs';
import { InvalidReport, verify } from './verify_backend_test_shards.mjs';

const VERIFY = fileURLToPath(new URL('./verify_backend_test_shards.mjs', import.meta.url));
const NS = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010';
const PROJECTS = ['Lexarbor.Domain.Tests', 'Lexarbor.Service.Tests'];
const COVERAGE = '<?xml version="1.0" encoding="utf-8"?>'
  + '<coverage line-rate="0.75" branch-rate="0.5" lines-valid="10" lines-covered="7" '
  + 'branches-valid="4" branches-covered="2"></coverage>';

function escapeXml(value) {
  return value.replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

function buildTrx(cases) {
  const definitions = cases.map(([className, methodName], index) =>
    `<UnitTest name="${escapeXml(`${className}.${methodName}`)}" id="id-${index}">`
    + `<TestMethod className="${escapeXml(className)}" name="${escapeXml(methodName)}" />`
    + '</UnitTest>').join('');
  const results = cases.map(([, , outcome], index) =>
    `<UnitTestResult testId="id-${index}" testName="test-${index}" `
    + `outcome="${escapeXml(outcome)}" duration="00:00:01" />`).join('');
  const passed = cases.filter(([, , outcome]) => outcome === 'Passed').length;
  const failed = cases.filter(([, , outcome]) => outcome === 'Failed').length;
  const skipped = cases.filter(([, , outcome]) => outcome === 'NotExecuted' || outcome === 'Skipped').length;
  const outcome = failed > 0 ? 'Failed' : 'Completed';
  return '<?xml version="1.0" encoding="utf-8"?>'
    + `<TestRun xmlns="${NS}"><Results>${results}</Results>`
    + `<TestDefinitions>${definitions}</TestDefinitions>`
    + `<ResultSummary outcome="${outcome}"><Counters total="${cases.length}" `
    + `executed="${passed}" passed="${passed}" failed="${failed}" `
    + `notExecuted="${skipped}" error="0" timeout="0" warning="0" /></ResultSummary></TestRun>`;
}

function withTemporaryDirectory(callback) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'lexarbor-shards-'));
  try {
    return callback(directory);
  } finally {
    fs.rmSync(directory, { recursive: true, force: true });
  }
}

function writeReport(root, distributions, mutate = null) {
  const discoveredTotal = distributions.reduce((total, distribution) =>
    total + Object.values(distribution).reduce((sum, entries) =>
      sum + entries.reduce((left, entry) => left + entry.test_count, 0), 0), 0);
  for (const [position, distribution] of distributions.entries()) {
    const shardDirectory = path.join(root, `shard-${position + 1}`);
    const projects = {};
    for (const [project, entries] of Object.entries(distribution)) {
      const projectDirectory = path.join(shardDirectory, project);
      fs.mkdirSync(projectDirectory, { recursive: true });
      const cases = [];
      for (const entry of entries) {
        for (let number = 0; number < entry.test_count; number += 1) {
          cases.push([entry.class, entry.method ?? `Whole${number}`, 'Passed']);
        }
      }
      fs.writeFileSync(path.join(projectDirectory, 'results.trx'), buildTrx(cases));
      fs.writeFileSync(path.join(projectDirectory, 'coverage.cobertura.xml'), COVERAGE);
      projects[project] = {
        entries: entries.map((entry) => ({
          class: entry.class,
          method: entry.method ?? null,
          test_count: entry.test_count,
        })),
        test_count: entries.reduce((sum, entry) => sum + entry.test_count, 0),
      };
    }
    fs.writeFileSync(path.join(shardDirectory, 'manifest.json'), JSON.stringify({
      shard: position + 1,
      shards: distributions.length,
      discovered_total: discoveredTotal,
      projects,
    }));
  }
  if (mutate !== null) {
    mutate(root);
  }
}

const validDistributions = () => [
  {
    [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 2 }],
    [PROJECTS[1]]: [
      { class: 'Lexarbor.Service.Tests.Beta', method: null, test_count: 2 },
      { class: 'Lexarbor.Service.Tests.Split', method: 'SplitA', test_count: 2 },
      { class: 'Lexarbor.Service.Tests.Split', method: 'SplitB', test_count: 1 },
    ],
  },
  {
    [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Gamma', method: null, test_count: 1 }],
    [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Delta', method: null, test_count: 2 }],
  },
];

function runVerifier(root, shards, total) {
  return spawnSync(process.execPath, [
    VERIFY, root,
    '--shards', String(shards),
    '--expected-total', String(total),
  ], { encoding: 'utf8' });
}

function discoveredClass(count, methods = { M: count }) {
  return { count, methods: new Map(Object.entries(methods)) };
}

test('shard assignment is deterministic, complete and count-balanced', () => {
  const counts = new Map();
  for (let index = 0; index < 3; index += 1) counts.set(`Ns.Alpha.Test${index}`, discoveredClass(5));
  for (let index = 0; index < 4; index += 1) counts.set(`Ns.Beta.Test${index}`, discoveredClass(3));
  for (let index = 0; index < 3; index += 1) counts.set(`Ns.Gamma.Test${index}`, discoveredClass(2));
  const first = assignShards(counts, 4);
  const second = assignShards(counts, 4);
  assert.deepEqual(first, second);
  const entries = first.flatMap((shard) => shard.entries);
  const assigned = entries.map((entry) => entry.class);
  assert.equal(new Set(assigned).size, assigned.length);
  assert.deepEqual(assigned.sort(), [...counts.keys()].sort());
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0),
    [...counts.values()].reduce((left, right) => left + right.count, 0));
  const totals = first.map((shard) => shard.testCount);
  assert.ok(Math.max(...totals) - Math.min(...totals) <= 5);
  for (const shard of first) {
    assert.equal(shard.testCount,
      shard.entries.reduce((sum, entry) => sum + entry.test_count, 0));
  }
});

test('weighted assignment splits method maps and falls back to test counts', () => {
  const discovered = new Map([
    ['Ns.Split', discoveredClass(3, { Slow: 2, Fast: 1 })],
    ['Ns.Big', discoveredClass(4, { Only: 4 })],
    ['Ns.Small', discoveredClass(2, { A: 1, B: 1 })],
  ]);
  const weights = { 'Ns.Split': { Slow: 100, Fast: 2 }, 'Ns.Big': 60 };
  const first = assignShards(discovered, 2, weights);
  const second = assignShards(discovered, 2, weights);
  assert.deepEqual(first, second);
  const entries = first.flatMap((shard) => shard.entries);
  assert.equal(entries.length, 4);
  assert.equal(entries.find((entry) => entry.class === 'Ns.Big').method, null);
  assert.equal(entries.find((entry) => entry.class === 'Ns.Small').method, null);
  assert.deepEqual(entries.filter((entry) => entry.class === 'Ns.Split')
    .map((entry) => entry.method).sort(), ['Fast', 'Slow']);
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0), 9);
  assert.equal(first[0].weight, 100);
  assert.equal(first[1].weight, 64);
  assert.equal(first[0].entries[0].method, 'Slow');
});

test('filter expression combines whole-class and exact-method entries', () => {
  assert.equal(buildFilterExpression([
    { class: 'Ns.Alpha', method: null, test_count: 1 },
    { class: 'Ns.Split', method: 'Slow', test_count: 2 },
  ]), 'FullyQualifiedName~Ns.Alpha.|FullyQualifiedName=Ns.Split.Slow');
  assert.throws(() => buildFilterExpression([]));
});

test('weights file validation rejects malformed configuration', () => {
  withTemporaryDirectory((directory) => {
    const file = path.join(directory, 'weights.json');
    for (const [label, content] of [
      ['missing classes', '{}'],
      ['zero class weight', '{"classes":{"Ns.A":0}}'],
      ['empty method map', '{"classes":{"Ns.A":{}}}'],
      ['fractional method weight', '{"classes":{"Ns.A":{"M":1.5}}}'],
    ]) {
      fs.writeFileSync(file, content);
      assert.throws(() => loadWeights(file), /weight/i, label);
    }
  });
});

test('repository shard weights split the heaviest classes', () => {
  const weights = loadWeights();
  assert.ok(Object.keys(weights.classes).length >= 100);
  for (const className of [
    'Lexarbor.Service.Tests.AdminHostedLoginTests',
    'Lexarbor.Service.Tests.EnrichmentSettingsTests',
  ]) {
    assert.equal(typeof weights.classes[className], 'object', className);
    assert.ok(Object.keys(weights.classes[className]).length >= 28, className);
  }
});

test('discovery parsing strips theory arguments and counts class and method totals', () => {
  const output = [
    'The following Tests are available in Lexarbor.Domain.Tests.dll:',
    '  Lexarbor.Domain.Tests.Alpha.Plain',
    '  Lexarbor.Domain.Tests.Alpha.Theory(kind: "same")',
    '  Lexarbor.Domain.Tests.Alpha.Theory(kind: "same")',
    '  Lexarbor.Domain.Tests.Beta.Nested.Other(value: 1, text: "a, b")',
    'Discovered 4 tests.',
  ].join('\n');
  const parsed = parseDiscoveredTests(output, 'Lexarbor.Domain.Tests');
  assert.equal(parsed.total, 4);
  assert.deepEqual([...parsed.classes.keys()], [
    'Lexarbor.Domain.Tests.Alpha',
    'Lexarbor.Domain.Tests.Beta.Nested',
  ]);
  const alpha = parsed.classes.get('Lexarbor.Domain.Tests.Alpha');
  assert.equal(alpha.count, 3);
  assert.deepEqual([...alpha.methods.entries()], [['Plain', 1], ['Theory', 2]]);
  const nested = parsed.classes.get('Lexarbor.Domain.Tests.Beta.Nested');
  assert.equal(nested.count, 1);
  assert.deepEqual([...nested.methods.entries()], [['Other', 1]]);
});

test('discovery parsing rejects empty or unqualified input', () => {
  assert.throws(() => parseDiscoveredTests('Discovered 0 tests.', 'Lexarbor.Domain.Tests'));
  assert.throws(() => parseDiscoveredTests(
    '  Lexarbor.Domain.Tests.OnlyMethod', 'Lexarbor.Domain.Tests'));
});

test('complete passing shards verify against the expected total', () => {
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    const result = runVerifier(directory, 2, 10);
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /Backend test shards: shards=2 total=10 executed=10 passed=10 skipped=0 status=passed/);
    const { shardTotals, totals } = verify(directory, 2, 10);
    assert.deepEqual(shardTotals, [7, 3]);
    assert.equal(totals.total, 10);
  });
});

test('wrong totals, missing coverage and missing shard fail', () => {
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    const wrongTotal = runVerifier(directory, 2, 11);
    assert.notEqual(wrongTotal.status, 0);
    assert.match(wrongTotal.stderr, /status=invalid/);
    fs.rmSync(path.join(directory, 'shard-1', PROJECTS[1], 'coverage.cobertura.xml'));
    const missingCoverage = runVerifier(directory, 2, 10);
    assert.notEqual(missingCoverage.status, 0);
    assert.match(missingCoverage.stderr, /status=invalid/);
  });
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    fs.rmSync(path.join(directory, 'shard-2'), { recursive: true, force: true });
    assert.throws(() => verify(directory, 2, 10), InvalidReport);
  });
});

test('duplicate classes across shards fail', () => {
  const duplicate = [
    {
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Beta', method: null, test_count: 1 }],
    },
    {
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Beta', method: null, test_count: 1 }],
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, duplicate);
    assert.throws(() => verify(directory, 2, 4), InvalidReport);
  });
});

test('duplicate methods and mixed whole-class and method assignments fail', () => {
  const duplicateMethods = [
    {
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Split', method: 'SplitA', test_count: 1 }],
    },
    {
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Gamma', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Split', method: 'SplitA', test_count: 1 }],
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, duplicateMethods);
    assert.throws(() => verify(directory, 2, 4), InvalidReport);
  });
  const mixed = [
    {
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Split', method: null, test_count: 1 }],
    },
    {
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Gamma', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Split', method: 'SplitA', test_count: 1 }],
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, mixed);
    assert.throws(() => verify(directory, 2, 4), InvalidReport);
  });
});

test('failed, skipped, extra tests and unexpected methods fail', () => {
  const distributions = [{
    [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
    [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Beta', method: null, test_count: 1 }],
  }];
  const cases = [
    ['failed outcome', buildTrx([['Lexarbor.Service.Tests.Beta', 'Beta.Test0', 'Failed']])],
    ['skipped outcome', buildTrx([['Lexarbor.Service.Tests.Beta', 'Beta.Test0', 'NotExecuted']])],
    ['unassigned test', buildTrx([
      ['Lexarbor.Service.Tests.Beta', 'Beta.Test0', 'Passed'],
      ['Lexarbor.Service.Tests.Extra', 'Extra.Test0', 'Passed'],
    ])],
  ];
  for (const [label, trx] of cases) {
    withTemporaryDirectory((directory) => {
      writeReport(directory, distributions);
      fs.writeFileSync(path.join(directory, 'shard-1', PROJECTS[1], 'results.trx'), trx);
      assert.throws(() => verify(directory, 1, 2), InvalidReport, label);
    });
  }
  const splitDistribution = [{
    [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
    [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Split', method: 'SplitA', test_count: 1 }],
  }];
  withTemporaryDirectory((directory) => {
    writeReport(directory, splitDistribution);
    fs.writeFileSync(
      path.join(directory, 'shard-1', PROJECTS[1], 'results.trx'),
      buildTrx([
        ['Lexarbor.Service.Tests.Split', 'SplitA', 'Passed'],
        ['Lexarbor.Service.Tests.Split', 'SplitB', 'Passed'],
      ]),
    );
    assert.throws(() => verify(directory, 1, 2), InvalidReport, 'unexpected method');
  });
});

test('bad counters, malformed XML and discovery total mismatches fail', () => {
  const distributions = [{
    [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
    [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Beta', method: null, test_count: 1 }],
  }];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    const trxPath = path.join(directory, 'shard-1', PROJECTS[1], 'results.trx');
    const valid = fs.readFileSync(trxPath, 'utf8');
    for (const broken of [
      valid.replace('executed="1"', 'executed="2"'),
      valid.slice(0, valid.indexOf('</ResultSummary>')),
      valid.replace('</TestRun>', '</NotTestRun>'),
    ]) {
      fs.writeFileSync(trxPath, broken);
      assert.throws(() => verify(directory, 1, 2), InvalidReport);
    }
    fs.writeFileSync(trxPath, valid);
    const manifestPath = path.join(directory, 'shard-1', 'manifest.json');
    const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    manifest.discovered_total = 3;
    fs.writeFileSync(manifestPath, JSON.stringify(manifest));
    assert.throws(() => verify(directory, 1, 2), InvalidReport);
  });
});

test('invalid reports never echo raw values or stack traces', () => {
  const canary = 'SYNTHETIC_SECRET_VALUE';
  withTemporaryDirectory((directory) => {
    writeReport(directory, [{
      [PROJECTS[0]]: [{ class: 'Lexarbor.Domain.Tests.Alpha', method: null, test_count: 1 }],
      [PROJECTS[1]]: [{ class: 'Lexarbor.Service.Tests.Beta', method: null, test_count: 1 }],
    }]);
    fs.writeFileSync(
      path.join(directory, 'shard-1', PROJECTS[1], 'results.trx'),
      `<TestRun xmlns="${NS}"><broken ${canary}/></TestRun>`,
    );
    const result = runVerifier(directory, 1, 2);
    assert.notEqual(result.status, 0);
    assert.match(result.stderr, /status=invalid/);
    assert.doesNotMatch(result.stdout + result.stderr, new RegExp(canary));
    assert.doesNotMatch(result.stdout + result.stderr, /verify_backend_test_shards\.mjs:/);
  });
});
