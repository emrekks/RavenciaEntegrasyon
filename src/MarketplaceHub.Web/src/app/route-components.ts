import { createElement, type ComponentType } from 'react'
import { lazyPage } from '../shared/lazy-page'
import { PageSkeleton, type PageSkeletonKind } from './PageSkeleton'

// Every screen of the shell loads its own module as its own chunk. A reload asks for the chunk of the address it opens at
// once (preloadRoute, main.tsx), alongside the sign-in check; while it is still on the way that screen draws its skeleton.
// eslint-disable-next-line @typescript-eslint/no-explicit-any -- same constraint as React.lazy
const page = <T extends ComponentType<any>>(loader: () => Promise<{ default: T }>, kind: PageSkeletonKind = 'plain') => lazyPage(loader, { waiting: createElement(PageSkeleton, { kind }) })

export const Dashboard = page(() => import('../features/dashboard/DashboardPage').then(module => ({ default: module.DashboardPage })), 'dashboard')
export const SystemSettingsPage = page(() => import('../features/settings/SystemSettingsPage').then(module => ({ default: module.SystemSettingsPage })))
export const GoogleDriveCallbackPage = page(() => import('../features/settings/GoogleDriveCallbackPage').then(module => ({ default: module.GoogleDriveCallbackPage })))

// Catalog: product list, product editor.
export const NewProductPage = page(() => import('../features/catalog/product-editor/ProductEditorPages').then(module => ({ default: module.NewProductPage })))
export const ProductDetailPage = page(() => import('../features/catalog/product-editor/ProductEditorPages').then(module => ({ default: module.ProductDetailPage })))
export const ProductsPage = page(() => import('../features/catalog/products/ProductsPage').then(module => ({ default: module.ProductsPage })), 'products')

// Marketplace: orders, shipments, returns, integrations, mappings.
export const IntegrationDetailRedirect = page(() => import('../features/marketplace/integrations/IntegrationPages').then(module => ({ default: module.IntegrationDetailRedirect })))
export const IntegrationsPage = page(() => import('../features/marketplace/integrations/IntegrationPages').then(module => ({ default: module.IntegrationsPage })))
export const MappingPage = page(() => import('../features/marketplace/mappings/MappingPages').then(module => ({ default: module.MappingPage })))
export const OrdersPage = page(() => import('../features/marketplace/orders/OrdersPage').then(module => ({ default: module.OrdersPage })), 'orders')
export const UnreadableOrdersPage = page(() => import('../features/marketplace/orders/UnreadableOrdersPage').then(module => ({ default: module.UnreadableOrdersPage })))
export const UnreadableReturnsPage = page(() => import('../features/marketplace/returns/UnreadableReturnsPage').then(module => ({ default: module.UnreadableReturnsPage })))
export const ReturnDetailPage = page(() => import('../features/marketplace/returns/ReturnPages').then(module => ({ default: module.ReturnDetailPage })))
export const ReturnsPage = page(() => import('../features/marketplace/returns/ReturnPages').then(module => ({ default: module.ReturnsPage })), 'list')
export const ShipmentDetailPage = page(() => import('../features/marketplace/orders/ShipmentPages').then(module => ({ default: module.ShipmentDetailPage })))

export const InvoiceDetailPage = page(() => import('../features/invoicing').then(module => ({ default: module.InvoiceDetailPage })))
export const InvoicesPage = page(() => import('../features/invoicing').then(module => ({ default: module.InvoicesPage })), 'list')
export const ReportsPage = page(() => import('../features/reports/ReportsPage').then(module => ({ default: module.ReportsPage })), 'reports')
export const PromotionsPage = page(() => import('../features/promotions/PromotionsPage').then(module => ({ default: module.PromotionsPage })))
export const JobsPage = page(() => import('../features/operations').then(module => ({ default: module.JobsPage })))
export const QuestionsPage = page(() => import('../features/questions').then(module => ({ default: module.QuestionsPage })))
// Admin Paneli: its pages, and its Bildirimler beside the window of its bell (App.tsx).
export const PlatformPage = page(() => import('../features/platform/PlatformPage').then(module => ({ default: module.PlatformPage })))
export const AdminNoticesPage = page(() => import('./AdminNotices').then(module => ({ default: module.AdminNoticesPage })))

// The screen each address opens (the same paths as App.tsx's routes; the first match wins); "/" and unknown paths go to Genel Bakış.
const routePages: Array<[RegExp, { preload: () => Promise<void> }]> = [
  [/^\/(dashboard)?$/, Dashboard], [/^\/products$/, ProductsPage], [/^\/products\/new$/, NewProductPage], [/^\/products\/[^/]+$/, ProductDetailPage],
  [/^\/integrations$/, IntegrationsPage], [/^\/integrations\/[^/]+$/, IntegrationDetailRedirect],
  [/^\/mappings\/categories$/, MappingPage], [/^\/questions$/, QuestionsPage], [/^\/orders$/, OrdersPage], [/^\/orders\/unreadable$/, UnreadableOrdersPage],
  [/^\/returns$/, ReturnsPage], [/^\/returns\/unreadable$/, UnreadableReturnsPage], [/^\/returns\/[^/]+$/, ReturnDetailPage], [/^\/shipments\/[^/]+$/, ShipmentDetailPage],
  [/^\/invoices$/, InvoicesPage], [/^\/invoices\/[^/]+$/, InvoiceDetailPage], [/^\/reports$/, ReportsPage], [/^\/promotions$/, PromotionsPage], [/^\/jobs$/, JobsPage],
  [/^\/settings$/, SystemSettingsPage], [/^\/settings\/google-drive-callback$/, GoogleDriveCallbackPage], [/^\/admin\/bildirimler$/, AdminNoticesPage], [/^\/admin(\/|$)/, PlatformPage],
]

/** Starts loading the code of the screen `pathname` opens (a reload of that address), before the sign-in check answers. */
export function preloadRoute(pathname: string) {
  const path = pathname.length > 1 ? pathname.replace(/\/+$/, '') : pathname
  void routePages.find(([pattern]) => pattern.test(path))?.[1].preload()
}
