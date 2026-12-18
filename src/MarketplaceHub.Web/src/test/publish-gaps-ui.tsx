import { act, type ReactNode } from 'react'
import { ToastStackContext, type ToastStackApi } from '../shared/components/toast-stack-context'

// The bulk publish window's "Eksikleri Gider" as its tests press it: the toasts it showed, a store or "Ürün Bilgileri" on the left, a
// step by its name, its parts and its own buttons.
export const toasts: string[] = []
const stack: ToastStackApi = { show: toast => { toasts.push(toast.message) }, dismiss: () => undefined, dismissKey: () => undefined, dismissWhere: () => undefined }
export const WithToasts = ({ children }: { children: ReactNode }) => <ToastStackContext.Provider value={stack}>{children}</ToastStackContext.Provider>

export const panel = () => document.querySelector('.publish-gaps')!
export const foot = () => document.querySelector('.bulk-publish-foot')!
export const buttonIn = (root: ParentNode, text: string) => [...root.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)!
export const sideItems = () => [...panel().querySelectorAll<HTMLButtonElement>('.pg-side-item')]
export const sideLabels = () => sideItems().map(item => item.getAttribute('aria-label'))
export const side = (name: string) => sideItems().find(item => item.querySelector('b')!.textContent === name)!
export const selectSide = (name: string) => act(() => side(name).click())
export const stepTitles = () => [...panel().querySelectorAll('.pg-step-title > b')].map(item => item.textContent)
export const step = (title: string) => [...panel().querySelectorAll<HTMLElement>('.pg-step')].find(item => item.querySelector('.pg-step-title > b')!.textContent === title)!
export const stepHead = (title: string) => step(title).querySelector<HTMLButtonElement>('.pg-step-head')!
export const stepNote = (title: string) => step(title).querySelector('.pg-step-title > small')?.textContent ?? ''
export const stepState = (title: string) => [...step(title).classList].find(name => /^is-(done|open|locked|reading)$/.test(name))
export const headNote = () => panel().querySelector('.pg-main-note')!.textContent
export const footLine = () => foot().querySelector('.pg-foot-line')!.textContent
