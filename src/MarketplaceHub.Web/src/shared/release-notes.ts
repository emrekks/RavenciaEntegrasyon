/** The days of the newest notes, one entry a note: every note, and the ones for everyone. Never a note's name: the bundle is read without a session. */
export type BuiltReleaseDays = { owner: readonly string[]; everyone: readonly string[] }
declare const __RV_RELEASE_NOTE_DAYS__: BuiltReleaseDays | undefined

/** What this build was built with (scripts/release-notes.mjs); empty under the test runner, which has no build. */
export const builtReleaseDays: BuiltReleaseDays = typeof __RV_RELEASE_NOTE_DAYS__ === 'undefined' ? { owner: [], everyone: [] } : __RV_RELEASE_NOTE_DAYS__
