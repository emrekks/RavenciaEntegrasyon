# Mutation testing (Stryker.NET)

A local tool, run by hand. It is not part of Validate or of any workflow, and nothing in the images or on the server
needs this folder (`.dockerignore` leaves it out). Stryker changes the production code in memory, one small change
(a mutant) at a time, and runs the tests: a mutant no test fails on is a gap in the tests or an equivalent change.

Stryker has its own tool manifest here (`dotnet-tools.json`), apart from the repository's `.config/dotnet-tools.json`,
so Validate's `dotnet tool restore` does not download it.

## Scope

Five small, pure classes that decide money and write permission, one config per production project (Stryker mutates
one project per run):

| Config | Classes |
| --- | --- |
| `stryker-domain.yaml` | `InvoiceAmounts`, `OrderLineOrdering` |
| `stryker-application.yaml` | `MarketplaceInvoiceLinkPolicy` |
| `stryker-infrastructure.yaml` | `WritePermission`, `InvoiceLineArrangement` |

Each config runs only the pure test classes of its classes (`test-case-filter`), so no PostgreSQL is needed and a run
takes minutes (about 1.5 minutes each for Application and Domain, 12 to 15 for Infrastructure). When a new test class covers one of these classes, add it to the filter of its config.

Two parts of these files are read from the database and are covered by the PostgreSQL tests only, so they show up
here as not covered: `WriteGateSnapshot.LoadAsync` (the top of `WritePermission.cs`) and
`InvoiceLineArrangement.StoredInPreviewOrderAsync`. Leave them out when reading the score.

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

## Reading a survivor

- A real gap: add a test that states the business rule the mutant breaks (an amount, a limit, an order, a closed
  gate), not the shape of the code.
- An equivalent mutant: the changed code behaves the same for every input. Leave it; do not change production code
  to raise the score.
- A mutant that shows a real bug: stop and report it with a failing test. Invoice amounts and write permission are
  the owner's decisions.
