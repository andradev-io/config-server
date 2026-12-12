import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { authState, initAuth, loginWithPassword, logout, permissions, resetAuthForTests } from './session'

const res = (status: number, body?: unknown) => new Response(body === undefined ? null : JSON.stringify(body), { status })
const INFO = { mode: 'local', oidc: null, apiKeys: true }
const ME = { name: 'Administrator', username: 'admin', roles: ['config:admin'], via: 'local', grants: [{ permission: 'admin', app: '*', environment: '*' }] }
const SESSION = () => ({ token: 'tok-1', expiresAt: new Date(Date.now() + 3_600_000).toISOString(), username: 'admin', name: 'Administrator' })

function stubFetch(routes: Record<string, (init?: RequestInit) => Response>) {
  const f = vi.fn(async (url: string, init?: RequestInit) => {
    const hit = Object.entries(routes).find(([path]) => url.endsWith(path))
    if (!hit) throw new Error(`unexpected ${url}`)
    return hit[1](init)
  })
  vi.stubGlobal('fetch', f)
  return f
}

function memoryStorage(): Storage {
  const data = new Map<string, string>()
  return {
    get length() {
      return data.size
    },
    clear: () => data.clear(),
    getItem: (k) => data.get(k) ?? null,
    key: (i) => [...data.keys()][i] ?? null,
    removeItem: (k) => void data.delete(k),
    setItem: (k, v) => void data.set(k, String(v)),
  }
}

beforeEach(() => vi.stubGlobal('sessionStorage', memoryStorage()))
afterEach(() => {
  vi.unstubAllGlobals()
  resetAuthForTests()
})

describe('local mode', () => {
  it('starts on the sign-in screen without a stored session', async () => {
    stubFetch({ '/api/auth/info': () => res(200, INFO) })
    await initAuth()
    expect(authState.mode).toBe('local')
    expect(authState.status).toBe('unauthenticated')
  })

  it('signs in, sends the token and keeps it for the tab', async () => {
    const f = stubFetch({
      '/api/auth/info': () => res(200, INFO),
      '/api/auth/login': () => res(200, SESSION()),
      '/api/auth/me': () => res(200, ME),
    })
    await initAuth()
    expect(await loginWithPassword(' admin ', 'a long password')).toBeNull()
    expect(authState.status).toBe('authenticated')
    expect(permissions.value.admin).toBe(true)

    const login = f.mock.calls.find(([u]) => String(u).endsWith('/api/auth/login'))!
    expect(JSON.parse(String(login[1]?.body))).toEqual({ username: 'admin', password: 'a long password' })
    const me = f.mock.calls.find(([u]) => String(u).endsWith('/api/auth/me'))!
    expect(new Headers(me[1]?.headers).get('Authorization')).toBe('Bearer tok-1')

    // a reload restores the session from sessionStorage
    resetAuthForTestsKeepStorage()
    await initAuth()
    expect(authState.status).toBe('authenticated')
  })

  it('reports the server message for wrong credentials and stays signed out', async () => {
    stubFetch({
      '/api/auth/info': () => res(200, INFO),
      '/api/auth/login': () => res(401, { error: 'Invalid username or password.' }),
    })
    await initAuth()
    expect(await loginWithPassword('admin', 'nope')).toBe('Invalid username or password.')
    expect(authState.status).toBe('unauthenticated')
  })

  it('shows the lockout message', async () => {
    stubFetch({
      '/api/auth/info': () => res(200, INFO),
      '/api/auth/login': () => res(429, { error: 'Too many failed sign-ins. Try again in 300 seconds.' }),
    })
    await initAuth()
    expect(await loginWithPassword('admin', 'x')).toContain('Too many failed sign-ins')
  })

  it('sign out drops the token', async () => {
    stubFetch({
      '/api/auth/info': () => res(200, INFO),
      '/api/auth/login': () => res(200, SESSION()),
      '/api/auth/me': () => res(200, ME),
    })
    await initAuth()
    await loginWithPassword('admin', 'a long password')
    await logout()
    expect(authState.status).toBe('unauthenticated')
    expect(sessionStorage.getItem('config-server.local-session')).toBeNull()
  })
})

/** Simulates a page reload: module state is dropped, sessionStorage survives. */
function resetAuthForTestsKeepStorage() {
  const saved = sessionStorage.getItem('config-server.local-session')
  resetAuthForTests()
  if (saved) sessionStorage.setItem('config-server.local-session', saved)
}
