import type { Plugin } from 'vite'

export type ReleaseNote = { id: string; date: string; lines: string[] }
export type ReleaseHistoryNote = ReleaseNote & { category: string; kind: string; title: string; details: string[] }
export type ReleaseNoteFile = { name: string; text: string }
export const keptReleaseNotes: number
export const releaseNoteLineLimit: number
export const releaseNoteTitleLimit: number
export const detailedNotesSince: string
export const releaseNoteCategories: string[]
export const releaseNoteKinds: string[]
export function parseReleaseNote(text: string): { category?: string; kind?: string; title?: string; lines: string[]; details: string[] }
export function collectReleaseHistory(files: ReleaseNoteFile[]): ReleaseHistoryNote[]
export function characterCount(line: string): number
export function releaseNoteProblems(files: ReleaseNoteFile[]): string[]
export function collectReleaseNotes(files: ReleaseNoteFile[]): ReleaseNote[]
export function readReleaseNoteFiles(folder?: string): ReleaseNoteFile[]
export function readReleaseNotes(folder?: string): ReleaseNote[]
export function releaseNotesPlugin(folder?: string): Plugin
