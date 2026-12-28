import type { Plugin } from 'vite'

export type ReleaseHistoryNote = { id: string; date: string; lines: string[]; category: string; kind: string; title: string; time?: string; at?: string; details: string[] }
export type ReleaseNoteFile = { name: string; text: string }
export const keptReleaseNotes: number
export const releaseNoteLineLimit: number
export const releaseNoteTitleLimit: number
export const detailedNotesSince: string
export const releaseNoteCategories: string[]
export const releaseNoteKinds: string[]
export const releaseNoteAudiences: string[]
export function parseReleaseNote(text: string): { category?: string; kind?: string; title?: string; audience?: string; time?: string; lines: string[]; details: string[] }
export function collectReleaseHistory(files: ReleaseNoteFile[], times?: Record<string, string>): ReleaseHistoryNote[]
export function readReleaseNoteTimes(folder?: string): Record<string, string>
export function characterCount(line: string): number
export function releaseNoteProblems(files: ReleaseNoteFile[]): string[]
export function isForEveryone(file: ReleaseNoteFile): boolean
export function newestReleaseNoteDays(files: ReleaseNoteFile[]): string[]
export function readReleaseNoteFiles(folder?: string): ReleaseNoteFile[]
export function releaseNotesPlugin(folder?: string): Plugin
