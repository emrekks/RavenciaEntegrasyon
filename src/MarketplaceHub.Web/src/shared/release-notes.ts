declare const __RV_RELEASE_NOTE_IDS__: readonly string[] | undefined

/** The newest notes this build was built with (scripts/release-notes.mjs); empty under the test runner, which has no build. */
export const knownReleaseNoteIds: readonly string[] = typeof __RV_RELEASE_NOTE_IDS__ === 'undefined' ? [] : __RV_RELEASE_NOTE_IDS__
