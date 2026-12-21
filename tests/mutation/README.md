# Mutation testing (Stryker.NET)

Stryker changes the production code in memory, one small change (a mutant) at a time, and runs the tests: a mutant no
test fails on is a gap in the tests or an equivalent change. Run it by hand (below) or let the `Mutation` workflow run
it (`.github/workflows/mutation.yml`). It is not part of Validate, and nothing in the images or on the server needs
this folder (`.dockerignore` leaves it out).

Stryker has its own tool manifest here (`dotnet-tools.json`), apart from the repository's `.config/dotnet-tools.json`,
so Validate's `dotnet tool restore` does not download it.

## Scope

Small, pure classes that decide money, write permission, the order of the job queue and the sale-status rules, one config per production project (Stryker mutates
one project per run):

| Config | Classes |
| --- | --- |
| `stryker-domain.yaml` | `InvoiceAmounts`, `OrderLineOrdering` |
| `stryker-application.yaml` | `MarketplaceInvoiceLinkPolicy`, `JobPriorityPolicy`, `SaleStatusContracts` |
| `stryker-infrastructure.yaml` | `WritePermission`, `InvoiceLineArrangement` |

Each config runs only the pure test classes of its classes (`test-case-filter`), so no PostgreSQL is needed and a run
takes minutes (about 1.5 to 2 minutes each for Application and Domain, 12 to 24 for Infrastructure). When a new test class covers one of these classes, add it to the filter of its config.

`WriteGateSnapshot.LoadAsync` (the top of `WritePermission.cs`) is read from the database and covered by the PostgreSQL
tests only, so it shows up here as not covered: leave it out when reading the score. `InvoiceLineArrangement.StoredInPreviewOrderAsync`
is the one database read the config does run: its filter names one PostgreSQL test
(`PostgreSqlInvoicingManualStatusTests.StoredInPreviewOrder...`), so the workflow starts a PostgreSQL container for the
infrastructure config (a local run needs `MARKETPLACEHUB_TEST_CONNECTION`, e.g. through a throwaway cluster as
`.claude/scripts/test-pg.sh` makes).

## Run

From this folder:

```bash
dotnet tool restore
dotnet stryker -f stryker-application.yaml
dotnet stryker -f stryker-domain.yaml
dotnet stryker -f stryker-infrastructure.yaml
```

Run them one after another, not at once: they build the same test project. The report lands in
`StrykerOutput/<time>/reports/` (gitignored): `mutation-report.html` to read, `mutation-report.json` for the counts.

## In CI

The `Mutation` workflow is separate from Validate: Deploy and `ship.sh` follow Validate only, so a slow or red
mutation run never holds back a release. A push to `main` or `codex/**` that changes a class of the application or
domain config, one of the test classes their filters name, or this folder runs those two configs (about two minutes
each). The infrastructure config took 23.7 minutes on 16 December 2026, too long for every push: it runs with the
other two every Sunday and by hand (Actions → Mutation → Run workflow). The configs run side by side, each on its own
runner, the Stryker step cut at 50 minutes. The report
is kept as the artifact `mutation-report-<config>` for 14 days and the scores are written to the run summary.

`thresholds.json` holds one threshold per class and `check-scores.mjs` compares each class's score with it (Stryker's
score: killed and timed-out mutants over those plus survivors and uncovered ones); a class below its threshold turns
the run red. The thresholds are the scores measured on 16 December 2026 (18 December for the two added then) minus a few points:

| Class | Measured | Threshold |
| --- | ---: | ---: |
| `MarketplaceInvoiceLinkPolicy` | 100.00 % (40 of 40) | 98 % |
| `InvoiceAmounts` | 95.48 % (338 of 354) | 93 % |
| `OrderLineOrdering` | 96.97 % (32 of 33) | 93 % |
| `JobPriorityPolicy` (18 Dec) | 100.00 % (68 of 68) | 98 % |
| `SaleStatusContracts` (18 Dec) | 98.63 % (72 of 73) | 96 % |
| `WritePermission` | 85.25 % (526 of 617) | 83 % |
| `InvoiceLineArrangement` (21 Dec) | 100.00 % (8 of 8, with the PostgreSQL test) | 98 % |

The low `WritePermission` figure carries the database-read part named under Scope (37 of its 91 undetected mutants are
uncovered here and tested by the PostgreSQL tests).

`InvoiceLineArrangement` was 12.5 % (1 of 8) while no database test ran here: its pure part (`Arrange`, `ExternalLineIds`) had no
surviving mutant, and the other seven were EF query conditions in `StoredInPreviewOrderAsync`. With the PostgreSQL test
all 8 are killed (21 December 2026, local run; the four mutants in `Arrange`'s expression-bodied line are compile errors and
not counted). Most of `WritePermission`'s 54 survivors are equivalent too: the fallback reason codes no test may
reach (`Reasons.Fallback`), stages whose reasons a neighbouring stage of the same chain already names, and the
unreachable `default` branches.

`StockDecreaseFirst` (raising a waiting send for a decrease) and `SaleStatusScope` are database code and are left out;
their pure rules are mutated where they live: the tiers and the lease aging in `JobPriorityPolicy`, the platforms, codes
and request outcomes in `SaleStatusContracts`. `VatIncludedInvoiceAmount` is worked out by
`InvoiceAmounts.FromVatIncluded`, already in the domain config (its one survivor, the 0 % branch, is equivalent).

Raise a threshold when tests lift a score; lower one only with the reason in the commit. A class added to a config's
`mutate` list needs a threshold and, in a config a push runs, a line in the workflow's `paths`; a test class added
to such a config's filter needs a line in `paths` too (`tests/ops/test-ci-mutation.sh` checks both). Check a report by hand:
`node tests/mutation/check-scores.mjs domain tests/mutation/StrykerOutput/<time>/reports/mutation-report.json`.

## Reading a survivor

- A real gap: add a test that states the business rule the mutant breaks (an amount, a limit, an order, a closed
  gate), not the shape of the code.
- An equivalent mutant: the changed code behaves the same for every input. Leave it; do not change production code
  to raise the score.
- A mutant that shows a real bug: stop and report it with a failing test. Invoice amounts and write permission are
  the owner's decisions.
