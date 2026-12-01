export { SERIALIZE_TO_IPC_FN, transformCallback, Channel, Resource, convertFileSrc, PluginListener, addPluginListener, checkPermissions, requestPermissions } from './upstream/core.js';
import { invoke as upstreamInvoke } from './upstream/core.js';
export function invoke(cmd, args, options) {
    if (options?.signal) {
        const runtime = globalThis.window?.__TAURI_INTERNALS__;
        if (!runtime?.invokeCancellable)
            return Promise.reject(new Error('This NetWiv runtime does not support cancellable commands'));
        return runtime.invokeCancellable(cmd, args, options);
    }
    return upstreamInvoke(cmd, args, options);
}
/**
 * Invoke a command using JSON text without converting its numbers to JavaScript
 * numbers. Arguments must encode an object; the result is JSON text.
 * Used by the generated Blazor client. Binary responses are not supported.
 * Parsing the returned text with JSON.parse restores JavaScript's number limits.
 */
export async function invokeJson(cmd, args = '{}', options) {
    const runtime = globalThis.window?.__TAURI_INTERNALS__;
    if (!runtime?.invokeJson)
        throw new Error('This NetWiv runtime does not support invokeJson');
    if (options?.signal && !runtime.invokeCancellable)
        throw new Error('This NetWiv runtime does not support cancellable commands');
    return runtime.invokeJson(cmd, args, options);
}
/**
 * Resolve a real file's native path from a top-level Windows WebView2 page.
 * The `core:webview:allow-get-file-path` capability is required and is excluded from defaults.
 * Rejects with `FilePathUnavailable` when the file has no local backing file, or
 * `FilePathNotSupported` on unsupported hosts, frames or runtimes. A path does not
 * grant filesystem access.
 */
export async function getFilePath(file) {
    const runtime = globalThis.window?.__TAURI_INTERNALS__;
    if (!runtime?.getFilePath)
        throw new Error('FilePathNotSupported');
    return runtime.getFilePath(file);
}
/** Send JSON metadata and one binary body without converting its bytes to JSON numbers. */
export function invokeBinary(cmd, args, body, options) {
    const runtime = globalThis.window?.__TAURI_INTERNALS__;
    if (!runtime?.invokeBinary)
        return Promise.reject(new Error('This NetWiv runtime does not support typed binary commands'));
    return runtime.invokeBinary(cmd, args, body, options);
}
