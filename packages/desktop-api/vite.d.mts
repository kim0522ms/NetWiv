import type { Plugin } from 'vite'
export declare function netwivIpc(options: {
  contract: string
  sharedClient?: { module: string; name: string; events?: readonly string[] }
}): Plugin
