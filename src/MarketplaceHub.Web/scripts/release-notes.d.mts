import type { Plugin } from 'vite'

export type ReleaseNote = { id: string; date: string; lines: string[] }
export type ReleaseNoteFile = { name: string; text: string }
export const keptReleaseNotes: number
export const releaseNoteLineLimit: number
export function characterCount(line: string): number
export function releaseNoteProblems(files: ReleaseNoteFile[]): string[]
export function collectReleaseNotes(files: ReleaseNoteFile[]): ReleaseNote[]
export function readReleaseNoteFiles(folder?: string): ReleaseNoteFile[]
export function readReleaseNotes(folder?: string): ReleaseNote[]
export function releaseNotesPlugin(folder?: string): Plugin
