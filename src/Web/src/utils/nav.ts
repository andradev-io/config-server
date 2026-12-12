import type { AuthMode } from '../auth/api'
import type { Permissions } from '../auth/roles'

export type ViewId =
  | 'overview'
  | 'view'
  | 'compare'
  | 'editor'
  | 'environments'
  | 'variables'
  | 'overrides'
  | 'keys'
  | 'access'
  | 'users'
export type NavGroupId = 'configuration' | 'management' | 'access'

export interface NavItem {
  id: ViewId
  title: string
  icon: string
  /** null = top-level entry (no group heading). */
  group: NavGroupId | null
  /** Permission needed to see the entry; absent = everyone who can sign in. */
  requires?: keyof Permissions
  /** Shown only when the server runs in this auth mode; absent = every mode. */
  onlyMode?: AuthMode
  /** Hidden when the server runs in this auth mode. */
  exceptMode?: AuthMode
}

export interface NavGroup {
  id: NavGroupId
  title: string
}

export interface NavSection {
  group: NavGroup | null
  items: NavItem[]
}

export const DEFAULT_VIEW: ViewId = 'overview'

export const NAV_GROUPS: readonly NavGroup[] = [
  { id: 'configuration', title: 'Configuration' },
  { id: 'management', title: 'Management' },
  { id: 'access', title: 'Access' },
]

export const NAV_ITEMS: readonly NavItem[] = [
  { id: 'overview', title: 'Overview', icon: 'mdi-view-dashboard-outline', group: null },
  { id: 'view', title: 'View', icon: 'mdi-file-eye-outline', group: 'configuration' },
  { id: 'compare', title: 'Compare', icon: 'mdi-compare-horizontal', group: 'configuration' },
  { id: 'editor', title: 'Editor', icon: 'mdi-file-code-outline', group: 'configuration' },
  { id: 'environments', title: 'Environments', icon: 'mdi-layers-outline', group: 'management' },
  { id: 'variables', title: 'Variables', icon: 'mdi-variable', group: 'management' },
  { id: 'overrides', title: 'Overrides', icon: 'mdi-table-edit', group: 'management' },
  { id: 'keys', title: 'API Keys', icon: 'mdi-key-chain-variant', group: 'access', requires: 'admin' },
  { id: 'access', title: 'Access', icon: 'mdi-account-key-outline', group: 'access', requires: 'admin', exceptMode: 'local' },
  { id: 'users', title: 'Users', icon: 'mdi-account-multiple-outline', group: 'access', requires: 'admin', onlyMode: 'local' },
]

export const isViewAllowed = (id: ViewId, p: Permissions, mode?: AuthMode): boolean => {
  const item = NAV_ITEMS.find((i) => i.id === id)
  return !!item && (!item.requires || p[item.requires]) && (!item.onlyMode || item.onlyMode === mode) && (!item.exceptMode || item.exceptMode !== mode)
}

export const visibleNavItems = (p: Permissions, mode?: AuthMode): NavItem[] => NAV_ITEMS.filter((i) => isViewAllowed(i.id, p, mode))

/** Entries grouped for the drawer: top-level entries first, then each group in order; empty groups are dropped. */
export function navSections(p: Permissions, mode?: AuthMode): NavSection[] {
  const items = visibleNavItems(p, mode)
  const sections: NavSection[] = []
  const top = items.filter((i) => i.group === null)
  if (top.length) sections.push({ group: null, items: top })
  for (const g of NAV_GROUPS) {
    const inGroup = items.filter((i) => i.group === g.id)
    if (inGroup.length) sections.push({ group: g, items: inGroup })
  }
  return sections
}

/** The view to show: the requested one when allowed, otherwise the default. */
export const allowedView = (id: ViewId, p: Permissions, mode?: AuthMode): ViewId => (isViewAllowed(id, p, mode) ? id : DEFAULT_VIEW)

export const viewTitle = (id: ViewId): string => NAV_ITEMS.find((i) => i.id === id)?.title ?? ''
