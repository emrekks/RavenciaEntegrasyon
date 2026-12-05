# Visual and cascade checks

Two tools for changing the panel's CSS without being able to sign in to the live panel and look:

- **Visual capture** (`npm run test:visual`) renders the built panel in headless Chromium with a mocked API and a
  signed-in owner, and records the full computed style and box of every element (and of `::before`/`::after`) plus a
  full-page screenshot, for every scenario in `scenarios.mjs` at 375, 768, 1280 and 1920 px. Two captures are
  compared element by element; one CSS change reads as one line ("12x padding-top: 8px -> 10px").
- **Cascade check** (`npm run check:cascade`) is a static model of the whole cascade (selectors, specificity, layers,
  `!important`, media, load order of the main bundle, the tablet/phone sheets and each lazily loaded chunk). It
  compares a git revision with the working tree and reports every declaration that appeared or disappeared and every
  pair of competing declarations whose winner changed. It covers what the capture cannot reach: hover and focus
  states, closed windows, screens without fixtures.

A refactor (moving rules between files or layers, merging duplicate selectors, dropping `!important`) ships only
when both are empty. A fix ships when both show only the intended elements.

## Visual capture

```bash
npm run test:visual -- --update      # on the commit you start from: build + write the baseline (tests/visual/.out/baseline)
# ...change CSS...
npm run test:visual                  # build + capture + compare with the baseline; exit code 1 when anything differs
npm run test:visual -- --no-build --only orders,returns --widths 375,1280
```

Lower level: `node tests/visual/capture.mjs --dist <built folder> --out <folder>` and
`node tests/visual/diff.mjs <baseline folder> <current folder>`.

- `fixtures.mjs` and `fixtures/*.mjs` hold the mocked API data (shell, sales, catalog, back office). Every request a
  scenario makes must be answered by a fixture; the capture lists the ones that fell through to the empty default.
- The clock is frozen at 2026-10-20 09:30 Istanbul, animations and transitions are off, lazy images are loaded,
  requests to other hosts are refused and the pointer leaves the page before the snapshot, so two captures of the
  same build are identical (checked: 54 of 54 captures, styles and pixels).
- The browser is Playwright's Chromium (`npx playwright install chromium`), else the newest one in the Playwright
  cache, else `PLAYWRIGHT_CHROMIUM_EXECUTABLE`. Compare only captures made with the same browser build.
- A full run (15 scenarios, 54 captures) takes about 45 s with 4 workers, plus the build.
- On a busy machine a tall full-page screenshot can catch a re-render (identical styles, different pixels). Capture
  that one again (`--only <scenario> --widths <width>`) before reading anything into it; a capture whose signed-in
  shell did not render is retried automatically.

## Smoke check and screenshots

```bash
npm run test:smoke                                   # build + open every route of routes.mjs against the mocks (1280 and 375 px)
node tests/visual/smoke.mjs --only reports-profit --widths 820   # no build, one route, another width
node tests/visual/shots.mjs --out <folder> --prefix tablet --widths 769,820,1024 --themes dark,light --only orders,reports
```

- `smoke.mjs` fails when a route shows the error screen, throws, logs a console error, renders nothing or asks for an API
  path no fixture answers (the empty default hides a shape a page no longer accepts, as "e is not iterable" on Genel Bakış
  did when the dashboard's answer changed). Add a route to `routes.mjs` with every new screen or tab; add the fixture the
  failure names (shape from `src/shared/api/generated/api-types.ts`).
- `shots.mjs` writes `<prefix>-<screen>-<width>-<theme>.png` of the routes in `routes.mjs` (frozen clock, light/dark through the
  saved theme).
- Fixtures: `fixtures/monitoring.mjs` (overview and İşlem Takibi logs), `fixtures/reports.mjs` (Raporlar; its data is
  `report-sales.mjs` and `report-more.mjs`, shared with `.claude/skills/reports-design/serve.mjs`).

## Phone layers check

```bash
npx vite build --logLevel warn && node tests/visual/phone-layers.mjs        # every route of routes.mjs at 402x874 and 375x812
node tests/visual/phone-layers.mjs --only products,questions --positions low --json <file>
node tests/visual/phone-layers.mjs --desktop 1280x800 --only products --json <file>   # the same openers with a mouse: rects to compare
```

- Opens every opener of every route on a phone (touch taps): `[aria-haspopup]` and `[aria-expanded]` controls, the touch
  tips (variant table, order marks, metric and reason tips, report explanations), row tips and quick edits, up to `--max`
  (2) of each kind; each one first scrolled to just above the bottom dock and to 60 % and 85 % of the room above it.
- Fails when an opened layer leaves the visual viewport, runs under the dock, is clipped by an ancestor's overflow, is a
  sliver that scrolls content which would fit, is narrower than its trigger and under 180 px, widens the page, or a
  window's (or a scrolling picker's footer) button is off screen or under the dock. Controls that write, print or leave
  the page (Kaydet, Gönder, Sil, Etiket Bas...) are never pressed. About 6 minutes with 6 workers (`--workers`).

## Layout check

```bash
npm run test:layout                                              # build, self-test, 7 screens x 1440/1085/375 x dark/light
npm run test:layout -- --only orders,returns --widths 1085 --themes dark --no-build
npm run check:layout-allow                                       # the exceptions file: owned, no wildcards, count only goes down
```

- `layout-rules.mjs` holds the rules (K1 sideways scroll: the document, `main` and, from 1262 px up, every scroll box such as a table wrapper; the Siparişler, İadeler and Faturalar screens are also measured at 1262 px, `tableWidths` in `layout-scenarios.mjs`; K2 overflow and cut text, K3 36 px controls (36 or 44 px at
  ≤ 768 px), K4 radii 7/12/14, K5 round 16 px checkboxes, K6 one line when it fits, K9 six cards or 3+3,
  K11 column alignment, K13 health), their selectors and tolerances (±1 px); `layout-scenarios.mjs` the screens.
- Each finding is one line with its measurement; `.out/layout/` gets a cut-out picture with the element framed in
  magenta, a full-page picture, `report.json` and `report.md`. A selector that finds nothing is a finding too.
- `layout-selftest.mjs` rebuilds four bugs found on the live panel inside a real page; every run fails when a rule
  stops catching one. Fix the CSS rather than loosening a rule; `layout-allow.mjs` takes only the owner's dated words.

## Cascade check

```bash
npm run check:cascade                       # HEAD vs working tree
npm run check:cascade -- --base origin/main # any revision
```

Two declarations compete when their properties overlap (shorthands and longhands, logical and physical sides) and
their selectors may match one element (their rightmost compounds share a class, or one has no class and their element
types do not exclude each other); the model is deliberately conservative. Order between two different lazily loaded
chunks is unknown (it depends on which screen opens first); a pair whose order was already unknown and stays the
same unknown is not reported. Inline `style` attributes are outside the model: dropping an `!important` on a
property the code also sets inline needs a manual check.

## Not in CI

Neither check is a CI gate: both compare against a baseline taken from the base revision (two builds), the capture
needs a Chromium download on the runner, and a difference is a question for a person ("is this the intended
change?"), not a pass/fail fact. Run both locally before a stylesheet change.
