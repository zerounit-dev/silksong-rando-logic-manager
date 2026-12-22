// Tab-side transport/lifecycle only. The caller keeps its own feature admission,
// drafts, session and immutable command receipts; none are persisted or reset here.
import { captureFailure, captureWorkerEvent, normalizeFailure, unavailable, LocalDiagnosticError } from './cacheDiagnostics.mjs';
import { namedRead, clock, record } from './localLoadTiming.mjs';
let active = null, sequence = 0, disposed = false, callback = null;
let releaseRejected = false;
let installer = false;
class ReleaseRejected extends Error {}
async function rejectControl(control) {
    releaseRejected = true;
    const requiredCode = control === 'required-code';
    try { await callback?.invokeMethodAsync(requiredCode ? 'LocalCacheRequiredCodeFailed' : 'LocalCacheReleaseRejected'); }
    finally {
        retire();
        throw new ReleaseRejected(requiredCode ? 'Required local application code could not be loaded.'
            : 'The local application installation is incompatible. Update your client.');
    }
}
const pending = new Map();
function recordReplyArrival({ id, value: { operation, name } }) {
    try {
        if (!Number.isSafeInteger(id) || id <= 0) return;
        let query = 'none';
        switch (operation) {
            case 'query':
                if (!['catalogue', 'maps', 'room', 'vocabulary', 'inventory'].includes(name)) return;
                query = name;
                break;
            case 'state': case 'inspect': case 'prepare-install': case 'install': case 'patch':
                break;
            default: return;
        }
        console.log(`[v3-cache-reply] realm=Tab stage=arrival op=${operation} query=${query} request=${id} outcome=Arrived`);
    } catch { } // Diagnostics cannot displace the pending result.
}
function rejectAll(failure) {
    for (const entry of pending.values()) {
        clearTimeout(entry.timer);
        if (entry.observed) record('Tab', 'request-return', entry.value.name, entry.id, 'Retired', clock() - entry.started);
        entry.reject(new LocalDiagnosticError(failure
            ? normalizeFailure({ ...failure, requestId: entry.id, operation: entry.value.operation, query: entry.value.name })
            : unavailable('Tab', 'retirement', entry.value, entry.id)));
    }
    pending.clear();
}
function retire(failure) {
    const old = active;
    if (!old) return;
    active = null;
    rejectAll(failure);
    // Normal operations close inside their scope. Abrupt retirement relies on
    // browser worker/descendant termination; this is not proof of storage rollback.
    old.worker.terminate();
}
function failWorker(client, failure) {
    client.dead = true;
    client.worker.terminate();
    rejectAll(failure);
}
function connect(operation) {
    if (disposed || releaseRejected) throw new ReleaseRejected('The local confirmed-cache runtime is retired.');
    if (active?.dead || (active?.timedOut && pending.size === 0 && operation !== 'install')) {
        // A deadline ended just one wait. Only an independent local request
        // can replace this generation, and not while any JS wait is still live.
        // Install continues an existing preparation across its HTTP interval.
        retire();
    }
    if (active) return active;
    const generation = ++generationSequence;
    let worker;
    try {
        // The vendor uses its worker URL solely to set zero unsolicited I/O
        // verbosity, not to qualify release identity or resolve asset versions.
        const url = new URL('./logicCacheWorker.mjs', import.meta.url);
        url.searchParams.set('opfs-verbose', '0');
        worker = new Worker(url, { type: 'module' });
    } catch (error) { throw new LocalDiagnosticError(captureFailure(error, 'Tab', 'initialize')); }
    const client = { generation: String(generation), worker };
    active = client;
    const workerFailure = event => {
        if (active !== client || client.dead || releaseRejected) return;
        if (event.type === 'error' && !client.loaded && pending.size !== 0) {
            void rejectControl('required-code').catch(() => {});
            return;
        }
        failWorker(client, captureWorkerEvent(event, event.type === 'messageerror' ? 'messageerror' : 'error'));
    };
    worker.onerror = workerFailure;
    worker.onmessageerror = workerFailure;
    worker.onmessage = event => {
        if (active !== client || client.dead || releaseRejected || event.data?.generation !== client.generation) return;
        const response = event.data;
        if (response.type === 'loaded') {
            client.loaded = true;
            if (response.applicationVersion !== applicationVersion && pending.size !== 0)
                void rejectControl('version').catch(() => {});
            return;
        }
        const entry = pending.get(response.id);
        if (!entry || entry.client !== client) return;
        // Exact control admission precedes result/timing inspection and managed decoding.
        const control = response.applicationVersion !== applicationVersion ? 'version' : response.control;
        if (control === 'version' || control === 'required-code') {
            void rejectControl(control).catch(() => {});
            return;
        }
        pending.delete(response.id); clearTimeout(entry.timer);
        recordReplyArrival(entry);
        let result = response.result, failure = response.error ? normalizeFailure(response.failure) : null;
        if (!failure && entry.value.operation === 'query') {
            if (response.query !== entry.value.name || typeof result?.conflict !== 'boolean' ||
                (result.conflict ? result.payload !== null : !(result.payload instanceof ArrayBuffer))) {
                failure = unavailable('Tab', 'decode', entry.value, entry.id);
            } else result = { state: result.state, conflict: result.conflict,
                payload: result.conflict ? null : new Uint8Array(result.payload) };
        }
        if (entry.observed) record('Tab', 'request-return-before-managed-decode', entry.value.name, entry.id,
            failure ? 'Failed' : result?.conflict ? 'Conflict' : 'Returned', clock() - entry.started, response.workerSummary);
        if (failure) entry.reject(new LocalDiagnosticError(failure));
        else entry.resolve({ requestId: response.id, result });
        if (response.dead) failWorker(client);
    };
    try { worker.postMessage({ type: 'hello', generation: client.generation }); }
    catch (error) { retire(); throw new LocalDiagnosticError(captureFailure(error, 'Tab', 'postMessage')); }
    return client;
}
let generationSequence = 0;
function requestRaw(value, client = null) {
    try { client ??= connect(value.operation); }
    catch (error) {
        if (namedRead(value)) record('Tab', 'request-return', value.name, null, 'ConnectFailed');
        throw error;
    }
    const id = ++sequence;
    const observed = namedRead(value), started = observed ? clock() : 0;
    if (observed) record('Tab', 'request-dispatch', value.name, id, 'Started');
    const context = { operation: value.operation, name: value.name };
    const timeout = ['prepare-install', 'install', 'patch'].includes(value.operation) ? 120000 : 30000;
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            pending.delete(id);
            if (observed) record('Tab', 'request-return', context.name, id, 'Timeout', clock() - started);
            client.timedOut = true;
            reject(new LocalDiagnosticError(unavailable('Tab', 'timeout', context, id)));
            // Preserve every other wait/reply. The operation may still finish;
            // no cancellation, retry or storage outcome follows from this timer.
        }, timeout);
        pending.set(id, { client, resolve, reject, timer, value: context, id, observed, started });
        try { client.worker.postMessage({ type: 'request', generation: client.generation, applicationVersion, id, request: value }); }
        catch (error) {
            pending.delete(id); clearTimeout(timer);
            if (observed) record('Tab', 'request-return', context.name, id, 'PostFailed', clock() - started);
            reject(new LocalDiagnosticError(captureFailure(error, 'Tab', 'postMessage', context, id)));
        }
    });
}
// Sole managed request boundary, including successful null state. No thrown JSON.
export async function request(value) {
    if (releaseRejected) throw new ReleaseRejected('The local application runtime retired.');
    if (installer && !(value.currentRuntimeInstallation === true && ['prepare-install', 'install'].includes(value.operation)))
        throw new Error('Ordinary cache access is unavailable during explicit installation.');
    try { const observed = await requestRaw(value); if (releaseRejected || disposed) throw new ReleaseRejected(); return { success: true, ...observed, failure: null }; }
    catch (error) {
        if (releaseRejected || error instanceof ReleaseRejected) throw error;
        const failure = captureFailure(error, 'Tab', 'request', value);
        return { success: false, requestId: failure.requestId ?? 0, result: null,
            failure: normalizeFailure(failure, false), originalJavaScript: failure.originalJavaScript };
    }
}
// Real browser task boundary, not a resolved Promise/.NET Task.Yield microtask.
export function yieldTask() { return new Promise(resolve => setTimeout(resolve, 0)); }
async function visibleAgain() {
    if (disposed || releaseRejected || installer || document.visibilityState !== 'visible' || !callback) return;
    // Restore native interaction first. This path performs LOCAL state access only;
    // the .NET consumer compares StateId before preparing changed RAM facts.
    await yieldTask();
    if (disposed || releaseRejected || installer || document.visibilityState !== 'visible' || !callback) return;
    const target = callback;
    let client;
    let notifyingManaged = false;
    try {
        client = connect('state');
        const observed = await requestRaw({ operation: 'state' }, client);
        if (!disposed && !releaseRejected && callback === target && active === client && document.visibilityState === 'visible') {
            notifyingManaged = true;
            await target.invokeMethodAsync('LocalCacheVisible', observed);
        }
    } catch (error) {
        if (!disposed && !releaseRejected && callback === target && (!client || active === client) && document.visibilityState === 'visible') {
            const failure = captureFailure(error, 'Tab', 'visibility', { operation: 'state' }, null, !notifyingManaged);
            await target.invokeMethodAsync('LocalCacheUnavailable', normalizeFailure(failure, false), failure.originalJavaScript ?? null);
        }
    }
}
function pageHide() { retire(); }
function pageShow() {
    // Reconnect this retained document only. Never reinitialize the application,
    // touch drafts or add activation server/image freshness/network requests.
    void visibleAgain();
}
export async function initialize(dotnet, callerVersion, installRequired) {
    if (disposed) throw new Error('The confirmed-cache client is disposed.');
    if (callback) throw new Error('The application already owns cache lifecycle events.');
    callback = dotnet;
    installer = installRequired === true;
    if (callerVersion !== applicationVersion) return rejectControl('version');
    document.addEventListener('visibilitychange', visibleAgain);
    window.addEventListener('pagehide', pageHide);
    window.addEventListener('pageshow', pageShow);
}
export function installationComplete() { if (releaseRejected || disposed) throw new ReleaseRejected(); installer = false; }
export function retireRuntime() { releaseRejected = true; retire(); }
export function dispose() {
    if (disposed) return;
    disposed = true;
    callback = null;
    document.removeEventListener('visibilitychange', visibleAgain);
    window.removeEventListener('pagehide', pageHide);
    window.removeEventListener('pageshow', pageShow);
    retire();
}
