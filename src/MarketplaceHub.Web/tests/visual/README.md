# Visual and cascade checks

Three tools for changing the panel's CSS without being able to sign in to the live panel and look:

- **Visual capture** (`npm run test:visual`) renders the built panel in headless Chromium with a mocked API and a
  signed-in owner, and records the full computed style and box of every element (and of `::before`/`::after`) plus a
  full-page screenshot, for every scenario in `scenarios.mjs` at 375, 768, 1280 and 1920 px. Two captures are
  compared element by element; one CSS change reads as one line ("12x padding-top: 8px -> 10px").
- **Cascade check** (`npm run check:cascade`) is a static model of the whole cascade (selectors, specificity, layers,
  `!important`, media, load order of the shared chunk, the entry bundle, the tablet/phone sheets and each lazily loaded chunk). It
  compares a git revision with the working tree and reports every declaration that appeared or disappeared and every
  pair of competing declarations whose winner changed. It covers what the capture cannot reach: hover and focus
  states, closed windows, screens without fixtures.
- **Style snapshot** (`npm run test:styles`, `npm run compare:styles`) is the same capture reduced to what a CSS refactor must keep:
  a sorted flat file per screen state and width (`element path TAB property TAB value`, every computed property of every
  element, `::before`/`::after` where they draw, the class attribute and the box), named hover, focus, theme, picker and
  window states, at 1440, 1024 and 390 px. The comparison lists element, property and both values. See "Style snapshot" below.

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

## Style snapshot

```bash
npx vite build --logLevel warn
node tests/visual/style-snapshot.mjs --out <scratch>/before [--only settings,orders] [--widths 1440,1024,820,390] [--workers 4]
# ...change the CSS of ONE screen, build again...
node tests/visual/style-snapshot.mjs --out <scratch>/after [--dist <folder>]
node tests/visual/style-compare.mjs <scratch>/before <scratch>/after [--only settings] [--full]   # "0 differences", else exit code 1
node tests/visual/style-snapshot.mjs --stability --only settings --out <scratch>/stab   # the same build twice: must be 0 differences
node tests/visual/style-snapshot.mjs --list
```

- A screen's CSS is changed only while its snapshot before and after is identical: every `!important`, repeated class or
  moved rule is tried, the difference read, and the change that makes one is taken back. Pass `--dist` to snapshot a build in
  another folder (`vite build --outDir <folder> --emptyOutDir`), so a trial never disturbs the `dist` a running capture serves.
- `style-scenarios.mjs` lists the states (`act` opens or clicks, `hover` names the element the pointer rests on) and the
  `guard-*` scenarios, the other screens, which must not move when a selector reaches beyond its own screen. Add the states
  of the next screen BEFORE changing its CSS; a class the CSS names and no snapshot shows (compare the CSS's classes with the
  `@class` lines) is a state the check cannot see.
