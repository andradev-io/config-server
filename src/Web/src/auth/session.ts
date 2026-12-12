import { computed, reactive, readonly } from 'vue'
import type { UserManager } from 'oidc-client-ts'
import { FilesApiError } from '../api/files'
import { setAuthHooks } from '../api/http'
import { changePassword, loginLocal, refreshLocal, type LocalSession } from '../api/localAuth'
import { getAuthInfo, getMe, type AuthInfo, type AuthMode, type DemoInfo, type Me } from './api'
import { ANY, effectiveGrants, type Grant } from './grants'
import { isAuthCallback, stripAuthParams } from './oidcConfig'
import { permissionsOfGrants, ROLE_ADMIN } from './roles'

export type AuthStatus = 'loading' | 'error' | 'unauthenticated' | 'authenticated'

export interface AuthState {
  status: AuthStatus
  mode: AuthMode
  me: Me | null
  /** Bootstrap failure (server unreachable, unexpected response). */
  error: string | null
  /** Shown on the login screen (sign-in failed, session expired). */
  notice: string | null
  /** Set when the server is a public sandbox. */
  demo: DemoInfo | null
}

/** Servers without the auth endpoints (404) behave as mode "none". */
const NO_AUTH: AuthInfo = { mode: 'none', oidc: null, apiKeys: false }
const ANONYMOUS_ADMIN: Me = {
  name: '',
  roles: [ROLE_ADMIN],
  via: 'none',
  grants: [{ permission: 'admin', app: ANY, environment: ANY }],
}

const state = reactive<AuthState>({ status: 'loading', mode: 'none', me: null, error: null, notice: null, demo: null })
let manager: UserManager | null = null

// ---- built-in users (Auth:Mode=Local): the server issues the token; it lives in sessionStorage
const LOCAL_SESSION_KEY = 'config-server.local-session'
let localSession: { token: string; expiresAt: number } | null = null
let refreshTimer: ReturnType<typeof setTimeout> | null = null

export const authState = readonly(state)
/** The caller's grants (server list, or derived from the roles on older servers); empty until signed in. */
export const grants = computed<readonly Grant[]>(() => effectiveGrants(state.me))
/** Coarse flags: read / write somewhere, admin = global admin. */
export const permissions = computed(() => permissionsOfGrants(grants.value))

const messageOf = (e: unknown, fallback: string) =>
  e instanceof Error && e.message ? e.message : fallback

function unauthenticated(notice: string | null) {
  state.status = 'unauthenticated'
  state.me = null
  state.notice = notice
}

async function loadMe(): Promise<void> {
  try {
    state.me = await getMe()
    state.status = 'authenticated'
    state.error = null
    state.notice = null
  } catch (e) {
    if (e instanceof FilesApiError && e.kind === 'unauthorized') return unauthenticated(state.notice)
    if (state.mode === 'none' && e instanceof FilesApiError && e.kind === 'not-found') {
      state.me = ANONYMOUS_ADMIN
      state.status = 'authenticated'
      return
    }
    state.status = 'error'
    state.error = messageOf(e, 'Could not load the current user.')
  }
}

async function accessToken(): Promise<string | null> {
  const user = manager ? await manager.getUser() : null
  return user?.access_token ?? null
}

async function renew(): Promise<boolean> {
  if (!manager) return false
  try {
    const user = await manager.signinSilent()
    return !!user?.access_token
  } catch {
    return false
  }
}

/** Loads `api/auth/info`, completes a pending redirect callback, then loads `api/auth/me`. */
export async function initAuth(): Promise<void> {
  state.status = 'loading'
  state.error = null
  let info: AuthInfo
  try {
    info = await getAuthInfo()
  } catch (e) {
    if (e instanceof FilesApiError && e.kind === 'not-found') info = NO_AUTH
    else {
      state.status = 'error'
      state.error = messageOf(e, 'Could not reach the config server.')
      return
    }
  }
  state.mode = info.mode
  state.demo = info.demo ?? null

  if (info.mode === 'local') return initLocal()

  if (info.mode === 'none' || !info.oidc) {
    manager = null
    setAuthHooks(null)
    return loadMe()
  }

  const { createUserManager } = await import('./oidc')
  manager = createUserManager(info.oidc)
  setAuthHooks({
    getAccessToken: accessToken,
    renew,
    onUnauthenticated: () => {
      if (state.status !== 'unauthenticated') {
        unauthenticated(state.status === 'authenticated' ? 'Your session has expired. Sign in again.' : state.notice)
      }
    },
  })

  if (isAuthCallback(window.location.search)) {
    try {
      await manager.signinCallback()
    } catch (e) {
      state.notice = `Sign-in failed: ${messageOf(e, 'unknown error')}`
    } finally {
      window.history.replaceState(window.history.state, '', stripAuthParams(window.location.href))
    }
  }

  let user = await manager.getUser().catch(() => null)
  if (user?.expired && (await renew())) user = await manager.getUser().catch(() => null)
  if (!user || user.expired) {
    unauthenticated(takeSignedOutNotice() ?? state.notice)
    // Not signed in and nothing to explain (no failure, no explicit sign-out): go straight to the realm login.
    if (!state.notice && shouldAutoLogin()) await login()
    return
  }
  return loadMe()
}

