import type { Plugin } from 'vite'
/** Build-time inputs for custom validators. Never ship the private contract. */
export declare function readIpcContract(input: string): {
  contract: {
    version: 1 | 2
    opaque: boolean
    fingerprint: string
    commands: Record<string, string>
    events: Record<string, string>
    fields: Record<string, string>
    arguments?: Record<string, Record<string, string>>
    logicalKeys?: Record<string, string>
  }
  schema: {
    endpoints: { id: string; kind: string; request: Record<string, unknown>; result: Record<string, unknown> }[]
    events: Record<string, Record<string, unknown>>
    definitions: Record<string, Record<string, unknown>>
  }
}
export declare function netwivIpc(options: {
  contract: string
  sharedClient?: { module: string; name: string; events?: readonly string[] }
}): Plugin