- When a change makes a difference, `node tests/visual/style-culprits.mjs --before <snapshots> --after <snapshots> --dist <before build> --css <the file's text before the change>[,<another>]` names the rules of the stylesheet that match the differing elements and declare the differing properties: those keep their old selector or `!important`, the rest of the change stays (a tried change is repeated until the snapshots agree).
- A scenario may name a `hover` selector, a `before(page)` set-up (a failing endpoint) and `api` overrides (empty, long and failing answers).
- Same sources of stability as the capture (frozen clock, no motion, SMIL animations stopped at their first frame, API
  mocked, other hosts refused); `--stability` proves it for the scenarios you name. Compare only snapshots made with the same
  Chromium build. Output is gzip text (about 1 MiB a snapshot).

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
node tests/visual/tip-layer.mjs --widths 1262,1024,820   # Genel Bakış breakdown is the top layer over the next section at frame 0 of the entry reveal
node tests/visual/fsr-window-layout.mjs   # Stok ve Fiyat Kontrolü window: list titles plain, rows inside their section, body scrolls
```

- Opens every opener of every route on a phone (touch taps): `[aria-haspopup]` and `[aria-expanded]` controls, the touch
  tips (variant table, order marks, metric and reason tips, report explanations), row tips and quick edits, up to `--max`
  (2) of each kind; each one first scrolled to just above the bottom dock and to 60 % and 85 % of the room above it.
- Fails when an opened layer leaves the visual viewport, runs under the dock, is clipped by an ancestor's overflow, is a
  sliver that scrolls content which would fit, is narrower than its trigger and under 180 px, widens the page, or a
  window's (or a scrolling picker's footer) button is off screen or under the dock. Controls that write, print or leave
  the page (Kaydet, Gönder, Sil, Etiket Bas...) are never pressed. About 6 minutes with 6 workers (`--workers`).

## Phone sheets check

```bash
npx vite build --logLevel warn && node tests/visual/phone-sheets.mjs --list     # every window the fixtures reach, at 402x874
node tests/visual/phone-sheets.mjs --only products,orders --shots <folder>      # + one picture per window kind
```

- Presses every opener of every route (the API is a mock, so nothing is written) and measures each **window** (a box with
  `aria-modal`; popovers, menus and the dock's own sheets are not windows). Every window is one bottom sheet on a phone
  (`phone-spacing.css`): left 0, full width, bottom at the screen's bottom edge over the dock, 14 px corners on top only, a
  grab handle, a strip of the page above it, header and footer in place, the footer's buttons 36 px high and reachable
  (two side by side and equal, a third on a row of its own above them, a lone one full width, four as 2 + 2).
- Phones are measured with the iPhone 16 Pro insets (59 px top, 34 px bottom, `Emulation.setSafeAreaInsetsOverride`) and with motion on: each window opens
  with one slide (translate only, its backdrop only fades; the first frame has the settled width, left, height and corners), a close-only footer is
  gone (the header cross closes), every sheet ends in its footer or in a body padded by 12 px + the inset, every "Filtre" (Siparişler, Ürünler,
  İadeler, Faturalar, İşlem Takibi, Hakediş, Ürün Soruları, komisyon, Promosyon) is the same bottom sheet over a dimmed, blurred page, closes on
  Escape and gives focus back, each page ends 12 px above the dock, and above 760 px the order detail keeps its full-screen box. `--top` prints
  where each sheet's top edge meets the top bar.
- Windows that need a flow the fixtures do not have (a bulk dialog behind a selection, the product editor's publish
  windows) share these classes and rules but are not measured; add the fixture or an opener to reach them.

## Layout check

```bash
npm run test:layout                                              # build, self-test, the screens x 1440/1085/375 (tables also 1920/1262) x dark/light, + 1024/800 report-only
npm run test:layout -- --only orders,returns --widths 1085 --themes dark --no-build
npm run test:layout -- --no-build --baseline                     # CI: fail only on a finding missing from layout-baseline.json
npm run test:layout -- --no-build --write-baseline               # after a fix: drop the findings that no longer occur (never adds)
npm run test:layout -- --no-build --freeze-animations            # stress: every animation clock stopped; the result must not change
npm run check:layout-allow                                       # the exceptions file: owned, no wildcards, count only goes down
```

- Every measuring tool starts Chromium through `launchChromium()` (`browser.mjs`): `--font-render-hinting=none`, so a Linux
  runner lays text out with the font's fractional advances like Windows (hinted whole-pixel advances made a 16-digit order
  number ~3 px wider on CI). The font is the panel's own Inter, served from the built `dist/fonts` (the app's font stack is
  unchanged); `settle()` and the smoke fail when the page declares Inter and no face loaded, so a runner can never measure
  in a fallback font unnoticed.
- Before measuring, `settle.mjs` waits for the fonts and runs every finite animation and transition to its end. A window
  grows from .9 and fades in over 300 ms (and keeps that motion under reduced motion), and two frames after it appeared a
  slow runner measured it at 90 % size or opacity 0: the self-test's window cases then found nothing and the K15 window
  read 10 % small (Validate, 2-6 Dec 2026). `--freeze-animations` and `--cpu-throttle 6` reproduce that machine.
- `layout-baseline.json` holds the known open findings (screen defects waiting for their fix or an owner decision); it
  only shrinks. Owner-accepted exceptions go to `layout-allow.mjs` with his dated words instead.
- Tablet widths (`tabletWidths`, 1024 and 800 px) are measured on every non-phone screen and on the pages UX-001 found
  sliding sideways; their findings are listed under "tablet (rapor)" and never fail the run.

- `layout-rules.mjs` holds the rules (K1 sideways scroll: the document, `main` and, from 1262 px up, every scroll box such as a table wrapper; the Siparişler, İadeler and Faturalar screens are also measured at 1262 px, `tableWidths` in `layout-scenarios.mjs`; K2 overflow and cut text, K3 36 px controls (36 or 44 px at
  ≤ 768 px), K4 radii 7/12/14, K5 round 16 px checkboxes, K6 one line when it fits, K9 six cards or 3+3,
  K11 column alignment, K13 health, K15 the quick edit window's stability, K16 the pager, K17 the quick edit window
  scrolls only by its body; K1 also fails when the page's own `section.content` slides sideways at any width), their
  selectors and tolerances (±1 px); `layout-scenarios.mjs` the screens.
- Each finding is one line with its measurement; `.out/layout/` gets a cut-out picture with the element framed in
  magenta, a full-page picture, `report.json` and `report.md`. A selector that finds nothing is a finding too.
- `layout-selftest.mjs` rebuilds four bugs found on the live panel inside a real page (a status ring, a table, a window,
  a table wrapper, phone buttons), plus a good and a bad sample of three rules that once judged wrongly: K3 on a
  segment control's items inside their 36 px bar (and the same class names on a bar that is not 36 px: no exemption by name), K6 on a phone sheet's three-button footer, K11 on an API Sağlığı
  card, K11 on a cell past the head's last column and on a visibility: hidden cell that keeps its column; every run fails when a rule stops catching a bad sample or fires on a good one. Fix the CSS rather than
  loosening a rule; `layout-allow.mjs` takes only the owner's dated words.

## CSS contracts

```bash
npm run test:contracts                                   # needs a build in dist/; seeded violations first, then the contracts (about 1.5 min)
node tests/visual/css-contracts.mjs --only orders-table,returns-table --no-self-test
node tests/visual/css-contracts.mjs --self-test-only
```

- The measured form of the vitest tests that read a stylesheet as text (QA-009; those tests are deleted since 13 Dec 2026): Siparişler and İadeler table widths,
  Entegrasyon Durumu table, keyboard focus ring and phone hit areas, phone strips, cargo mark size, order cards, the notification
  panel's read look, the "Şimdi eşle" window layer, the Hızlı Stok / Hızlı Fiyat window, and (css-contracts-more.mjs) the Faturalar desktop
  table, the category workbench's Panel Kategorisi picker on a phone, the variant table's 50-row box, the İadeler card İşlemler menu, the
  "N seçenek" tip, the product editor's view tabs on a direct load and the phone dock. Each contract renders the built panel and
  measures boxes, scroll widths and computed styles; its `replaces` field names the test it took over.
- Every contract has `seeded` violations: the defect the old test existed for, written back as a stylesheet on top of the real one.
  A run fails (`ÖZ-TEST`) when a seeded violation is NOT caught, the way the layout and design self-tests do. Add the seed first when
  a contract is written or loosened.
- A contract measures a consequence a person sees (the table scrolls, a line crosses its cell, a ring is thinner than 2 px), not a
  number written in a rule: a fraction that changes with the table still fitting passes, a cascade winner that changes fails. Where
  the page needs a state the fixtures lack (a very long tracking number, a read error record), the probe puts the same class or
  text the app would into the real DOM and says so in a comment.
- **Retirement rule (changed 13 Dec 2026).** The contracts run as a step of the `ui-layout` job, which is part of the gate since 11 Dec 2026. Every old
  source-text vitest test a contract replaces (`replaces` field) is deleted; the 5-consecutive-Linux-runs wait of the first version of this rule was dropped on the
  owner's order, after the contracts and their seeded violations were green locally (Windows Chromium). A contract that fails on Linux stops Validate in the open
  instead of passing silently: read its message, measure the same state on the runner's picture (`ui-layout-out` artifact), and fix the CSS or the contract.
- A contract with `known: '<reason>'` measures what the design intends but the panel does not do yet (`hit-areas-desktop`:
  `phone-spacing.css` is linked for phones only, so its `@media (min-width: 761px)` hit areas are applied by no browser). Its
  findings print as `BİLİNEN` and never fail the run; when it finds nothing the run says so and the mark comes off.
- What is NOT here, and stays a source test because it is a rule about how CSS is written and not a rendering: `has-anchors`, `universal-sibling` and
  `rr-components-has` (selector shapes that cost restyle time, not looks: a rendered box cannot show them, a timing benchmark would be flaky), `bottom-nav-motion`
  (every transition of the dock takes a `--rv-` token) and `view-tabs-measure` (its one CSS test: the active tab declares no font-size).

## Design-rule sweep

```bash
npm run test:design                                                  # build, every route x 402x874 / 1262x800 / 1920x1080 + every layer its openers open
node tests/visual/design-sweep.mjs --no-build --only orders,returns --sizes 1262x800
node tests/visual/design-sweep.mjs --no-build --no-layers            # pages only (the full sweep takes about 8 minutes with 7 workers)
node tests/visual/design-sweep.mjs --no-build --report <folder>      # + bulgular.json, page / window pictures, crops of the worst findings
npm run check:design-allow                                           # the backlog only shrinks
```

- `design-sweep.mjs` opens every route of `routes.mjs` at a phone, a laptop and a wide desktop, measures the page, then
  presses every opener (`[aria-haspopup]`, `[aria-expanded]`, quick edits, tips, and every other button outside table
  rows, one of each kind, up to `--openers` (14); controls that write, print or leave are never pressed) and measures each
  window, sheet, menu and dropdown that opens, reloading the page between two openers.
- Rules: the layout check's K rules (K3 replaced by D1) and the D rules of `design-sweep-rules.mjs`: D1 control height
  (36 px, 44 px on a phone; a compact control grown by a 44 px min-height), D2 radii of every other box, D3 font size off
  the scale or off its twins, D4 card padding, D5 gap scale, D6 overlap, D7 wrapping with room, D8 dropdown as wide as
  its field and left-aligned, D9 dead gap in a card, D10 window narrower than its content, D11 phone tap targets
  (28 px), D12 Title Case (Turkish casing), D13 a layer off screen or under the dock. The scales at the top of
  `design-sweep-rules.mjs` are the panel's own (6 Dec 2026); change them only with the design.
- Every finding of a size, radius, font, padding or gap names the declaration that sets it (`file:line selector { … }`),
  found with the static cascade of `cascade.mjs` matched against the element inside the page.
- `design-selftest.mjs` is the sweep's own test (run first by every sweep; `--self-test-only` runs it alone,
  `--no-self-test` skips it): a good and a bad sample of D3 (font-size: 0 is not a size), D9 (a workbench's side column is
  not a card) and D12 (a reply template's name is the owner's text); the sweep fails when a rule misses a bad sample or
  fires on a good one.
- `design-sweep-allow.mjs` is the page packages' backlog: one key per rule, route, width, page or layer and element,
  written by `--write-allow` (full sweep only). A finding outside it fails the run; the list and its baseline
  (`scripts/design-sweep-allow-baseline.json`) may only shrink. Fix the CSS, then write the list again.

## Cascade check

`cascade-allow.json` holds the few pairs the static model reports as a changed winner although no element carries both sides' classes; each entry names the pair (`--print-keys` writes the keys), the reason and the style-snapshot evidence, and is consulted only when that pair shows up in the compared change.

```bash
npm run check:cascade                       # HEAD vs working tree
npm run check:cascade -- --base origin/main # any revision
npm run check:cascade -- --base A --head B  # two revisions, no checkout (CI: a main push compares with the main tip before it)
npm run check:cascade -- --strict           # also fail on a rule that restyles an existing one and on a removal nobody replaced
```

Only a changed winner fails the run (exit 1): two rules that can match one element and whose order, layer or specificity
now decides the other way. Everything else is sorted by `cascade-report.mjs` and listed or counted: an added rule on a class
no source mentioned before (markup and rule arrive together), a removed rule that is set again on another selector, one that
always lost, one that can never match. A rule that restyles an existing one is listed with the rule it now beats. A pair is
also dropped when its markup cannot meet: a rule that needs an ancestor class never reaches an element whose classes share
no source file with that ancestor class. Element types come from the TSX, including template-literal classes
(`rv-box${open ? ' is-open' : ''}`). `cascade-report.test.mjs` proves a real winner change (load order, layer) is still
caught and the harmless cases are not.

Two declarations compete when their properties overlap (shorthands and longhands, logical and physical sides) and
their selectors may match one element (their rightmost compounds share a class, or one has no class and their element
types do not exclude each other); the model is deliberately conservative. Order between two different lazily loaded
chunks is unknown (it depends on which screen opens first); a pair whose order was already unknown and stays the
same unknown is not reported. Inline `style` attributes are outside the model: dropping an `!important` on a
property the code also sets inline needs a manual check.

The load order of the first-load sheets is derived from the import graph of `main.tsx` (`loadGroups`): the shared chunk's
sheet (`rr-components`, linked first), the entry's sheet (`layer-order.css`, the stylesheets of the eager modules such as
`App`, then `app.css`), then the `?url` phone and tablet sheets with the media queries written in `main.tsx`.
`cascade-load-order.test.mjs` builds the panel in memory (`cascade-build-facts.mjs`) and fails when the stylesheets
`dist/index.html` links (order, media queries, files inside each) differ from the model, or a lazy chunk bundles a group's
files in another order. If the bundler splits another chunk off the entry, change `SHARED_ENTRY` in `cascade.mjs`.

## CSS coverage (local tool)

```bash
npm run build && npm run check:css-coverage -- --out <scratch>/coverage.md [--chunks '^(MappingPages|shared)-'] [--only '^map-'] [--widths 1440,768,375]
```

Chromium CSS coverage over the style scenarios (hover, focus, theme and open-window states included): the report lists the rules of the
chosen built stylesheets that no scenario ever matched, with their size. It is a list of CANDIDATES for dead CSS, not a proof: a state
without a scenario hides live rules. A selector is deleted only with all three proofs: no scenario matches it, no source file mentions
its class (`remove-dead-rules.mjs`, also runtime-built names) and no test does. Not part of CI; a run takes about 15-25 minutes.

## Not in CI

Neither check is a CI gate: both compare against a baseline taken from the base revision (two builds), the capture
needs a Chromium download on the runner, and a difference is a question for a person ("is this the intended
change?"), not a pass/fail fact. Run both locally before a stylesheet change.
