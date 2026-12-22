import { apiRoot, jsonInit, requestVoid } from './request'
import type { FileFormat, FilesClientOptions } from './files'

export interface NewApp {
  name: string
  format: FileFormat
  /** Default file text; mutually exclusive with `copyFrom`. */
  content?: string
  /** Application whose default file and declared variables are copied. */
  copyFrom?: string
  /** Environments that get an empty override file. */
  environments: string[]
}

export const createApp = (app: NewApp, o: FilesClientOptions = {}): Promise<void> =>
  requestVoid(`${apiRoot(o)}/api/apps`, jsonInit('POST', app), o, `application "${app.name}"`)

export const deleteApp = (name: string, o: FilesClientOptions = {}): Promise<void> =>
  requestVoid(`${apiRoot(o)}/api/apps/${encodeURIComponent(name)}`, { method: 'DELETE' }, o, `application "${name}"`)
