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
  parseDiscoveredMethods,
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
    `<UnitTest name="${escapeXml(className)}.${escapeXml(methodName)}" id="id-${index}">`
    + `<TestMethod className="${escapeXml(className)}" name="${escapeXml(methodName)}" />`
    + '</UnitTest>').join('');
  const results = cases.map(([className, methodName, outcome], index) =>
    `<UnitTestResult testId="id-${index}" testName="${escapeXml(className)}.${escapeXml(methodName)}" `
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
    total + Object.values(distribution).reduce((sum, methods) =>
      sum + Object.values(methods).reduce((left, right) => left + right, 0), 0), 0);
  for (const [position, distribution] of distributions.entries()) {
    const shardDirectory = path.join(root, `shard-${position + 1}`);
    const projects = {};
    for (const [project, methods] of Object.entries(distribution)) {
      const projectDirectory = path.join(shardDirectory, project);
      fs.mkdirSync(projectDirectory, { recursive: true });
      const cases = [];
      for (const [methodName, count] of Object.entries(methods)) {
        const separator = methodName.lastIndexOf('.');
        const className = methodName.slice(0, separator);
        const shortName = methodName.slice(separator + 1);
        for (let number = 0; number < count; number += 1) {
          cases.push([className, shortName, 'Passed']);
        }
      }
      fs.writeFileSync(path.join(projectDirectory, 'results.trx'), buildTrx(cases));
      fs.writeFileSync(path.join(projectDirectory, 'coverage.cobertura.xml'), COVERAGE);
      projects[project] = {
        methods: { ...methods },
        test_count: Object.values(methods).reduce((left, right) => left + right, 0),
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
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 2 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 3 },
  },
  {
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Gamma.First': 1 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Delta.First': 2 },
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
  const assigned = first.flatMap((shard) => Object.keys(shard.methods));
  assert.equal(new Set(assigned).size, assigned.length);
  assert.deepEqual(assigned.sort(), [...counts.keys()].sort());
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0),
    [...counts.values()].reduce((left, right) => left + right, 0));
  const totals = first.map((shard) => shard.testCount);
  assert.ok(Math.max(...totals) - Math.min(...totals) <= 5);
  for (const shard of first) {
    assert.equal(shard.testCount,
      Object.values(shard.methods).reduce((left, right) => left + right, 0));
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
  const counts = parseDiscoveredMethods(output, 'Lexarbor.Domain.Tests');
  assert.deepEqual([...counts.entries()], [
    ['Lexarbor.Domain.Tests.Alpha.Plain', 1],
    ['Lexarbor.Domain.Tests.Alpha.Theory', 2],
    ['Lexarbor.Domain.Tests.Beta.Nested.Other', 1],
  ]);
});

