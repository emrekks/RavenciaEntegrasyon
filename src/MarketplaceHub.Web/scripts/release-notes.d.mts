import type { Plugin } from 'vite'

export type ReleaseNote = { id: string; date: string; lines: string[] }
export const keptReleaseNotes: number
export const releaseNoteLineLimit: number
export function collectReleaseNotes(files: { name: string; text: string }[]): ReleaseNote[]
export function readReleaseNotes(folder?: string): ReleaseNote[]
export function releaseNotesPlugin(folder?: string): Plugin
