/** Client side of the server's rules for new application names (`ConfigNames.IsValidNewAppName`). */
import { canWriteApp, type Grants } from '../auth/grants'

const APP_NAME = /^[A-Za-z0-9][A-Za-z0-9._-]*$/
export const MAX_APP_NAME = 100
export const APP_NAME_HINT = 'Letters, digits, ".", "_" and "-"'

/** Error message, or null when `name` can be created. */
export function validateNewAppName(name: string, existing: readonly string[], grants: Grants): string | null {
  if (!name) return 'Required'
  if (!APP_NAME.test(name) || name.includes('..')) return 'Use letters, digits, ".", "_" or "-", starting with a letter or digit'
  if (name.endsWith('.')) return 'Cannot end with "."'
  if (name.length > MAX_APP_NAME) return `At most ${MAX_APP_NAME} characters`
  if (existing.some((a) => a.toLowerCase() === name.toLowerCase())) return 'An application with this name already exists'
  if (!canWriteApp(grants, name)) return `You need write access to all environments of ${name}`
  return null
}

const ENV_NAME = /^[A-Za-z0-9][A-Za-z0-9_-]*$/

export function validateEnvironmentNames(names: readonly string[]): string | null {
  const bad = names.find((n) => !ENV_NAME.test(n) || n.toLowerCase() === 'default')
  return bad === undefined ? null : `"${bad}" is not a valid environment name`
}