test('discovery parsing rejects empty or unqualified input', () => {
  assert.throws(() => parseDiscoveredMethods('Discovered 0 tests.', 'Lexarbor.Domain.Tests'));
  assert.throws(() => parseDiscoveredMethods(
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

test('methods from the same class may run on different shards', () => {
  const distributions = [
    {
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
    },
    {
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.Second': 2 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.Second': 1 },
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    const result = runVerifier(directory, 2, 5);
    assert.equal(result.status, 0, result.stderr);
    const { shardTotals, totals } = verify(directory, 2, 5);
    assert.deepEqual(shardTotals, [2, 3]);
    assert.equal(totals.total, 5);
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

test('ten or more shard directories verify without lexical ordering errors', () => {
  const distributions = Array.from({ length: 10 }, (_, index) => ({
    [PROJECTS[0]]: { [`Lexarbor.Domain.Tests.Alpha.Method${index}`]: 1 },
    [PROJECTS[1]]: { [`Lexarbor.Service.Tests.Beta.Method${index}`]: 1 },
  }));
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    const result = runVerifier(directory, 10, 20);
    assert.equal(result.status, 0, result.stderr);
    const { shardTotals, totals } = verify(directory, 10, 20);
    assert.deepEqual(shardTotals, new Array(10).fill(2));
    assert.equal(totals.total, 20);
  });
});

test('duplicate methods across shards fail', () => {
  const duplicate = [
    {
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
    },
    {
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, duplicate);
    assert.throws(() => verify(directory, 2, 4), InvalidReport);
  });
});

test('TRX method counts must match even when class totals agree', () => {
  const distributions = [{
    [PROJECTS[0]]: {
      'Lexarbor.Domain.Tests.Alpha.First': 1,
      'Lexarbor.Domain.Tests.Alpha.Second': 1,
    },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
  }];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    fs.writeFileSync(
      path.join(directory, 'shard-1', PROJECTS[0], 'results.trx'),
      buildTrx([
        ['Lexarbor.Domain.Tests.Alpha', 'First', 'Passed'],
        ['Lexarbor.Domain.Tests.Alpha', 'First', 'Passed'],
        ['Lexarbor.Service.Tests.Beta', 'First', 'Passed'],
      ]),
    );
    assert.throws(() => verify(directory, 1, 3), InvalidReport);
  });
});

test('failed, skipped and extra tests fail', () => {
  const distributions = [{
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 1 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
  }];
  const cases = [
    ['failed outcome', buildTrx([['Lexarbor.Service.Tests.Beta', 'First', 'Failed']])],
    ['skipped outcome', buildTrx([['Lexarbor.Service.Tests.Beta', 'First', 'NotExecuted']])],
    ['unassigned test', buildTrx([
      ['Lexarbor.Service.Tests.Beta', 'First', 'Passed'],
      ['Lexarbor.Service.Tests.Extra', 'Second', 'Passed'],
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
    [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 1 },
    [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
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
      [PROJECTS[0]]: { 'Lexarbor.Domain.Tests.Alpha.First': 1 },
      [PROJECTS[1]]: { 'Lexarbor.Service.Tests.Beta.First': 1 },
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


test('shard assignment balances measured method weight before test count', () => {
  const counts = new Map([
    ['Ns.Tests.Heavy.First', 3],
    ['Ns.Tests.Other.First', 2],
    ['Ns.Tests.Light.First', 4],
  ]);
  const weights = new Map([
    ['Ns.Tests.Heavy.First', 1000],
    ['Ns.Tests.Other.First', 1000],
    ['Ns.Tests.Light.First', 100],
  ]);
  const first = assignShards(counts, 2, weights);
  const second = assignShards(counts, 2, weights);
  assert.deepEqual(first, second);
  const assigned = first.flatMap((shard) => Object.keys(shard.methods));
  assert.deepEqual(assigned.sort(), [...counts.keys()].sort());
  const heavyShard = first.findIndex((shard) => 'Ns.Tests.Heavy.First' in shard.methods);
  const otherShard = first.findIndex((shard) => 'Ns.Tests.Other.First' in shard.methods);
  assert.notEqual(heavyShard, otherShard);
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0), 9);
  assert.equal(first.reduce((sum, shard) => sum + shard.weightMs, 0), 2100);
  const weightsByShard = first.map((shard) => shard.weightMs);
  assert.ok(Math.max(...weightsByShard) - Math.min(...weightsByShard) <= 100);
});

test('unlisted methods fall back to a per-test duration estimate', () => {
  const counts = new Map([
    ['Ns.Known.Test', 2],
    ['Ns.Unknown.Test', 3],
  ]);
  const shards = assignShards(counts, 2, new Map([['Ns.Known.Test', 5000]]));
  const known = shards.find((shard) => 'Ns.Known.Test' in shard.methods);
  const unknown = shards.find((shard) => 'Ns.Unknown.Test' in shard.methods);
  assert.equal(known.weightMs, 5000);
  assert.equal(unknown.weightMs, 3 * DEFAULT_WEIGHT_PER_TEST_MS);
  const unweighted = assignShards(counts, 2);
  assert.equal(unweighted.reduce((sum, shard) => sum + shard.weightMs, 0),
    5 * DEFAULT_WEIGHT_PER_TEST_MS);
});

test('committed shard weights cover only backend test methods with positive durations', () => {
  const file = fileURLToPath(new URL('./backend-test-shard-weights.json', import.meta.url));
  const weights = loadShardWeights(file);
  assert.ok(weights.size > 0);
  for (const [methodName, value] of weights) {
    const prefix = methodName.startsWith('Lexarbor.Domain.Tests.') ? 'Lexarbor.Domain.Tests.'
      : methodName.startsWith('Lexarbor.Service.Tests.') ? 'Lexarbor.Service.Tests.' : null;
    assert.ok(prefix !== null, methodName);
    assert.ok(methodName.slice(prefix.length).includes('.'), methodName);
    assert.ok(Number.isFinite(value) && value > 0, methodName);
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
