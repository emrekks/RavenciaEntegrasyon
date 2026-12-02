// The marker every fixture module carries. scripts/check-no-test-code.mjs fails the build check when this string (or the
// mock's own code) turns up in dist/, so fixture data can never ship inside the panel.
export const FIXTURE_SENTINEL = 'rv-visual-fixture-7f3a'
