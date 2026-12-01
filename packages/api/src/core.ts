export {
  SERIALIZE_TO_IPC_FN, transformCallback, Channel, Resource, convertFileSrc,
  PluginListener, addPluginListener, checkPermissions, requestPermissions
} from '@tauri-apps/api/core';
export type { InvokeArgs } from '@tauri-apps/api/core';
export type PermissionState = 'granted' | 'denied' | 'prompt';

import { invoke as upstreamInvoke } from '@tauri-apps/api/core';
import type { InvokeArgs, InvokeOptions as UpstreamInvokeOptions } from '@tauri-apps/api/core';

export interface InvokeOptions extends UpstreamInvokeOptions {
  /** Cooperatively cancel this command. Cancellation does not undo its side effects. */
  signal?: AbortSignal;
}

export function invoke<T>(cmd: string, args?: InvokeArgs, options?: InvokeOptions): Promise<T> {
  if (options?.signal) {
    const runtime = (globalThis as typeof globalThis & { window?: { __TAURI_INTERNALS__?: {
      invokeCancellable?: (cmd: string, args?: InvokeArgs, options?: InvokeOptions) => Promise<T>
    } } }).window?.__TAURI_INTERNALS__;
    if (!runtime?.invokeCancellable) return Promise.reject(new Error('This NetWiv runtime does not support cancellable commands'));
    return runtime.invokeCancellable(cmd, args, options);
  }
  return upstreamInvoke<T>(cmd, args, options);
}

/**
 * Invoke a command using JSON text without converting its numbers to JavaScript
 * numbers. Arguments must encode an object; the result is JSON text.
 * Used by the generated Blazor client. Binary responses are not supported.
 * Parsing the returned text with JSON.parse restores JavaScript's number limits.
 */
export async function invokeJson(cmd: string, args = '{}', options?: InvokeOptions): Promise<string> {
  const runtime = (globalThis as typeof globalThis & {
    window?: { __TAURI_INTERNALS__?: {
      invokeJson?: (cmd: string, args: string, options?: InvokeOptions) => Promise<string>;
      invokeCancellable?: unknown
    } }
  }).window?.__TAURI_INTERNALS__;
  if (!runtime?.invokeJson) throw new Error('This NetWiv runtime does not support invokeJson');
  if (options?.signal && !runtime.invokeCancellable) throw new Error('This NetWiv runtime does not support cancellable commands');
  return runtime.invokeJson(cmd, args, options);
}

/**
 * Resolve a real file's native path from a top-level Windows WebView2 page.
 * The `core:webview:allow-get-file-path` capability is required and is excluded from defaults.
 * Rejects with `FilePathUnavailable` when the file has no local backing file, or
 * `FilePathNotSupported` on unsupported hosts, frames or runtimes. A path does not
 * grant filesystem access.
 */
export async function getFilePath(file: File): Promise<string> {
  const runtime = (globalThis as typeof globalThis & {
    window?: { __TAURI_INTERNALS__?: {
      getFilePath?: (file: File) => Promise<string>
    } }
  }).window?.__TAURI_INTERNALS__;
  if (!runtime?.getFilePath) throw new Error('FilePathNotSupported');
  return runtime.getFilePath(file);
}

/** Send JSON metadata and one binary body without converting its bytes to JSON numbers. */
export function invokeBinary<T>(cmd: string, args: Record<string, unknown>, body: ArrayBuffer | Uint8Array, options?: InvokeOptions): Promise<T> {
  const runtime = (globalThis as typeof globalThis & { window?: { __TAURI_INTERNALS__?: {
    invokeBinary?: (cmd: string, args: Record<string, unknown>, body: ArrayBuffer | Uint8Array, options?: InvokeOptions) => Promise<T>
  } } }).window?.__TAURI_INTERNALS__;
  if (!runtime?.invokeBinary) return Promise.reject(new Error('This NetWiv runtime does not support typed binary commands'));
  return runtime.invokeBinary(cmd, args, body, options);
}
