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
  states, closed windows, screens without fixtures. Two declarations compete unless something proves they never meet
  on one element at one moment: their media ranges (`cascade-selector.mjs`), their subjects (`:is()` read branch by
  branch, ids, attribute values, exclusive states, a `:not()` the other side fulfils, pseudo-elements), or the element
  types and element expressions the TSX gives each class (`cascade-markup.mjs`: every source of a class's text is
  followed to the className it lands on, per caller of a component; one source it cannot follow leaves the class
  unknown, and an unknown class meets every element and every other class). Two different classes compete unless no
  element expression can carry both. `npm run check:cascade-oracle` (`--only <scenario prefixes>`, `--widths 390`; the
  full run is about 70 min and needs a fresh `npm run build`) checks the markup facts on every element of every
  style-snapshot screen and width (each class on an allowed tag, never a dead class, every two classes of one element
  allowed together) and every selector pair called apart by them; it must report 0 contradictions after a change to
  `cascade-markup.mjs`. `classElementTypes(...).why(name)` tells why a class is unknown. The full run also runs in CI, report only:
  `.github/workflows/cascade-oracle.yml` every Sunday and on a push that changes `tests/visual/cascade*.mjs`, one runner per
  width; contradictions show as a warning and a table on the run summary, the JSON report is the `cascade-oracle-<width>` artifact.
  `cascade-allow.json` approves pairs the model reports but the screens proved harmless. It holds **rules**, not pairs: one
  rule per verified layer move (the declarations of one stylesheet that went from one layer into another in one commit,
  pinned by their number and a fingerprint, with the style-snapshot evidence), and a short list of single pairs that
  only shrinks. A rule approves a pair only in a comparison that moves exactly its declarations and only when nothing but
  that layer changed on either side; a further move in the file, an `!important` flip, a reorder or an edited value is
  reported. After layering a stylesheet and comparing its snapshots, `node tests/visual/cascade-check.mjs --base <rev>
  --print-rules` writes the rule to add (fill in id, commit, what, why, verified). `rules` in `cascade-allow-baseline.json`
  caps the OPEN rules only, the ones main does not hold yet with their move; a rule settles once it and its commit are on
  main. `cascade-allow.test.mjs` guards the file's shape, the baseline and what a rule may approve.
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
  An unknown `--only` name or an unusable width stops it (exit 2); a page that does not come up is opened once more and logged,
  and the closing line counts and names the pages opened again.
- `npm run check:visual-fixtures` (in `check:fast` and Validate's frontend job, no browser) fails when the panel calls a GET
  endpoint with a literal path that no fixture answers, and names the module the answer belongs in (`fixture-coverage.mjs`;
  older gaps in `fixture-gaps.json`, which only shrinks). `smoke.mjs`, `layout.mjs` and `design-sweep.mjs` leave such an
  endpoint to that check and report any other missing fixture (a path built at run time) once per endpoint.
- `installApiMock` (`api-mock.mjs`) opens a signed-in page with the panel's session hint, as a reload does, so the page's code is
  loaded ahead (`preloadRoute`) and the page is not mounted again under an act. Set the page's clock before calling it.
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
  the page (Kaydet, Gönder, Sil, Etiket Bas...) are never pressed. An opener that shows nothing within 3 s, twice, fails too
  (here, in the phone sheets check and in the design sweep, rule D0), as does one whose press or measurement throws (the design sweep tries it once more on a fresh page first); one that lies under something else (a window, a sticky bar) is not judged but listed at the end. About 6 minutes with 6 workers (`--workers`).

- Both phone checks press only on a page that has finished drawing (`settle.mjs` `waitForStill`: no element added or removed for 500 ms,
  the main thread idle), and measure only once the promised layer is there and nothing on the page moves (`waitForLayerAtRest`). An opener
  that fails is pressed once more on a fresh page; then the failure says what happened: `did not open (pressed twice, 3 s each)`, `the page drew
  parts of itself while it opened, twice` or `the page is still drawing after 20000 ms`. Whatever a layer leaves open costs a fresh page
  before the next press. `--slow 6` slows the page's thread as a busy runner does: use it to bring back a failure seen only on CI.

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
  windows) share these classes and rules but are not measured; add the fixture or an opener to reach them. Six windows rebuilt
  from the real classes (the check's own test) are measured on every run, the desktop order detail when `orders` is among the routes.

## Layout check

```bash
npm run test:layout                                              # build, self-test, the screens x 1440/1085/375 (tables also 1920/1262) x dark/light, + 1024/800 (tablet, gating)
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
  sliding sideways; since 14 Dec 2026 their findings gate like every other width (baseline and allow-list as below).

`npm run check:layer-states` (`tests/visual/layer-states.mjs`) guards the other half of layering: a rule in an `@layer` always loses to an
unlayered one, whatever the specificity. It lists every layered rule that the unlayered base rule of the same element, in its own stylesheet
or in a shared one (rr-components, the filter-bar design step, the value picker), beats although it would win unlayered, with a state or
other override in its selector (hover, focus, open, `.is-*`, `:has()`). 19 Dec 2026: reports.css had gone into `@layer features` with its
`.reports-hover-tip { opacity: 0 }` left unlayered, so no explanation card opened on the live panel; the style snapshot saw only the closed
state, and the cascade check's rule `layer-reports` had approved the flipped pairs in bulk. The fix is to leave the state rule unlayered
(next to its base), not to approve the pair; `layer-states-allow.json` holds only pairs that cannot meet, with the reason.
