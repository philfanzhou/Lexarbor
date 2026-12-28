// Synthetic acceptance tests for backend test sharding; no build or database required.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  DEFAULT_WEIGHT_PER_TEST_MS,
  assignShards,
  loadShardWeights,
  parseDiscoveredClasses,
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
  const definitions = cases.map(([className, name], index) =>
    `<UnitTest name="${escapeXml(name)}" id="id-${index}">`
    + `<TestMethod className="${escapeXml(className)}" name="${escapeXml(name)}" />`
    + '</UnitTest>').join('');
  const results = cases.map(([, name, outcome], index) =>
    `<UnitTestResult testId="id-${index}" testName="${escapeXml(name)}" `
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
    total + Object.values(distribution).reduce((sum, classes) =>
      sum + Object.values(classes).reduce((left, right) => left + right, 0), 0), 0);
  for (const [position, distribution] of distributions.entries()) {
    const shardDirectory = path.join(root, `shard-${position + 1}`);
    const projects = {};
    for (const [project, classes] of Object.entries(distribution)) {
      const projectDirectory = path.join(shardDirectory, project);
      fs.mkdirSync(projectDirectory, { recursive: true });
      const cases = [];
      for (const [className, count] of Object.entries(classes)) {
        for (let number = 0; number < count; number += 1) {
          cases.push([className, `${className}.Test${number}`, 'Passed']);
        }
      }
      fs.writeFileSync(path.join(projectDirectory, 'results.trx'), buildTrx(cases));
      fs.writeFileSync(path.join(projectDirectory, 'coverage.cobertura.xml'), COVERAGE);
      projects[project] = {
        classes: { ...classes },
        test_count: Object.values(classes).reduce((left, right) => left + right, 0),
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
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha': 2 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta': 3 },
  },
  {
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Gamma': 1 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Delta': 2 },
  },
];

function runVerifier(root, shards, total) {
  return spawnSync(process.execPath, [
    VERIFY, root,
    '--shards', String(shards),
    '--expected-total', String(total),
  ], { encoding: 'utf8' });
}

test('shard assignment is deterministic, complete and count-balanced', () => {
  const counts = new Map();
  for (let index = 0; index < 3; index += 1) counts.set(`Ns.Alpha.Test${index}`, 5);
  for (let index = 0; index < 4; index += 1) counts.set(`Ns.Beta.Test${index}`, 3);
  for (let index = 0; index < 3; index += 1) counts.set(`Ns.Gamma.Test${index}`, 2);
  const first = assignShards(counts, 4);
  const second = assignShards(counts, 4);
  assert.deepEqual(first, second);
  const assigned = first.flatMap((shard) => Object.keys(shard.classes));
  assert.equal(new Set(assigned).size, assigned.length);
  assert.deepEqual(assigned.sort(), [...counts.keys()].sort());
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0),
    [...counts.values()].reduce((left, right) => left + right, 0));
  const totals = first.map((shard) => shard.testCount);
  assert.ok(Math.max(...totals) - Math.min(...totals) <= 5);
  for (const shard of first) {
    assert.equal(shard.testCount,
      Object.values(shard.classes).reduce((left, right) => left + right, 0));
  }
});

test('discovery parsing strips theory arguments and counts duplicate display names', () => {
  const output = [
    'The following Tests are available in Lexarbor.Domain.Tests.dll:',
    '  Lexarbor.Domain.Tests.Alpha.Plain',
    '  Lexarbor.Domain.Tests.Alpha.Theory(kind: "same")',
    '  Lexarbor.Domain.Tests.Alpha.Theory(kind: "same")',
    '  Lexarbor.Domain.Tests.Beta.Nested.Other(value: 1, text: "a, b")',
    'Discovered 4 tests.',
  ].join('\n');
  const counts = parseDiscoveredClasses(output, 'Lexarbor.Domain.Tests');
  assert.deepEqual([...counts.entries()], [
    ['Lexarbor.Domain.Tests.Alpha', 3],
    ['Lexarbor.Domain.Tests.Beta.Nested', 1],
  ]);
});

test('discovery parsing rejects empty or unqualified input', () => {
  assert.throws(() => parseDiscoveredClasses('Discovered 0 tests.', 'Lexarbor.Domain.Tests'));
  assert.throws(() => parseDiscoveredClasses(
    '  Lexarbor.Domain.Tests.OnlyMethod', 'Lexarbor.Domain.Tests'));
});

test('complete passing shards verify against the expected total', () => {
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    const result = runVerifier(directory, 2, 8);
    assert.equal(result.status, 0, result.stderr);
    assert.match(result.stdout, /Backend test shards: shards=2 total=8 executed=8 passed=8 skipped=0 status=passed/);
    const { shardTotals, totals } = verify(directory, 2, 8);
    assert.deepEqual(shardTotals, [5, 3]);
    assert.equal(totals.total, 8);
  });
});

