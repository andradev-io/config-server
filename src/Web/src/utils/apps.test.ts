import { describe, expect, it } from 'vitest'
import type { Grants } from '../auth/grants'
import { createAppDenial, deleteAppDenial } from './access'
import { validateEnvironmentNames, validateNewAppName } from './apps'

const writer: Grants = [{ permission: 'write', app: '*', environment: '*' }]
const oneApp: Grants = [{ permission: 'write', app: 'web', environment: '*' }]
const oneEnv: Grants = [{ permission: 'write', app: '*', environment: 'dev' }]
const reader: Grants = [{ permission: 'read', app: '*', environment: '*' }]

describe('validateNewAppName', () => {
  it('accepts a free valid name', () => expect(validateNewAppName('billing.v2', ['web'], writer)).toBeNull())
  it('rejects bad, taken and ungranted names', () => {
    for (const name of ['', '_x', 'a/b', 'a..b', 'web.', 'x'.repeat(101)])
      expect(validateNewAppName(name, [], writer), name).not.toBeNull()
    expect(validateNewAppName('WEB', ['web'], writer)).toMatch(/already exists/)
    expect(validateNewAppName('orders', [], oneApp)).toMatch(/write access/)
  })
})

describe('validateEnvironmentNames', () => {
  it('refuses "default" and odd characters', () => {
    expect(validateEnvironmentNames(['dev', 'prd-1'])).toBeNull()
    expect(validateEnvironmentNames(['Default'])).not.toBeNull()
    expect(validateEnvironmentNames(['a b'])).not.toBeNull()
  })
})

describe('application actions by grants', () => {
  it('create needs write on every environment of some application', () => {
    expect(createAppDenial(writer)).toBeNull()
    expect(createAppDenial(oneApp)).toBeNull()
    expect(createAppDenial(oneEnv)).not.toBeNull()
    expect(createAppDenial(reader)).not.toBeNull()
  })
  it('delete needs write on every environment of that application', () => {
    expect(deleteAppDenial(oneApp, 'web')).toBeNull()
    expect(deleteAppDenial(oneApp, 'other')).not.toBeNull()
    expect(deleteAppDenial(oneEnv, 'web')).not.toBeNull()
  })
})
