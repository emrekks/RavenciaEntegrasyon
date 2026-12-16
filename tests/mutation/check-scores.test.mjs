// node --test tests/mutation/check-scores.test.mjs   (the Mutation workflow runs it before Stryker)
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { checkScores, markdown, scoresByFile } from './check-scores.mjs';

const mutants = counts => Object.entries(counts).flatMap(([status, count]) => Array.from({ length: count }, () => ({ status })));
const report = {
  files: {
    '/repo/src/MarketplaceHub.Domain/InvoiceAmounts.cs': { mutants: mutants({ Killed: 17, Timeout: 1, Survived: 1, NoCoverage: 1, Ignored: 9, CompileError: 2 }) },
    'C:\\repo\\src\\MarketplaceHub.Domain\\OrderLineOrdering.cs': { mutants: mutants({ Killed: 10 }) },
    '/repo/src/MarketplaceHub.Domain/Other.cs': { mutants: mutants({ Ignored: 30, CompileError: 1 }) },
    '/repo/src/MarketplaceHub.Domain/Empty.cs': { mutants: [] },
  },
};

test('the score is Stryker\'s: timeouts count as detected, uncovered as missed, ignored and compile errors not at all', () => {
  assert.deepEqual(scoresByFile(report), {
    'InvoiceAmounts.cs': { detected: 18, total: 20, score: 90 },
    'OrderLineOrdering.cs': { detected: 10, total: 10, score: 100 },
  });
});

test('a class at its threshold passes', () => {
  const result = checkScores(report, { 'InvoiceAmounts.cs': 90, 'OrderLineOrdering.cs': 97 });
  assert.deepEqual(result.problems, []);
  assert.equal(result.rows.length, 2);
  assert.match(markdown('domain', result), /\| InvoiceAmounts\.cs \| 90\.00 % \| 18 \/ 20 \| 90 % \| ok \|/);
});

test('a class below its threshold fails and is named', () => {
  const result = checkScores(report, { 'InvoiceAmounts.cs': 91, 'OrderLineOrdering.cs': 97 });
  assert.equal(result.problems.length, 1);
  assert.match(result.problems[0], /^InvoiceAmounts\.cs: score 90\.00 % is below its threshold 91 %/);
  assert.match(markdown('domain', result), /BELOW/);
});

test('a class with a threshold that the report does not score fails', () => {
  const result = checkScores(report, { 'InvoiceAmounts.cs': 90, 'OrderLineOrdering.cs': 97, 'Gone.cs': 80 });
  assert.deepEqual(result.problems, ["Gone.cs: no scored mutant in the report (renamed, moved or out of the config's mutate list?)"]);
});

test('a scored class without a threshold fails', () => {
  const result = checkScores(report, { 'InvoiceAmounts.cs': 90 });
  assert.deepEqual(result.problems, ['OrderLineOrdering.cs: scored by the report but has no threshold in thresholds.json']);
});
