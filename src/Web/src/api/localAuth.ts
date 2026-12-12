import { FilesApiError, type FilesClientOptions } from './files'
import { apiRoot, isObj, isStrArr, jsonInit, requestJson, requestVoid, send } from './request'

/** Sign-in for servers running `Auth:Mode=Local` (built-in users). */
export interface LocalSession {
  token: string
  /** ISO 8601 instant. */
  expiresAt: string
  username: string
  name: string
}

const isSession = (v: unknown): v is LocalSession =>
  isObj(v) && typeof v.token === 'string' && !!v.token && typeof v.expiresAt === 'string' && typeof v.username === 'string'

const toSession = (v: LocalSession): LocalSession => ({
  token: v.token,
  expiresAt: v.expiresAt,
  username: v.username,
  name: typeof v.name === 'string' && v.name ? v.name : v.username,
})

async function errorText(res: Response, fallback: string): Promise<string> {
  try {
    const body = (await res.json()) as unknown
    if (isObj(body) && typeof body.error === 'string' && body.error) return body.error
  } catch {
    /* no JSON body */
  }
  return fallback
}

/** Anonymous. Failures carry the server's own message (wrong password, locked out, ...). */
export async function loginLocal(username: string, password: string, o: FilesClientOptions = {}): Promise<LocalSession> {
  const res = await send(
    `${apiRoot(o)}/api/auth/login`,
    { ...jsonInit('POST', { username, password }), headers: { 'Content-Type': 'application/json', Accept: 'application/json' } },
    { ...o, anonymous: true },
  )
  if (!res.ok) {
    const kind = res.status === 401 ? 'unauthorized' : 'server'
    throw new FilesApiError(kind, await errorText(res, `Sign-in failed (status ${res.status}).`), res.status)
  }
  try {
    const body = (await res.json()) as unknown
    if (isSession(body)) return toSession(body)
  } catch {
    /* fall through */
  }
  throw new FilesApiError('invalid-response', 'The server returned an unexpected response.', res.status)
}

/**
 * A new token for the holder of `token`. Anonymous on purpose (the token is sent by hand): it is what the 401 renewal
 * hook calls, so it must not trigger that hook again.
 */
export async function refreshLocal(token: string, o: FilesClientOptions = {}): Promise<LocalSession> {
  return toSession(
    await requestJson(
      `${apiRoot(o)}/api/auth/refresh`,
      { method: 'POST', headers: { Authorization: `Bearer ${token}` } },
      { ...o, anonymous: true },
      'session',
      isSession,
    ),
  )
}

/** Changes the caller's own password; returns a fresh token. */
export async function changePassword(currentPassword: string, newPassword: string, o: FilesClientOptions = {}): Promise<LocalSession> {
  return toSession(
    await requestJson(`${apiRoot(o)}/api/auth/password`, jsonInit('POST', { currentPassword, newPassword }), o, 'password', isSession),
  )
}

export interface LocalUser {
  username: string
  displayName: string | null
  roles: string[]
  disabled: boolean
  createdAt: string
  passwordChangedAt: string | null
  lastLoginAt: string | null
}

export interface CreateUserRequest {
  username: string
  password: string
  displayName?: string
  roles: string[]
}

export interface UpdateUserRequest {
  /** Absent = unchanged, "" = clear. */
  displayName?: string
  roles?: string[]
  disabled?: boolean
}

export const USERS_FORBIDDEN_MESSAGE = 'Managing users requires the config:admin role.'

export const isLocalUser = (v: unknown): v is LocalUser =>
  isObj(v) &&
  typeof v.username === 'string' &&
  (v.displayName == null || typeof v.displayName === 'string') &&
  isStrArr(v.roles) &&
  typeof v.disabled === 'boolean' &&
  typeof v.createdAt === 'string'

const normalize = (u: LocalUser): LocalUser => ({
  ...u,
  displayName: u.displayName ?? null,
  passwordChangedAt: u.passwordChangedAt ?? null,
  lastLoginAt: u.lastLoginAt ?? null,
})

const root = (o: FilesClientOptions) => `${apiRoot(o)}/api/users`
const one = (name: string, o: FilesClientOptions) => `${root(o)}/${encodeURIComponent(name)}`

export async function listUsers(o: FilesClientOptions = {}): Promise<LocalUser[]> {
  const list = await requestJson(
    root(o),
    {},
    o,
    'users',
    (v): v is LocalUser[] => Array.isArray(v) && v.every(isLocalUser),
    USERS_FORBIDDEN_MESSAGE,
  )
  return list.map(normalize)
}

export async function createUser(req: CreateUserRequest, o: FilesClientOptions = {}): Promise<LocalUser> {
  return normalize(await requestJson(root(o), jsonInit('POST', req), o, 'user', isLocalUser, USERS_FORBIDDEN_MESSAGE))
}

export async function updateUser(username: string, req: UpdateUserRequest, o: FilesClientOptions = {}): Promise<LocalUser> {
  return normalize(await requestJson(one(username, o), jsonInit('PUT', req), o, `user "${username}"`, isLocalUser, USERS_FORBIDDEN_MESSAGE))
}

/** Administrator sets a new password without the old one (204). */
export const setUserPassword = (username: string, password: string, o: FilesClientOptions = {}) =>
  requestVoid(`${one(username, o)}/password`, jsonInit('POST', { password }), o, `user "${username}"`, USERS_FORBIDDEN_MESSAGE)

export const deleteUser = (username: string, o: FilesClientOptions = {}) =>
  requestVoid(one(username, o), { method: 'DELETE' }, o, `user "${username}"`, USERS_FORBIDDEN_MESSAGE)
