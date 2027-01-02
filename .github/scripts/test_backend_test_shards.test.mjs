// Synthetic acceptance tests for backend test sharding; no build or database required.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import {
  DEFAULT_ASSIGNMENT_FLOOR_MS,
  DEFAULT_WEIGHT_PER_TEST_MS,
  assignShards,
  loadShardWeights,
  parseDiscoveredTests,
} from './run_backend_test_shard.mjs';
import { InvalidReport, verify } from './verify_backend_test_shards.mjs';

const VERIFY = fileURLToPath(new URL('./verify_backend_test_shards.mjs', import.meta.url));
const NS = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010';
const PROJECTS = ['Lexarbor.Domain.Tests', 'Lexarbor.Service.Tests'];
const COVERAGE = '<?xml version="1.0" encoding="utf-8"?>'
  + '<coverage line-rate="0.75" branch-rate="0.5" lines-valid="10" lines-covered="7" '
  + 'branches-valid="4" branches-covered="2"></coverage>';

function uid(number) {
  return number.toString(16).padStart(64, '0');
}

function methodOf(displayName) {
  return displayName.split('(', 1)[0];
}

function testCase(project, number, displayName) {
  return { project, uid: uid(number), displayName, method: methodOf(displayName) };
}

function escapeXml(value) {
  return value.replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

function buildTrx(cases) {
  const definitions = cases.map(([className, methodName, , testName], index) => {
    const unitName = testName ?? `${className}.${methodName}`;
    return `<UnitTest name="${escapeXml(unitName)}" id="id-${index}">`
      + `<TestMethod className="${escapeXml(className)}" name="${escapeXml(methodName)}" />`
      + '</UnitTest>';
  }).join('');
  const results = cases.map(([className, methodName, outcome, testName], index) => {
    const unitName = testName ?? `${className}.${methodName}`;
    return `<UnitTestResult testId="id-${index}" testName="${escapeXml(unitName)}" `
      + `outcome="${escapeXml(outcome)}" duration="00:00:01" />`;
  }).join('');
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

function distribution(project, entries) {
  return entries.map(([number, displayName]) => ({
    uid: uid(number),
    displayName,
  }));
}

function validDistributions() {
  return [
    {
      [PROJECTS[0]]: distribution(PROJECTS[0], [
        [1, 'Lexarbor.Domain.Tests.Alpha.First'],
        [2, 'Lexarbor.Domain.Tests.Alpha.Second'],
      ]),
      [PROJECTS[1]]: distribution(PROJECTS[1], [
        [3, 'Lexarbor.Service.Tests.Beta.First'],
        [4, 'Lexarbor.Service.Tests.Beta.Second'],
        [5, 'Lexarbor.Service.Tests.Beta.Third'],
      ]),
    },
    {
      [PROJECTS[0]]: distribution(PROJECTS[0], [
        [6, 'Lexarbor.Domain.Tests.Gamma.First'],
      ]),
      [PROJECTS[1]]: distribution(PROJECTS[1], [
        [7, 'Lexarbor.Service.Tests.Delta.First'],
        [8, 'Lexarbor.Service.Tests.Delta.Second'],
      ]),
    },
  ];
}

function buildDiscovery(distributions) {
  const discovery = {};
  for (const project of PROJECTS) {
    const cases = new Map();
    for (const shard of distributions) {
      for (const item of shard[project] ?? []) {
        if (!cases.has(item.uid)) {
          cases.set(item.uid, item);
        }
      }
    }
    const methods = new Map();
    const ordered = [...cases.values()].sort((left, right) =>
      (left.uid < right.uid ? -1 : left.uid > right.uid ? 1 : 0));
    const hash = createHash('sha256');
    for (const item of ordered) {
      const method = methodOf(item.displayName);
      methods.set(method, (methods.get(method) ?? 0) + 1);
      hash.update(`${item.uid}\t${item.displayName}\t${method}\n`);
    }
    discovery[project] = {
      test_count: ordered.length,
      sha256: hash.digest('hex'),
      methods: Object.fromEntries([...methods.entries()].sort(([left], [right]) =>
        (left < right ? -1 : left > right ? 1 : 0))),
    };
  }
  return discovery;
}

function writeReport(root, distributions, mutate = null) {
  const discovery = buildDiscovery(distributions);
  const discoveredTotal = PROJECTS.reduce((sum, project) =>
    sum + discovery[project].test_count, 0);
  for (const [position, shard] of distributions.entries()) {
    const shardDirectory = path.join(root, `shard-${position + 1}`);
    const projects = {};
    for (const project of PROJECTS) {
      const items = shard[project] ?? [];
      const projectDirectory = path.join(shardDirectory, project);
      fs.mkdirSync(projectDirectory, { recursive: true });
      const cases = items.map((item) => {
        const method = methodOf(item.displayName);
        const separator = method.lastIndexOf('.');
        return [method.slice(0, separator), method.slice(separator + 1), 'Passed',
          item.displayName];
      });
      fs.writeFileSync(path.join(projectDirectory, 'results.trx'), buildTrx(cases));
      fs.writeFileSync(path.join(projectDirectory, 'coverage.cobertura.xml'), COVERAGE);
      projects[project] = {
        tests: items.map(({ uid: testUid, displayName }) => ({
          uid: testUid,
          displayName,
        })),
        test_count: items.length,
        weight_ms: items.length * DEFAULT_ASSIGNMENT_FLOOR_MS,
      };
    }
    fs.writeFileSync(path.join(shardDirectory, 'manifest.json'), JSON.stringify({
      shard: position + 1,
      shards: distributions.length,
      configuration: 'Release',
      discovered_total: discoveredTotal,
      discovery,
      projects,
    }));
  }
  if (mutate !== null) {
    mutate(root);
  }
}

function runVerifier(root, shards, total) {
  return spawnSync(process.execPath, [
    VERIFY, root,
    '--shards', String(shards),
    '--expected-total', String(total),
  ], { encoding: 'utf8' });
}

test('shard assignment is deterministic, complete and weighted', () => {
  const tests = [
    testCase(PROJECTS[0], 1, 'Ns.Tests.Heavy.A'),
    testCase(PROJECTS[0], 2, 'Ns.Tests.Heavy.B'),
    testCase(PROJECTS[0], 3, 'Ns.Tests.Light.C'),
    testCase(PROJECTS[0], 4, 'Ns.Tests.Light.D'),
    testCase(PROJECTS[0], 5, 'Ns.Tests.Light.E'),
    testCase(PROJECTS[0], 6, 'Ns.Tests.Light.F'),
  ];
  const weights = new Map([
    ['Ns.Tests.Heavy.A', 1000],
    ['Ns.Tests.Heavy.B', 1000],
    ['Ns.Tests.Light.C', 100],
    ['Ns.Tests.Light.D', 100],
    ['Ns.Tests.Light.E', 100],
    ['Ns.Tests.Light.F', 100],
  ]);
  const first = assignShards(tests, 2, weights);
  const second = assignShards(tests, 2, weights);
  assert.deepEqual(first, second);
  const assigned = first.flatMap((shard) => shard.tests.map((item) => item.uid));
  assert.equal(new Set(assigned).size, assigned.length);
  assert.deepEqual([...assigned].sort(), tests.map((item) => item.uid).sort());
  const heavyA = first.findIndex((shard) => shard.tests.some((item) => item.uid === uid(1)));
  const heavyB = first.findIndex((shard) => shard.tests.some((item) => item.uid === uid(2)));
  assert.notEqual(heavyA, heavyB);
  assert.equal(first.reduce((sum, shard) => sum + shard.testCount, 0), 6);
  assert.equal(first.reduce((sum, shard) => sum + shard.weightMs, 0), 3000);
  assert.ok(Math.abs(first[0].weightMs - first[1].weightMs) <= 250);
});

test('assignment floor bounds tiny cases and unlisted cases use the default weight', () => {
  const tiny = [testCase(PROJECTS[0], 1, 'Ns.Tests.Tiny.Case')];
  const shards = assignShards(tiny, 2, new Map([['Ns.Tests.Tiny.Case', 10]]));
  const nonEmpty = shards.find((shard) => shard.testCount === 1);
  assert.equal(nonEmpty.weightMs, DEFAULT_ASSIGNMENT_FLOOR_MS);
  const unknown = testCase(PROJECTS[0], 2, 'Ns.Tests.Unknown.Case');
  const known = testCase(PROJECTS[0], 3, 'Ns.Tests.Known.Case');
  const pair = assignShards([known, unknown], 2, new Map([['Ns.Tests.Known.Case', 5000]]));
  const knownShard = pair.find((shard) => shard.tests.some((item) => item.uid === known.uid));
  const unknownShard = pair.find((shard) => shard.tests.some((item) => item.uid === unknown.uid));
  assert.equal(knownShard.weightMs, 5000);
  assert.equal(unknownShard.weightMs, DEFAULT_WEIGHT_PER_TEST_MS);
});

test('discovery parsing reads JSON after tool output and derives methods', () => {
  const output = 'Discovering tests from test.dll\n'
    + JSON.stringify({
      schemaVersion: 1,
      tests: [
        { uid: uid(1), displayName: 'Lexarbor.Domain.Tests.Alpha.Plain' },
        { uid: uid(2), displayName: 'Lexarbor.Domain.Tests.Alpha.Theory(kind: "same")' },
        { uid: uid(3), displayName: 'Lexarbor.Domain.Tests.Alpha.Theory(kind: "same")' },
        { uid: uid(4), displayName: 'Lexarbor.Domain.Tests.Beta.Nested.Other(value: 1, text: "a, b")' },
      ],
    });
  const tests = parseDiscoveredTests(output, 'Lexarbor.Domain.Tests');
  assert.deepEqual(tests.map((item) => [item.uid, item.method]), [
    [uid(1), 'Lexarbor.Domain.Tests.Alpha.Plain'],
    [uid(2), 'Lexarbor.Domain.Tests.Alpha.Theory'],
    [uid(3), 'Lexarbor.Domain.Tests.Alpha.Theory'],
    [uid(4), 'Lexarbor.Domain.Tests.Beta.Nested.Other'],
  ]);
  assert.equal(tests[0].project, 'Lexarbor.Domain.Tests');
});

test('discovery parsing rejects malformed or unqualified input', () => {
  const cases = [
    'Discovered 0 tests.',
    '{"tests":[',
    '{"tests":[]}',
    JSON.stringify({ tests: [{ uid: uid(1), displayName: 'Other.Alpha.Plain' }] }),
    JSON.stringify({
      tests: [
        { uid: uid(1), displayName: 'Lexarbor.Domain.Tests.Alpha.Plain' },
        { uid: uid(1), displayName: 'Lexarbor.Domain.Tests.Alpha.Second' },
      ],
    }),
    JSON.stringify({ tests: [{ uid: 'not-a-uid', displayName: 'Lexarbor.Domain.Tests.Alpha.Plain' }] }),
    JSON.stringify({ tests: [{ uid: uid(1), displayName: 'Lexarbor.Domain.Tests.Alpha' }] }),
  ];
  for (const output of cases) {
    assert.throws(() => parseDiscoveredTests(output, 'Lexarbor.Domain.Tests'), /discovery|discovered/i);
  }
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

test('test cases from the same method may run on different shards', () => {
  const distributions = [
    {
      [PROJECTS[0]]: distribution(PROJECTS[0], [
        [1, 'Lexarbor.Domain.Tests.Alpha.First(kind: "a")'],
      ]),
      [PROJECTS[1]]: distribution(PROJECTS[1], [
        [3, 'Lexarbor.Service.Tests.Beta.First'],
      ]),
    },
    {
      [PROJECTS[0]]: distribution(PROJECTS[0], [
        [2, 'Lexarbor.Domain.Tests.Alpha.First(kind: "b")'],
      ]),
      [PROJECTS[1]]: distribution(PROJECTS[1], [
        [4, 'Lexarbor.Service.Tests.Beta.First'],
      ]),
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    const result = runVerifier(directory, 2, 4);
    assert.equal(result.status, 0, result.stderr);
    const { shardTotals, totals } = verify(directory, 2, 4);
    assert.deepEqual(shardTotals, [2, 2]);
    assert.equal(totals.total, 4);
  });
});

test('ten or more shard directories verify without lexical ordering errors', () => {
  const distributions = Array.from({ length: 10 }, (_, index) => ({
    [PROJECTS[0]]: distribution(PROJECTS[0], [
      [100 + index, `Lexarbor.Domain.Tests.Alpha.Method${index}`],
    ]),
    [PROJECTS[1]]: distribution(PROJECTS[1], [
      [200 + index, `Lexarbor.Service.Tests.Beta.Method${index}`],
    ]),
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

test('duplicate test case UIDs across shards fail', () => {
  const distributions = [
    {
      [PROJECTS[0]]: distribution(PROJECTS[0], [[1, 'Lexarbor.Domain.Tests.Alpha.First']]),
      [PROJECTS[1]]: distribution(PROJECTS[1], [[3, 'Lexarbor.Service.Tests.Beta.First']]),
    },
    {
      [PROJECTS[0]]: distribution(PROJECTS[0], [[1, 'Lexarbor.Domain.Tests.Alpha.First']]),
      [PROJECTS[1]]: distribution(PROJECTS[1], [[4, 'Lexarbor.Service.Tests.Beta.Second']]),
    },
  ];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    assert.throws(() => verify(directory, 2, 3), InvalidReport);
  });
});

test('TRX test names must match even when method counts agree', () => {
  const distributions = [{
    [PROJECTS[0]]: distribution(PROJECTS[0], [
      [1, 'Lexarbor.Domain.Tests.Alpha.First(kind: "a")'],
      [2, 'Lexarbor.Domain.Tests.Alpha.First(kind: "b")'],
    ]),
    [PROJECTS[1]]: distribution(PROJECTS[1], [[3, 'Lexarbor.Service.Tests.Beta.First']]),
  }];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    fs.writeFileSync(
      path.join(directory, 'shard-1', PROJECTS[0], 'results.trx'),
      buildTrx([
        ['Lexarbor.Domain.Tests.Alpha', 'First', 'Passed',
          'Lexarbor.Domain.Tests.Alpha.First'],
        ['Lexarbor.Domain.Tests.Alpha', 'First', 'Passed',
          'Lexarbor.Domain.Tests.Alpha.First'],
      ]),
    );
    assert.throws(() => verify(directory, 1, 3), InvalidReport);
  });
});

test('shards must discover the same test case set', () => {
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    const manifestPath = path.join(directory, 'shard-2', 'manifest.json');
    const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    manifest.discovery[PROJECTS[0]].sha256 = 'b'.repeat(64);
    fs.writeFileSync(manifestPath, JSON.stringify(manifest));
    assert.throws(() => verify(directory, 2, 8), InvalidReport);
  });
});

test('aggregate shard methods must cover the discovered method totals', () => {
  withTemporaryDirectory((directory) => {
    writeReport(directory, validDistributions());
    for (let index = 1; index <= 2; index += 1) {
      const manifestPath = path.join(directory, `shard-${index}`, 'manifest.json');
      const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
      const methods = manifest.discovery[PROJECTS[0]].methods;
      methods['Lexarbor.Domain.Tests.Alpha.Ghost'] = methods['Lexarbor.Domain.Tests.Alpha.First'];
      delete methods['Lexarbor.Domain.Tests.Alpha.First'];
      fs.writeFileSync(manifestPath, JSON.stringify(manifest));
    }
    assert.throws(() => verify(directory, 2, 8), InvalidReport);
  });
});

test('assigned test identities must reproduce the discovery hash', () => {
  const distributions = [{
    [PROJECTS[0]]: distribution(PROJECTS[0], [
      [1, 'Lexarbor.Domain.Tests.Alpha.First(kind: "a")'],
      [2, 'Lexarbor.Domain.Tests.Alpha.First(kind: "b")'],
    ]),
    [PROJECTS[1]]: distribution(PROJECTS[1], [[3, 'Lexarbor.Service.Tests.Beta.First']]),
  }];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
    const result = runVerifier(directory, 1, 3);
    assert.equal(result.status, 0, result.stderr);
    const manifestPath = path.join(directory, 'shard-1', 'manifest.json');
    const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    const tests = manifest.projects[PROJECTS[0]].tests;
    [tests[0].uid, tests[1].uid] = [tests[1].uid, tests[0].uid];
    fs.writeFileSync(manifestPath, JSON.stringify(manifest));
    assert.throws(() => verify(directory, 1, 3), InvalidReport);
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

test('failed, skipped and extra tests fail', () => {
  const distributions = [{
    [PROJECTS[0]]: distribution(PROJECTS[0], [[1, 'Lexarbor.Domain.Tests.Alpha.First']]),
    [PROJECTS[1]]: distribution(PROJECTS[1], [[2, 'Lexarbor.Service.Tests.Beta.First']]),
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
    [PROJECTS[0]]: distribution(PROJECTS[0], [[1, 'Lexarbor.Domain.Tests.Alpha.First']]),
    [PROJECTS[1]]: distribution(PROJECTS[1], [[2, 'Lexarbor.Service.Tests.Beta.First']]),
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
  const distributions = [{
    [PROJECTS[0]]: distribution(PROJECTS[0], [[1, 'Lexarbor.Domain.Tests.Alpha.First']]),
    [PROJECTS[1]]: distribution(PROJECTS[1], [[2, 'Lexarbor.Service.Tests.Beta.First']]),
  }];
  withTemporaryDirectory((directory) => {
    writeReport(directory, distributions);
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

test('committed shard weights cover backend test display names with positive durations', () => {
  const file = fileURLToPath(new URL('./backend-test-shard-weights.json', import.meta.url));
  const weights = loadShardWeights(file);
  assert.ok(weights.size > 0);
  for (const [displayName, value] of weights) {
    const prefix = PROJECTS.find((project) => displayName.startsWith(`${project}.`));
    assert.ok(prefix !== undefined, displayName);
    assert.ok(displayName.slice(prefix.length + 1).includes('.'), displayName);
    assert.ok(Number.isFinite(value) && value > 0, displayName);
  }
});

test('shard weight loading rejects missing, malformed and invalid entries', () => {
  withTemporaryDirectory((directory) => {
    const cases = [
      ['missing file', null],
      ['malformed json', '{'],
      ['array', '[]'],
      ['empty object', '{}'],
      ['zero value', '{"Lexarbor.Domain.Tests.Alpha.First": 0}'],
      ['negative value', '{"Lexarbor.Domain.Tests.Alpha.First": -1}'],
      ['string value', '{"Lexarbor.Domain.Tests.Alpha.First": "5"}'],
      ['null value', '{"Lexarbor.Domain.Tests.Alpha.First": null}'],
      ['unqualified key', '{"Ns.Alpha": 5}'],
      ['project-only key', '{"Lexarbor.Domain.Tests": 5}'],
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
