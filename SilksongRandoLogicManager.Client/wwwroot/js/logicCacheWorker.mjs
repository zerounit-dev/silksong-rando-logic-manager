import { cacheAdmission, databaseName, metadataTable, tables, fields, vocabularyTables,
    checkpoint, sameCheckpoint, retainedMapStamp, quote, bindCell, uuid } from './logicCacheProtocol.mjs';
import { captureFailure } from './cacheDiagnostics.mjs';
import { namedRead, clock, workerSummary } from './localLoadTiming.mjs';
import { extractNamedQuery, NamedPayloadEncodingError } from './logicCacheQueries.mjs';

// One queue and initialized SQLite runtime per tab. Only an admitted operation
// owns a connection, including the full SQLite close before returning its scope.
let sqlite, root, db, columns, validatedStateId, prepared, generation, dead;
let chain = Promise.resolve();
const releaseFile = 'silksong-logic-cache-wl-release';
const journalName = databaseName + '-journal';
class ReleaseRejected extends Error {}
class RequiredCacheCode extends Error {}
class UnsupportedCachePlatform extends Error {}
class CacheInitializationFailed extends Error {}
class ClassifiedCacheFailure extends Error {
    constructor(stage, error) {
        super('The local cache operation failed.');
        this.stage = stage;
        // This is only our own wrapper, not a search through arbitrary causes.
        // A release context can supersede busy without replacing its origin.
        this.originError = error instanceof ClassifiedCacheFailure ? error.originError : error;
    }
}
class UnsupportedCacheSchemaError extends Error {}
async function fileIfPresent(name) {
    try { return await root.getFileHandle(name); }
    catch (error) { if (error.name === 'NotFoundError') return null; throw error; }
}
async function fileAccess(open) {
    try { return await open(); }
    catch (error) {
        if (error.name === 'NoModificationAllowedError')
            throw new ClassifiedCacheFailure('busy', error);
        throw error;
    }
}
async function requireReleased(file) {
    // A sync handle excludes an already dispatched, siloed write stream.
    // The app scope excludes new app writers; the handle is only a probe,
    // never held over another operation, await or file's lifetime.
    const handle = await fileAccess(() => file.createSyncAccessHandle());
    try { handle.close(); }
    catch (error) { throw new ClassifiedCacheFailure('release', error); }
}
async function releaseValue(file) {
    const snapshot = await file.getFile();
    if (snapshot.size !== 25) return null;
    const bytes = new Uint8Array(await snapshot.arrayBuffer());
    if (bytes.length !== 25 || bytes.some(x => x > 127)) return null;
    const value = new TextDecoder('ascii').decode(bytes);
    return /^app-[0-9]{21}$/.test(value) ? value : null;
}
async function readRelease(writing) {
    const file = await fileIfPresent(releaseFile);
    if (!file) return null;
    // For effects, sample only after proving an earlier marker write is no
    // longer outstanding. A warm read need not take a marker access handle.
    if (writing) await requireReleased(file);
    const value = await releaseValue(file);
    if (value || writing) return value;
    // A blank marker observed while a retiring worker still publishes it is
    // not proof we should acquire another prepared copy.
    await requireReleased(file);
    return releaseValue(file);
}
async function writeRelease(value) {
    const file = await root.getFileHandle(releaseFile, { create: true });
    const stream = await fileAccess(() => file.createWritable());
    try { await stream.write(new TextEncoder().encode(value)); await stream.close(); }
    catch (error) { try { await stream.abort(); } catch {} throw error; }
}
async function ensureSQLite() {
    if (sqlite && root) return;
    if (!self.isSecureContext || !self.crossOriginIsolated || !self.SharedArrayBuffer ||
        !self.Atomics?.waitAsync || !navigator.locks || !navigator.storage?.getDirectory ||
        !self.FileSystemFileHandle?.prototype?.createSyncAccessHandle ||
        !self.FileSystemFileHandle?.prototype?.createWritable)
        throw new UnsupportedCachePlatform('This browser or hosting context lacks the required isolated OPFS SQLite APIs.');
    let module;
    try { module = await import('../lib/sqlite/sqlite3.mjs'); }
    catch { throw new RequiredCacheCode(); }
    // Only one persistent driver is initialized. The vendor config hook is read
    // during post-load bootstrap, then deleted by the pinned module.
    self.sqlite3ApiConfig = { disable: { vfs: { opfs: true, 'opfs-sahpool': true } },
        warn: () => {}, error: () => {} };
    try {
        sqlite = await module.default({ locateFile: name => {
            if (name.endsWith('.wasm')) return '__LOGIC_SQLITE_WASM_URL__';
            throw new Error('Undeclared SQLite executable dependency.');
        }});
    } finally { delete self.sqlite3ApiConfig; }
    if (!sqlite.wasm.bigIntEnabled || !sqlite.oo1.OpfsWlDb || !sqlite.capi.sqlite3_vfs_find('opfs-wl'))
        throw new CacheInitializationFailed('The required SQLite opfs-wl driver did not initialize.');
    root = await navigator.storage.getDirectory();
}
function enqueue(action) {
    const operation = chain.then(action);
    chain = operation.catch(() => {});
    return operation;
}
const rows = (sql, bind = [], observation = null, cellCount = 0) => {
    if (observation) observation.statements++;
    const result = db.exec({ sql, bind, rowMode: 'object', returnValue: 'resultRows' });
    if (observation) { observation.rows += result.length; observation.cells += result.length * cellCount; }
    return result;
};
const scalar = (sql, observation = null) => {
    if (observation) observation.statements++;
    const result = db.selectValue(sql);
    if (observation) { observation.rows++; observation.cells++; }
    return result;
};
function openDatabase(observation = null) {
    db = new sqlite.oo1.OpfsWlDb('/' + databaseName, 'w');
    if (observation) observation.statements++;
    db.exec('PRAGMA foreign_keys=ON');
}
function withDatabase(open, action) {
    try { open(); return action(); }
    finally {
        const connection = db;
        db = null;
        try { connection?.close(); }
        catch (error) { throw new ClassifiedCacheFailure('release', error); }
    }
}
function transaction(begin, action, unavailable = null) {
    let began = false;
    try {
        db.exec(begin);
        began = true;
        const result = action();
        db.exec('COMMIT');
        return result;
    } catch (error) {
        if (!sqlite.capi.sqlite3_get_autocommit(db.pointer)) {
            try { db.exec('ROLLBACK'); }
            catch (rollbackError) { throw new ClassifiedCacheFailure('release', rollbackError); }
        }
        if (!began && unavailable && invalidDatabase(error)) return unavailable();
        throw error;
    }
}
function invalidDatabase(error) {
    const code = error.resultCode & 0xff;
    return code === sqlite.capi.SQLITE_NOTADB || code === sqlite.capi.SQLITE_CORRUPT;
}
function state(observation = null) {
    if (!db) return null;
    try {
        if (!scalar(`SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='${metadataTable}'`, observation)) return null;
        // The optional browser-private column is absent in an otherwise usable
        // legacy file. Never classify that as a cold installation.
        const values = rows(`SELECT * FROM ${quote(metadataTable)} WHERE Id=1`, [], observation);
        if (observation) observation.cells += values.length * (Object.hasOwn(values[0] ?? {}, 'MapGeometryStartedUtc') ? 7 : 6);
        if (values.length !== 1 || !uuid(values[0].StateId)) return null;
        const x = values[0];
        let current;
        try { current = { stateId: x.StateId, checkpoint: checkpoint({ format: Number(x.Format), runId: x.RunId,
            startedUtc: x.StartedUtc, throughUtc: x.ThroughUtc, schema: x.Schema,
            mapGeometryStartedUtc: retainedMapStamp(x.MapGeometryStartedUtc) }) }; }
        catch { return null; }
        if (validatedStateId !== current.stateId) {
            const validated = schema(observation);
            assertNoTriggers(observation);
            columns = validated;
            validatedStateId = current.stateId;
        }
        return current;
    } catch (error) {
        // Only explicit compatibility failures make retained storage cold. Do not
        // alter its bytes/metadata or hide ordinary SQL, permission or I/O errors.
        // Incoming install validation calls schema/assertNoTriggers directly and
        // must still fail, rather than accepting invalid incoming bytes as cold.
        if (!(error instanceof UnsupportedCacheSchemaError) && !invalidDatabase(error)) throw error;
        validatedStateId = columns = null;
        return null;
    }
}
function schema(observation = null) {
    const names = rows("SELECT name FROM sqlite_schema WHERE type='table' AND substr(name,1,7)<>'sqlite_'", [], observation, 1).map(x => x.name);
    const allowed = new Set([...tables, metadataTable, '__EFMigrationsHistory', '__EFMigrationsLock']);
    if (names.some(x => !allowed.has(x)) || !tables.every(x => names.includes(x)) || !names.includes('__EFMigrationsHistory'))
        throw new UnsupportedCacheSchemaError('Unsupported confirmed-cache schema.');
    const result = new Map();
    for (const table of tables) {
        const info = rows('SELECT name, pk FROM pragma_table_info(?) ORDER BY cid', [table], observation, 2);
        const actual = info.map(x => x.name), expected = fields[table];
        if (actual.length !== expected.length || !expected.every(x => actual.includes(x)) ||
            info.filter(x => Number(x.pk) !== 0).length !== 1 || !info.some(x => x.name === 'Id' && Number(x.pk) === 1))
            throw new UnsupportedCacheSchemaError('Incomplete confirmed-cache table schema.');
        const fks = rows('SELECT "table" AS target FROM pragma_foreign_key_list(?)', [table], observation, 1);
        if (fks.some(x => !tables.includes(x.target))) throw new UnsupportedCacheSchemaError('Unexpected confirmed-cache relationship.');
        result.set(table, actual);
    }
    return result;
}
function validateIntegrity() {
    if (scalar('PRAGMA integrity_check') !== 'ok' || rows('PRAGMA foreign_key_check').length)
        throw new Error('The confirmed-cache database is inconsistent.');
}
function assertNoTriggers(observation = null) {
    if (rows("SELECT name FROM sqlite_schema WHERE type='trigger'", [], observation, 1).length)
        throw new UnsupportedCacheSchemaError('Authoring triggers must not run in the browser cache.');
}
function writeState(value, hasStampColumn = true) {
    const includeStamp = hasStampColumn || value.checkpoint.mapGeometryStartedUtc != null;
    if (includeStamp && !hasStampColumn)
        db.exec(`ALTER TABLE ${quote(metadataTable)} ADD COLUMN MapGeometryStartedUtc TEXT`);
    db.exec({ sql: `INSERT INTO ${quote(metadataTable)} (Id,Format,RunId,StartedUtc,ThroughUtc,Schema,StateId${includeStamp ? ',MapGeometryStartedUtc' : ''})
        VALUES(1,?,?,?,?,?,?${includeStamp ? ',?' : ''}) ON CONFLICT(Id) DO UPDATE SET Format=excluded.Format,RunId=excluded.RunId,
        StartedUtc=excluded.StartedUtc,ThroughUtc=excluded.ThroughUtc,Schema=excluded.Schema,StateId=excluded.StateId
        ${includeStamp ? ',MapGeometryStartedUtc=excluded.MapGeometryStartedUtc' : ''}`,
        bind: [value.checkpoint.format, value.checkpoint.runId, value.checkpoint.startedUtc,
            value.checkpoint.throughUtc, value.checkpoint.schema, value.stateId,
            ...(includeStamp ? [value.checkpoint.mapGeometryStartedUtc ?? null] : [])] });
}
function prepareImage(request, next) {
    const bytes = request.bytes instanceof ArrayBuffer ? new Uint8Array(request.bytes) : request.bytes;
    // The protected server transfer is a single rollback-mode image (its scrub
    // selects DELETE); never accept a WAL image without its sidecars.
    if (!(bytes instanceof Uint8Array) || bytes.length < 512 || bytes.length % 512 ||
        bytes[18] !== 1 || bytes[19] !== 1)
        throw new Error('Invalid prepared SQLite image.');
    const c = sqlite.capi;
    return withDatabase(() => { db = new sqlite.oo1.DB(':memory:', 'c'); }, () => {
        // sqlite allocator; FREEONCLOSE frees even on a deserialize error.
        // RESIZEABLE permits the validated metadata transaction to grow the image.
        const pointer = sqlite.wasm.allocFromTypedArray(bytes), length = BigInt(bytes.length);
        sqlite.oo1.DB.checkRc(db, c.sqlite3_deserialize(db.pointer, 'main', pointer, length, length, 1 | 2));
        db.exec('PRAGMA foreign_keys=ON');
        if (scalar(`SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='${metadataTable}'`))
            throw new Error('A server transfer cannot provide browser metadata.');
        schema();
        validateIntegrity();
        transaction('BEGIN', () => {
            for (const trigger of rows("SELECT name, tbl_name FROM sqlite_schema WHERE type='trigger'")) {
                if (!trigger.name.startsWith('CF_') || !['Rooms', 'Subrooms', 'RequirementExplanations', 'RoomTransitions', 'SubroomConnections', 'CheckLocations'].includes(trigger.tbl_name))
                    throw new Error('Unexpected trigger in the prepared logic database.');
                db.exec(`DROP TRIGGER ${quote(trigger.name)}`);
            }
            assertNoTriggers();
            db.exec(`CREATE TABLE ${quote(metadataTable)} (Id INTEGER NOT NULL PRIMARY KEY CHECK(Id=1),
                Format INTEGER NOT NULL, RunId TEXT NOT NULL, StartedUtc TEXT NOT NULL,
                ThroughUtc TEXT NOT NULL, Schema TEXT NOT NULL, StateId TEXT NOT NULL, MapGeometryStartedUtc TEXT)`);
            writeState(next);
        });
        const image = c.sqlite3_js_db_export(db.pointer);
        if (image.length < 512 || image[18] !== 1 || image[19] !== 1)
            throw new Error('Invalid finalized SQLite image.');
        return image;
    });
}
async function install(request, release, explicit) {
    const preparation = prepared;
    prepared = null;
    const expected = request.expectedStateId ?? null;
    if (!preparation || preparation.explicit !== explicit || preparation.stateId !== expected)
        throw new Error('The prepared installation is no longer admitted by this worker.');
    const value = checkpoint(request.checkpoint);
    let file = await fileIfPresent(databaseName);
    const current = release === applicationVersion && file ? readPersistent(state) : null;
    if (release !== preparation.release || (current?.stateId ?? null) !== expected)
        return { conflict: true, state: current };
    if (request.userReplacement !== true && sameCheckpoint(current?.checkpoint, value))
        throw new Error('An already compatible checkpoint requires typed catch-up, not binary replacement.');
    const next = { stateId: crypto.randomUUID(), checkpoint: value };
    const image = prepareImage(request, next);
    let stream;
    try {
        // Acquire the storage stream before invalidating existing bytes: an
        // outstanding sync handle makes createWritable reject, not a cold cache.
        if (file) {
            await requireReleased(file);
            stream = await fileAccess(() => file.createWritable({ keepExistingData: false }));
        }
        await writeRelease('');
        if (!stream) {
            file = await root.getFileHandle(databaseName, { create: true });
            stream = await fileAccess(() => file.createWritable({ keepExistingData: false }));
        }
        await stream.write(image);
        // The only owned sidecar is the rollback journal of this exact path.
        // No admitted connection is open, and the stream excludes a main-file
        // sync handle. Remove an old journal only after invalidation and before
        // the new image can become visible. Never delete the destination first.
        const oldJournal = await fileIfPresent(journalName);
        if (oldJournal) {
            await requireReleased(oldJournal);
            await root.removeEntry(journalName);
        }
        await stream.close();
    } catch (error) {
        if (stream) try { await stream.abort(); } catch { /* The marker still governs admission. */ }
        throw error;
    }
    const installed = readPersistent(state);
    if (installed?.stateId !== next.stateId || !sameCheckpoint(installed.checkpoint, value)
        || installed.checkpoint.mapGeometryStartedUtc !== (value.mapGeometryStartedUtc ?? null))
        throw new Error('The replacement database did not validate after reopening.');
    // SQLite's OO1 close does not expose the close_v2 result and the pager can
    // consume VFS release errors. Verify physical access before ready publication.
    try {
        await requireReleased(await root.getFileHandle(databaseName));
        // A read-only transaction against the installed rollback-mode image
        // should not recreate the journal discarded before stream publication.
        if (await fileIfPresent(journalName)) throw new Error('Unexpected rollback journal after reopening the replacement.');
        await requireReleased(await root.getFileHandle(releaseFile));
    } catch (error) {
        throw new ClassifiedCacheFailure('release', error);
    }
    await writeRelease(applicationVersion);
    return { conflict: false, changed: true, state: installed };
}
function typedCell(statement, index) {
    const c = sqlite.capi;
    switch (c.sqlite3_column_type(statement.pointer, index)) {
        case c.SQLITE_NULL: return { type: 'Null', value: null };
        case c.SQLITE_INTEGER: return { type: 'Integer', value: c.sqlite3_column_int64(statement.pointer, index).toString() };
        case c.SQLITE_FLOAT: return { type: 'Real', value: statement.getFloat(index).toString() };
        case c.SQLITE_TEXT: return { type: 'Text', value: statement.getString(index) };
        case c.SQLITE_BLOB: {
            const bytes = statement.getBlob(index);
            let binary = '';
            for (const byte of bytes) binary += String.fromCharCode(byte);
            return { type: 'Blob', value: btoa(binary) };
        }
        default: throw new Error('Unsupported SQLite cell type.');
    }
}
function tableRows(table, where = '', bind = [], names = columns.get(table)) {
    const order = ['Rooms', 'RoomGroups'].includes(table) ? 'ORDER BY SortOrder,FriendlyName,Id'
        : ['Subrooms', 'RoomTransitions', 'SubroomConnections', 'CheckLocations', ...vocabularyTables].includes(table)
            ? 'ORDER BY SortOrder,Id' : '';
    const statement = db.prepare(`SELECT ${names.map(quote).join(',')} FROM ${quote(table)} ${where} ${order}`);
    try {
        if (bind.length > 0) statement.bind(bind);
        const values = [], id = names.indexOf('Id');
        while (statement.step()) {
            const cells = names.map((_, index) => typedCell(statement, index));
            values.push({ key: cells[id].value, values: cells });
        }
        return { table, columns: names, upserts: values, deletions: [] };
    } finally { statement.finalize(); }
}
function sameRow(a, b) {
    if (!a || a.values.length !== b.values.length) return false;
    return a.values.every((cell, index) => {
        const other = b.values[index];
        if (cell.type !== other.type) return false;
        // INTEGER is compared as BigInt, never Number; REAL compares its exact
        // double value rather than .NET/JS exponent spelling. BLOB/text stay exact.
        if (cell.type === 'Integer') return BigInt(cell.value) === BigInt(other.value);
        if (cell.type === 'Real') return Number(cell.value) === Number(other.value);
        return cell.value === other.value;
    });
}
function patch(request) {
    const current = state(), changes = request.changes;
    if ((current?.stateId ?? null) !== (request.expectedStateId ?? null))
        return { conflict: true, state: current };
    if (!current || !changes || changes.requiresDatabase || !sameCheckpoint(current.checkpoint, changes.from)
        || current.checkpoint.mapGeometryStartedUtc !== (changes.from.mapGeometryStartedUtc ?? null))
        throw new Error('Cache patch does not cover the current database.');
    const through = checkpoint(changes.through);
    if (through.runId !== current.checkpoint.runId || through.schema !== current.checkpoint.schema ||
        through.startedUtc !== current.checkpoint.startedUtc || !Array.isArray(changes.tables))
        throw new Error('Cache patch requires a prepared database.');
    assertNoTriggers();
    const staged = new Map();
    let changed = !sameCheckpoint(current.checkpoint, through)
        || current.checkpoint.mapGeometryStartedUtc !== (through.mapGeometryStartedUtc ?? null);
    for (const part of changes.tables) {
        const names = columns.get(part.table);
        if (!names || staged.has(part.table) || !Array.isArray(part.columns) ||
            names.length !== part.columns.length || !names.every((x, i) => x === part.columns[i]) ||
            !Array.isArray(part.upserts) || !Array.isArray(part.deletions))
            throw new Error('Incomplete confirmed-cache table patch.');
        const deleted = new Set(), inserted = new Map();
        for (const key of part.deletions) {
            if (typeof key !== 'string' || deleted.has(key)) throw new Error('Invalid cache deletion identity.');
            deleted.add(key);
        }
        for (const row of part.upserts) {
            if (!row || typeof row.key !== 'string' || inserted.has(row.key) || deleted.has(row.key) ||
                !Array.isArray(row.values) || row.values.length !== names.length)
                throw new Error('Invalid complete cache row.');
            const bound = row.values.map(bindCell);
            if (bound[names.indexOf('Id')] !== row.key) throw new Error('Cache row identity does not match its primary key.');
            inserted.set(row.key, { row, bound });
        }
        for (const key of new Set([...deleted, ...inserted.keys()])) {
            const old = tableRows(part.table, 'WHERE Id=?', [key]).upserts[0];
            if (inserted.has(key) ? !sameRow(old, inserted.get(key).row) : !!old) changed = true;
        }
        staged.set(part.table, { names, deleted, inserted });
    }
    if (!changed) return { conflict: false, changed: false, state: current };
    for (const table of [...tables].reverse()) {
        const part = staged.get(table);
        if (!part) continue;
        for (const key of new Set([...part.deleted, ...part.inserted.keys()]))
            db.exec({ sql: `DELETE FROM ${quote(table)} WHERE Id=?`, bind: [key] });
    }
    for (const table of tables) {
        const part = staged.get(table);
        if (!part) continue;
        const statement = db.prepare(`INSERT INTO ${quote(table)} (${part.names.map(quote).join(',')}) VALUES(${part.names.map(() => '?').join(',')})`);
        try {
            for (const { bound } of part.inserted.values()) { statement.bind(bound); statement.step(); statement.reset(true); }
        } finally { statement.finalize(); }
    }
    if (rows('PRAGMA foreign_key_check').length) throw new Error('Cache patch has inconsistent relationships.');
    const next = { stateId: crypto.randomUUID(), checkpoint: through };
    const hasStampColumn = !!scalar(`SELECT count(*) FROM pragma_table_info('${metadataTable}') WHERE name='MapGeometryStartedUtc'`);
    writeState(next, hasStampColumn);
    return { conflict: false, changed: true, state: next };
}
function inspect() {
    const current = state();
    if (!current) return { state: null };
    // TEXT casts preserve SQLite's full integer range across structured clone/JSON.
    const integer = sql => BigInt(scalar(sql));
    const logicalBytes = integer('SELECT CAST(page_count AS TEXT) FROM pragma_page_count')
        * integer('SELECT CAST(page_size AS TEXT) FROM pragma_page_size');
    const counts = tables.map(table => ({ table, rows: integer(`SELECT CAST(count(*) AS TEXT) FROM ${quote(table)}`).toString() }));
    return { state: current, logicalBytes: logicalBytes.toString(), tables: counts,
        domainRows: counts.reduce((sum, item) => sum + BigInt(item.rows), 0n).toString() };
}
function query(request, observation = null) {
    const current = state(observation);
    if (!current) throw new Error('A complete confirmed-cache database has not been installed.');
    if (request.expectedStateId && request.expectedStateId !== current.stateId)
        return { conflict: true, state: current, payload: null };
    return { conflict: false, state: current, payload: extractNamedQuery(db, sqlite, request, observation, clock) };
}
function readPersistent(action, observation = null) {
    return withDatabase(() => openDatabase(observation), () => transaction('BEGIN', action));
}
async function operate(request, observation) {
    const writing = request.operation === 'install' || request.operation === 'patch';
    const release = await readRelease(writing);
    const installation = request.operation === 'prepare-install' || request.operation === 'install';
    const explicit = installation && request.currentRuntimeInstallation === true;
    if (release && release !== applicationVersion && !explicit) throw new ReleaseRejected();
    // The vendor xAccess folds any failing file lookup into absent. Check the
    // owned journal with direct OPFS first so observed permission/I/O failures
    // cannot bypass the normal SQLite hot-journal path.
    if (release === applicationVersion) await fileIfPresent(journalName);
    if (request.operation === 'install') return install(request, release, explicit);
    // Only genuine absence/invalidity can be cold. An OPFS or SQLite lock,
    // permission failure or lost worker never takes this branch.
    const present = release === applicationVersion && await fileIfPresent(databaseName);
    if (!release && ['state', 'prepare-install', 'inspect'].includes(request.operation)) {
        const existing = await fileIfPresent(databaseName);
        if (existing) await requireReleased(existing);
    }
    if (request.operation === 'prepare-install') {
        prepared = null;
        const current = present ? readPersistent(state) : null;
        prepared = { explicit, release, stateId: current?.stateId ?? null };
        return current;
    }
    if (!present) {
        if (request.operation === 'state') return null;
        if (request.operation === 'inspect') return { state: null };
        throw new Error('The local cache is unready.');
    }
    switch (request.operation) {
        case 'state': return readPersistent(state);
        case 'inspect': return readPersistent(inspect);
        case 'patch': return withDatabase(openDatabase, () => {
            db.exec('PRAGMA foreign_keys=OFF');
            const result = transaction('BEGIN IMMEDIATE', () => patch(request),
                () => ({ conflict: true, state: null }));
            if (!result.conflict && result.changed) validatedStateId = result.state.stateId;
            return result;
        });
        case 'query': return readPersistent(() => query(request, observation), observation);
        default: throw new Error('Unknown confirmed-cache operation.');
    }
}
self.onmessage = event => {
    const message = event.data;
    if (typeof message?.generation !== 'string') return;
    if (message.type === 'hello' && generation === undefined) {
        generation = message.generation;
        // Handler is installed; no SQLite initialization or request execution
        // has taken place. This separates required module load from I/O faults.
        self.postMessage({ type: 'loaded', generation, applicationVersion });
        return;
    }
    if (message.type !== 'request') return;
    const header = { id: message.id, generation: message.generation, applicationVersion };
    if (message.applicationVersion !== applicationVersion || message.generation !== generation) {
        self.postMessage({ ...header, control: 'version' });
        return;
    }
    const request = message.request;
    const observed = namedRead(request), arrived = observed ? clock() : 0;
    const counts = observed ? { statements: 0, rows: 0, cells: 0, sourceValues: 0, namedRows: 0, extractionMs: 0 } : null;
    let started = 0, queue = 0, initialization = false;
    const summary = () => observed ? workerSummary({ executionMs: clock() - started, queueMs: queue, ...counts }) : undefined;
    // Check identity before queuing body work. Post the reply inside the chain:
    // a fatal release failure ends this generation, not just its one request.
    void enqueue(async () => {
        if (dead) return;
        if (observed) { started = clock(); queue = started - arrived; }
        try {
            initialization = !root;
            await ensureSQLite();
            initialization = false;
            const mode = ['patch', 'install'].includes(request.operation) ? 'exclusive' : 'shared';
            const result = await navigator.locks.request(cacheAdmission, { mode }, () => operate(request, counts));
            if (request.operation === 'query') {
                try {
                    self.postMessage({ ...header, query: request.name, result, workerSummary: summary() },
                        result.payload === null ? [] : [result.payload]);
                } catch (error) { throw new ClassifiedCacheFailure('postMessage', error); }
            } else self.postMessage({ ...header, result, workerSummary: summary() });
        } catch (error) {
            const control = error instanceof RequiredCacheCode ? 'required-code'
                : error instanceof ReleaseRejected ? 'version' : null;
            if (control) {
                dead = true;
                self.postMessage({ ...header, control });
                return;
            }
            const classified = error instanceof ClassifiedCacheFailure;
            const encoding = error instanceof NamedPayloadEncodingError;
            const originError = classified ? error.originError : encoding && error.cause ? error.cause : error;
            const code = originError?.resultCode;
            const releaseFailed = (classified && error.stage === 'release') || (Number.isInteger(code) && sqlite && (
                code === sqlite.capi.SQLITE_IOERR_UNLOCK || code === sqlite.capi.SQLITE_IOERR_CLOSE));
            const stage = releaseFailed ? 'release' : error instanceof UnsupportedCachePlatform ? 'unsupported'
                // The vendor's xLock defaults to SQLITE_BUSY for some unknown
                // failures. Preserve its raw numeric code, not a contention claim.
                : initialization ? 'initialize' : classified ? error.stage
                    : encoding ? 'encode' : 'request';
            dead = releaseFailed || initialization;
            self.postMessage({ ...header, dead, error: true,
                failure: captureFailure(originError, 'Worker', stage, request, message.id, stage !== 'unsupported'), workerSummary: summary() });
        }
    });
};
