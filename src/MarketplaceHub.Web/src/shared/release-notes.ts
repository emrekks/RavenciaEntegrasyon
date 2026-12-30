declare const __RV_RELEASE_NOTE_DAYS__: readonly string[] | undefined

/** The days of the newest notes this build was built with, one entry a note (scripts/release-notes.mjs); never a note's name, the bundle is
 *  read without a session. Empty under the test runner, which has no build. */
export const builtReleaseDays: readonly string[] = typeof __RV_RELEASE_NOTE_DAYS__ === 'undefined' ? [] : __RV_RELEASE_NOTE_DAYS__