function readStoredLocal(): typeof localSession {
  try {
    const raw = sessionStorage.getItem(LOCAL_SESSION_KEY)
    if (!raw) return null
    const v = JSON.parse(raw) as { token?: unknown; expiresAt?: unknown }
    if (typeof v.token === 'string' && typeof v.expiresAt === 'number') return { token: v.token, expiresAt: v.expiresAt }
  } catch {
    /* unreadable: treat as signed out */
  }
  return null
}

function storeLocal(s: LocalSession | null): void {
  if (refreshTimer) clearTimeout(refreshTimer)
  refreshTimer = null
  localSession = s ? { token: s.token, expiresAt: Date.parse(s.expiresAt) } : null
  try {
    if (localSession) sessionStorage.setItem(LOCAL_SESSION_KEY, JSON.stringify(localSession))
    else sessionStorage.removeItem(LOCAL_SESSION_KEY)
  } catch {
    /* the session then lasts until the page is reloaded */
  }
  if (localSession) scheduleLocalRefresh()
}

/** Refreshes the token when 80% of its lifetime has passed, so an open tab never expires. */
function scheduleLocalRefresh(): void {
  if (!localSession) return
  const left = localSession.expiresAt - Date.now()
  refreshTimer = setTimeout(() => void renewLocal(), Math.max(30_000, left * 0.8))
}

async function renewLocal(): Promise<boolean> {
  if (!localSession || localSession.expiresAt <= Date.now()) return false
  try {
    storeLocal(await refreshLocal(localSession.token))
    return true
  } catch {
    return false
  }
}

async function initLocal(): Promise<void> {
  manager = null
  setAuthHooks({
    getAccessToken: () => localSession?.token ?? null,
    renew: renewLocal,
    onUnauthenticated: () => {
      if (state.status !== 'unauthenticated') {
        storeLocal(null)
        unauthenticated(state.status === 'authenticated' ? 'Your session has expired. Sign in again.' : state.notice)
      }
    },
  })
  const stored = readStoredLocal()
  if (!stored || stored.expiresAt <= Date.now()) {
    storeLocal(null)
    return unauthenticated(takeSignedOutNotice() ?? state.notice)
  }
  localSession = stored
  scheduleLocalRefresh()
  return loadMe()
}

/** Sign in with a built-in user. Resolves to an error message, or null when signed in. */
export async function loginWithPassword(username: string, password: string): Promise<string | null> {
  try {
    storeLocal(await loginLocal(username.trim(), password))
  } catch (e) {
    return messageOf(e, 'Sign-in failed.')
  }
  state.notice = null
  await loadMe()
  return state.status === 'authenticated' ? null : state.error ?? 'Sign-in failed.'
}

/** Changes the signed-in user's own password and keeps the session going on the token the server returns. */
export async function changeOwnPassword(current: string, next: string): Promise<void> {
  storeLocal(await changePassword(current, next))
}

const SIGNED_OUT_KEY = 'config-server.signed-out'
const AUTO_LOGIN_KEY = 'config-server.auto-login-at'
/** Minimum gap between automatic redirects, so a failing provider can never cause a redirect loop. */
const AUTO_LOGIN_GAP_MS = 15_000

function takeSignedOutNotice(): string | null {
  try {
    if (sessionStorage.getItem(SIGNED_OUT_KEY) === null) return null
    sessionStorage.removeItem(SIGNED_OUT_KEY)
    return 'You are signed out.'
  } catch {
    return null
  }
}

function shouldAutoLogin(): boolean {
  try {
    const last = Number(sessionStorage.getItem(AUTO_LOGIN_KEY) ?? 0)
    if (Date.now() - last < AUTO_LOGIN_GAP_MS) return false
    sessionStorage.setItem(AUTO_LOGIN_KEY, String(Date.now()))
  } catch {
    /* storage unavailable: redirect anyway */
  }
  return true
}

/** Inside the hidden silent-renew iframe: hand the response to the parent window and stop. */
export async function completeSilentCallback(): Promise<void> {
  const info = await getAuthInfo()
  if (info.mode !== 'oidc' || !info.oidc) return
  const { createUserManager } = await import('./oidc')
  await createUserManager(info.oidc).signinSilentCallback()
}

export async function login(): Promise<void> {
  if (!manager) return
  try {
    await manager.signinRedirect()
  } catch (e) {
    state.notice = `Could not start sign-in: ${messageOf(e, 'unknown error')}`
  }
}

/** RP-initiated logout when the provider supports it; otherwise the local session is dropped. */
export async function logout(): Promise<void> {
  if (state.mode === 'local') {
    storeLocal(null)
    return unauthenticated('You are signed out.')
  }
  if (!manager) return
  try {
    sessionStorage.setItem(SIGNED_OUT_KEY, '1')
  } catch {
    /* the sign-in screen just won't show the "signed out" note */
  }
  try {
    await manager.signoutRedirect()
  } catch {
    try {
      sessionStorage.removeItem(SIGNED_OUT_KEY)
    } catch {
      /* ignore */
    }
    await manager.removeUser().catch(() => undefined)
    unauthenticated('You are signed out.')
  }
}

export function useAuth() {
  return { state: authState, permissions, grants, login, logout, retry: initAuth, loginWithPassword, changeOwnPassword }
}

/** Test hook: reset the module state. */
export function resetAuthForTests(): void {
  storeLocal(null)
  manager = null
  setAuthHooks(null)
  Object.assign(state, { status: 'loading', mode: 'none', me: null, error: null, notice: null, demo: null })
}