test('wrong totals, missing coverage and missing shard fail', () => {
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    const wrongTotal = runVerifier(directory, 2, 9);
    assert.notEqual(wrongTotal.status, 0);
    assert.match(wrongTotal.stderr, /status=invalid/);
    fs.rmSync(path.join(directory, 'shard-1', PROJECTS[1], 'coverage.cobertura.xml'));
    const missingCoverage = runVerifier(directory, 2, 8);
    assert.notEqual(missingCoverage.status, 0);
    assert.match(missingCoverage.stderr, /status=invalid/);
  });
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    fs.rmSync(path.join(directory, 'shard-2'), { recursive: true, force: true });
    assert.throws(() => verify(directory, 2, 8), InvalidReport);
  });
});

test('duplicate classes across shards fail', () => {
  const duplicate = [
    {
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta': 1 },
    },
    {
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta': 1 },
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, duplicate);
    assert.throws(() => verify(directory, 2, 4), InvalidReport);
  });
});

test('failed, skipped and extra tests fail', () => {
  const distributions = [{
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha': 1 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta': 1 },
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
});

test('bad counters, malformed XML and discovery total mismatches fail', () => {
  const distributions = [{
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha': 1 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta': 1 },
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
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta': 1 },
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


test('shard assignment balances measured class weight before test count', () => {
  const counts = new Map([
    ['Ns.Heavy', 3],
    ['Ns.Other', 2],
    ['Ns.Light', 4],
  ]);
  const weights = new Map([
    ['Ns.Heavy', 1000],
    ['Ns.Other', 1000],
    ['Ns.Light', 100],
  ]);
  const first = assignShards(counts, 2, weights);
  const second = assignShards(counts, 2, weights);
  assert.deepEqual(first, second);
  const assigned = first.flatMap((shard) => Object.keys(shard.classes));
  assert.deepEqual(assigned.sort(), [...counts.keys()].sort());
  const heavyShard = first.findIndex((shard) => 'Ns.Heavy' in shard.classes);
  const otherShard = first.findIndex((shard) => 'Ns.Other' in shard.classes);
  assert.notEqual(heavyShard, otherShard);
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0), 9);
  assert.equal(first.reduce((sum, shard) => sum + shard.weightMs, 0), 2100);
  const weightsByShard = first.map((shard) => shard.weightMs);
  assert.ok(Math.max(...weightsByShard) - Math.min(...weightsByShard) <= 100);
});

test('unlisted classes fall back to a per-test duration estimate', () => {
  const counts = new Map([
    ['Ns.Known', 2],
    ['Ns.Unknown', 3],
  ]);
  const shards = assignShards(counts, 2, new Map([['Ns.Known', 5000]]));
  const known = shards.find((shard) => 'Ns.Known' in shard.classes);
  const unknown = shards.find((shard) => 'Ns.Unknown' in shard.classes);
  assert.equal(known.weightMs, 5000);
  assert.equal(unknown.weightMs, 3 * DEFAULT_WEIGHT_PER_TEST_MS);
  const unweighted = assignShards(counts, 2);
  assert.equal(unweighted.reduce((sum, shard) => sum + shard.weightMs, 0),
    5 * DEFAULT_WEIGHT_PER_TEST_MS);
});

test('committed shard weights cover only backend test classes with positive durations', () => {
  const file = fileURLToPath(new URL('./backend-test-shard-weights.json', import.meta.url));
  const weights = loadShardWeights(file);
  assert.ok(weights.size > 0);
  for (const [className, value] of weights) {
    assert.ok(className.startsWith('Lexarbor.Domain.Tests.')
      || className.startsWith('Lexarbor.Service.Tests.'), className);
    assert.ok(Number.isFinite(value) && value > 0, className);
  }
});

test('shard weight loading rejects missing, malformed and non-positive entries', () => {
  withTemporaryDirectory((directory) => {
    const cases = [
      ['missing file', null],
      ['malformed json', '{'],
      ['array', '[]'],
      ['empty object', '{}'],
      ['zero value', '{"Ns.Alpha": 0}'],
      ['negative value', '{"Ns.Alpha": -1}'],
      ['string value', '{"Ns.Alpha": "5"}'],
      ['null value', '{"Ns.Alpha": null}'],
    ];
    for (const [label, content] of cases) {
      const file = path.join(directory, `${label.replace(/\s+/g, '-')}.json`);
      if (content !== null) {
        fs.writeFileSync(file, content);
      }
      assert.throws(() => loadShardWeights(file), /shard weights|shard weight/i, label);
    }
  });
});
