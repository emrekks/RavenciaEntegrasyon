// Per-class mutation score check for the Mutation workflow (.github/workflows/mutation.yml):
//   node tests/mutation/check-scores.mjs <config> <mutation-report.json> [thresholds.json]
// <config> is application, domain or infrastructure (stryker-<config>.yaml). Every class thresholds.json names for
// that config must be in the report with mutants that ran, at or above its threshold; a class the report scores that
// has no threshold fails too, so a class added to a config's `mutate` list gets a threshold with it. Prints a Markdown
// table (the workflow appends it to the run summary) and exits 1 on a failure.
// The score is Stryker's: (Killed + Timeout) / (Killed + Timeout + Survived + NoCoverage); Ignored and CompileError
// mutants are not counted.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const detected = new Set(['Killed', 'Timeout']);
const undetected = new Set(['Survived', 'NoCoverage']);

// { 'InvoiceAmounts.cs': { detected, total, score } } for every file of the report that has scored mutants.
export function scoresByFile(report) {
  const result = {};
  for (const [path, file] of Object.entries(report.files ?? {})) {
    let hit = 0;
    let missed = 0;
    for (const mutant of file.mutants ?? []) {
      if (detected.has(mutant.status)) hit += 1;
      else if (undetected.has(mutant.status)) missed += 1;
    }
    if (hit + missed === 0) continue;
    const name = path.split(/[\\/]/).pop();
    result[name] = { detected: hit, total: hit + missed, score: (100 * hit) / (hit + missed) };
  }
  return result;
}

// { rows: [{ name, score, detected, total, threshold, ok }], problems: [text] }
export function checkScores(report, thresholds) {
  const scores = scoresByFile(report);
  const rows = [];
  const problems = [];
  for (const [name, threshold] of Object.entries(thresholds)) {
    const score = scores[name];
    if (!score) {
      problems.push(`${name}: no scored mutant in the report (renamed, moved or out of the config's mutate list?)`);
      continue;
    }
    const ok = score.score >= threshold;
    rows.push({ name, ...score, threshold, ok });
    if (!ok) problems.push(`${name}: score ${score.score.toFixed(2)} % is below its threshold ${threshold} % (${score.detected} of ${score.total} mutants detected)`);
  }
  for (const name of Object.keys(scores)) {
    if (!(name in thresholds)) problems.push(`${name}: scored by the report but has no threshold in thresholds.json`);
  }
  return { rows, problems };
}

export function markdown(config, { rows, problems }) {
  const lines = [`### Mutation score: ${config}`, '', '| Class | Score | Detected | Threshold | |', '| --- | ---: | ---: | ---: | --- |'];
  for (const row of rows) {
    lines.push(`| ${row.name} | ${row.score.toFixed(2)} % | ${row.detected} / ${row.total} | ${row.threshold} % | ${row.ok ? 'ok' : 'BELOW'} |`);
  }
  if (problems.length) lines.push('', ...problems.map(problem => `- ${problem}`));
  return lines.join('\n');
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [config, reportPath, thresholdsPath = new URL('./thresholds.json', import.meta.url)] = process.argv.slice(2);
  if (!config || !reportPath) {
    console.error('usage: node check-scores.mjs <config> <mutation-report.json> [thresholds.json]');
    process.exit(2);
  }
  const thresholds = JSON.parse(readFileSync(thresholdsPath, 'utf8'))[config];
  if (!thresholds) {
    console.error(`thresholds.json has no entry for the config "${config}".`);
    process.exit(2);
  }
  const result = checkScores(JSON.parse(readFileSync(reportPath, 'utf8')), thresholds);
  console.log(markdown(config, result));
  if (result.problems.length) process.exit(1);
}
