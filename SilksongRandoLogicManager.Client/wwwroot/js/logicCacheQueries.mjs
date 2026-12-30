// Fixed local result layouts paired with LocalNamedReadReader. Nothing here owns
// storage, synchronization or feature admission. Every section writes as it reads.
const quote = name => `"${name.replaceAll('"', '""')}"`;
const vocabulary = ['Predicates', 'Crests', 'Methods', 'Items', 'Countables', 'Souls'];
const children = ['Subrooms', 'RoomTransitions', 'SubroomConnections', 'CheckLocations', 'RequirementExplanations'];
const orderedChildren = new Set([...children, ...vocabulary.map(x => `Requirement${x}`), 'ReelbugGroups']);
const uuid = value => typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
const utf8 = new TextEncoder();

export class NamedPayloadEncodingError extends Error {}
class Writer {
    bytes = new Uint8Array(4096);
    view = new DataView(this.bytes.buffer);
    used = 0;
    reserve(n) {
        const at = this.used, end = at + n;
        // .NET byte[] and the signed widths used by this layout.
        if (end > 0x7fffffff) throw new NamedPayloadEncodingError('The named local result exceeds the byte-array boundary.');
        if (end > this.bytes.length) {
            try {
                const next = new Uint8Array(Math.max(end, Math.min(this.bytes.length * 2, 0x7fffffff)));
                next.set(this.bytes);
                this.bytes = next;
                this.view = new DataView(next.buffer);
            } catch (cause) { throw new NamedPayloadEncodingError('Could not allocate the named local result.', { cause }); }
        }
        this.used = end;
        return at;
    }
    byte(x) { const at = this.reserve(1); this.view.setUint8(at, x); }
    int(x) { const at = this.reserve(4); this.view.setInt32(at, x, true); }
    long(x) { const at = this.reserve(8); this.view.setBigInt64(at, x, true); }
    real(x) {
        if (x === null) this.byte(0);
        else if (typeof x === 'bigint') { this.byte(1); this.long(x); }
        else {
            this.byte(2);
            const at = this.reserve(8);
            this.view.setFloat64(at, x === 0 ? 0 : x, true); // Former Number.toString normalized -0.
        }
    }
    text(x) {
        if (x === null) { this.int(-1); return; }
        // The pinned SQLite getString already decodes the source with TextDecoder.
        if (!x.length) { this.int(0); return; }
        const at = this.reserve(4);
        // Common ASCII path needs one byte per code unit, not a temporary array.
        for (let offset = 0; offset < x.length;) {
            const start = this.reserve(x.length - offset);
            const result = utf8.encodeInto(x.slice(offset), this.bytes.subarray(start));
            this.used = start + result.written;
            if (result.read === 0) {
                this.reserve(Math.max(4, this.bytes.length - start + 1));
                this.used = start;
            }
            offset += result.read;
        }
        this.view.setInt32(at, this.used - at - 4, true);
    }
    list(emit) {
        const at = this.reserve(4);
        const count = emit();
        if (count > 0x7fffffff) throw new NamedPayloadEncodingError('Too many named local rows.');
        this.view.setInt32(at, count, true);
    }
    finish() {
        try { return this.bytes.buffer.slice(0, this.used); }
        catch (cause) { throw new NamedPayloadEncodingError('Could not finish the named local result.', { cause }); }
    }
}

export function extractNamedQuery(db, sqlite, request, observation = null, clock = () => performance.now()) {
    const c = sqlite.capi, w = new Writer();
    function select(table, names, emit, where = '', bind = [], ordered = true) {
        const started = observation ? clock() : 0;
        if (observation) observation.statements++;
        const order = !ordered ? '' : ['Rooms', 'RoomGroups'].includes(table) ? 'ORDER BY SortOrder,FriendlyName,Id'
            : orderedChildren.has(table) ? 'ORDER BY SortOrder,Id' : '';
        const statement = db.prepare(`SELECT ${names.map(quote).join(',')} FROM ${quote(table)} ${where} ${order}`);
        try {
            if (bind.length) statement.bind(bind);
            const indexes = new Map(names.map((name, index) => [name, index]));
            function index(name) {
                const i = indexes.get(name);
                if (i === undefined) throw new Error('Missing named SQLite source column.');
                if (observation) observation.sourceValues++;
                return i;
            }
            function type(i) { return c.sqlite3_column_type(statement.pointer, i); }
            function invalid() { throw new Error('Invalid persisted named SQLite value.'); }
            function text(name, nullable = false) {
                const i = index(name), t = type(i);
                if (nullable && t === c.SQLITE_NULL) return null;
                if (t !== c.SQLITE_TEXT) return invalid();
                const value = statement.getString(i);
                if (typeof value !== 'string') return invalid();
                return value;
            }
            function integer(name, nullable = false) {
                const i = index(name), t = type(i);
                if (nullable && t === c.SQLITE_NULL) return null;
                if (t !== c.SQLITE_INTEGER) return invalid();
                return c.sqlite3_column_int64(statement.pointer, i);
            }
            const r = {
                text, integer,
                s(name) { w.text(text(name)); },
                n(name) { w.text(text(name, true)); },
                l(name) { w.long(integer(name)); },
                i(name) { const x = integer(name); if (x < -2147483648n || x > 2147483647n) invalid(); w.int(Number(x)); },
                b(name, nullable = false) {
                    const x = integer(name, nullable);
                    if (x !== null && x !== 0n && x !== 1n) invalid();
                    w.byte(x === null ? 2 : Number(x));
                    return x === 1n;
                },
                d(name, nullable = false) {
                    const i = index(name), t = type(i);
                    if (nullable && t === c.SQLITE_NULL) w.real(null);
                    else if (t === c.SQLITE_INTEGER) w.real(c.sqlite3_column_int64(statement.pointer, i));
                    else if (t === c.SQLITE_FLOAT) w.real(statement.getFloat(i));
                    else invalid();
                }
            };
            let count = 0;
            while (statement.step()) {
                if (observation) { observation.rows++; observation.cells += names.length; }
                emit(r, count++);
                if (observation) observation.namedRows++;
            }
            return count;
        } finally {
            try { statement.finalize(); }
            finally { if (observation) observation.extractionMs += clock() - started; }
        }
    }
    const list = (...args) => w.list(() => select(...args));
    const groupNames = ['Id','FriendlyName','SortOrder','ZoneReferenceText','ResolvedMapZoneId','IsVirtual','UpdatedUtc'];
    function groups(where = '', bind = []) {
        list('RoomGroups', groupNames, r => {
            r.s('Id'); r.s('FriendlyName'); r.i('SortOrder'); r.n('ZoneReferenceText');
            r.n('ResolvedMapZoneId'); r.b('IsVirtual'); r.s('UpdatedUtc');
        }, where, bind);
    }
    function definitions() {
        for (const kind of vocabulary) {
            const predicate = kind === 'Predicates', soul = kind === 'Souls', output = predicate ? 'OutputSyntax' : 'OutputValue';
            list(`Requirement${kind}`, ['Id','Name','Category','SortOrder','Aliases', ...(predicate ? ['InputSyntax'] : []), output,'Notes', ...(soul ? ['IntendedDifficulty'] : [])], r => {
                r.s('Id'); r.s('Name'); r.n('Category'); r.i('SortOrder'); r.s('Aliases');
                if (predicate) r.s('InputSyntax');
                r.s(output); r.s('Notes');
                if (soul) r.i('IntendedDifficulty');
            });
        }
    }
    function inventory(ordered, known = null, changed = null) {
        list('Rooms', ['Id','CacheFlagUtc','CompletionStatus'], r => {
            const id = r.text('Id'), flag = r.integer('CacheFlagUtc');
            w.text(id); w.long(flag); r.i('CompletionStatus');
            if (known && known.get(id.toUpperCase()) !== flag) changed.push(id);
        }, '', [], ordered);
    }
    const boundsNames = ['DisplayMinX','DisplayMinY','DisplayMaxX','DisplayMaxY'];
    const metadataNames = ['InGameId','InGamePositionX','InGamePositionY','InGamePositionZ','LocalPositionX','LocalPositionY','LocalPositionZ','AnnotationSceneUnitX','AnnotationSceneUnitY'];
    const metadata = r => {
        r.n('InGameId');
        for (let i = 1; i < metadataNames.length; i++) r.d(metadataNames[i], true);
    };
    const imageNames = ['SceneMinX','SceneMinY','SceneMaxX','SceneMaxY','SceneImagePixelsPerUnitX','SceneImagePixelsPerUnitY',
        'SceneImagePixelOffsetX','SceneImagePixelOffsetY','UseSceneImage','UseUploadedSceneImage','IsSceneImageStale','SceneImageOriginalHash','SceneImageCropHash'];

    switch (request.name) {
        case 'inventory': inventory(false); break;
        case 'vocabulary': definitions(); break;
        case 'catalogue': {
            if (!Array.isArray(request.knownRooms)) throw new Error('Missing retained Room observations.');
            const known = new Map(), changed = [];
            for (const room of request.knownRooms) {
                if (!uuid(room.id) || typeof room.cacheFlagUtc !== 'string' || !/^[0-9]+$/.test(room.cacheFlagUtc) ||
                    known.has(room.id.toUpperCase())) throw new Error('Invalid retained Room observation.');
                known.set(room.id.toUpperCase(), room.cacheFlagUtc.length > 1 && room.cacheFlagUtc[0] === '0' ? null : BigInt(room.cacheFlagUtc));
            }
            inventory(true, known, changed);
            groups();
            definitions();
            list('ReelbugGroups', ['Id','Name','SortOrder','OutputValue','Comment'], r => {
                r.s('Id'); r.s('Name'); r.i('SortOrder'); r.n('OutputValue'); r.n('Comment');
            });
            function selected(table, names, emit) {
                w.list(() => {
                    const key = table === 'Rooms' ? 'Id' : 'RoomId';
                    let count = 0;
                    for (let at = 0; at < changed.length; at += 100) {
                        const batch = changed.slice(at, at + 100);
                        count += select(table, names, (r, index) => emit(r, count + index),
                            `WHERE ${key} IN (${batch.map(() => '?').join(',')})`, batch);
                    }
                    return count;
                });
            }
            const owners = new Map();
            selected('Rooms', ['Id','CacheFlagUtc','IsArchived','FriendlyName','ReferenceId','InGameId','RoomGroupId','SortOrder','CompletionStatus',
                'UseSceneImage','UseUploadedSceneImage','IsSceneImageStale','SceneImagePixelsPerUnitX','SceneImagePixelsPerUnitY'], (r, index) => {
                const id = r.text('Id');
                owners.set(id.toUpperCase(), index);
                w.text(id); r.l('CacheFlagUtc'); r.b('IsArchived'); r.s('FriendlyName'); r.s('ReferenceId'); r.n('InGameId');
                r.n('RoomGroupId'); r.i('SortOrder'); r.i('CompletionStatus');
                r.b('UseSceneImage'); r.b('UseUploadedSceneImage'); r.b('IsSceneImageStale');
                r.d('SceneImagePixelsPerUnitX', true); r.d('SceneImagePixelsPerUnitY', true);
            });
            function owner(r) {
                const index = owners.get(r.text('RoomId').toUpperCase());
                if (index === undefined) throw new Error('Global-purpose row lacks its selected owner.');
                w.int(index);
            }
            const requirements = (r, archived) => w.text(archived ? null : r.text('Requirements'));
            selected('RoomTransitions', ['Id','RoomId','IsArchived','Alias','DestinationRoomReferenceText','DestinationTransitionAliasText',
                'ResolvedDestinationRoomId','ResolvedDestinationTransitionId','Requirements'], r => {
                owner(r); r.s('Id'); const archived = r.b('IsArchived'); r.s('Alias');
                r.n('DestinationRoomReferenceText'); r.n('DestinationTransitionAliasText');
                r.n('ResolvedDestinationRoomId'); r.n('ResolvedDestinationTransitionId'); requirements(r, archived);
            });
            selected('SubroomConnections', ['Id','RoomId','IsArchived','Requirements'], r => {
                owner(r); r.s('Id'); requirements(r, r.b('IsArchived'));
            });
            selected('CheckLocations', ['Id','RoomId','IsArchived','FriendlyName','Requirements'], r => {
                owner(r); r.s('Id'); const archived = r.b('IsArchived'); r.s('FriendlyName'); requirements(r, archived);
            });
            break;
        }
        case 'maps': {
            const bounds = r => { for (const name of boundsNames) r.d(name, true); };
            list('Maps', ['Id','MapWidth','MapHeight','PixelsPerUnit'], r => {
                r.s('Id'); r.d('MapWidth'); r.d('MapHeight'); r.d('PixelsPerUnit');
            });
            list('MapZones', ['Id','MapId','InGameId',...boundsNames], r => {
                r.s('Id'); r.s('MapId'); r.s('InGameId'); bounds(r);
            });
            list('MapPieces', ['Id','MapZoneId','InGameId','PieceName','RoomReferenceText','ResolvedRoomId',...boundsNames,'DisplayZ','IsDisplayed','DisplayOutline'], r => {
                r.s('Id'); r.s('MapZoneId'); r.s('InGameId'); r.s('PieceName'); bounds(r); r.d('DisplayZ', true);
                r.b('IsDisplayed'); r.n('DisplayOutline'); r.n('RoomReferenceText'); r.n('ResolvedRoomId');
            });
            list('MapArtwork', ['Id','ImageSha256'], r => { r.s('Id'); r.s('ImageSha256'); });
            break;
        }
        case 'room': {
            if (!uuid(request.roomId)) throw new Error('Invalid local Room identity.');
            const bind = [request.roomId];
            let rooms;
            w.list(() => rooms = select('Rooms', ['Id','CacheFlagUtc','UpdatedUtc','IsArchived','FriendlyName','ReferenceId','InGameId','Contributors','Comments',
                'RoomGroupId','SortOrder','CompletionStatus',...imageNames], r => {
                r.s('Id'); r.l('CacheFlagUtc'); r.s('UpdatedUtc'); r.b('IsArchived');
                r.s('FriendlyName'); r.s('ReferenceId'); r.n('InGameId'); r.n('Contributors'); r.n('Comments');
                r.n('RoomGroupId'); r.i('SortOrder'); r.i('CompletionStatus'); r.d('SceneMinX'); r.d('SceneMinY');
                r.d('SceneMaxX', true); r.d('SceneMaxY', true);
                r.d('SceneImagePixelsPerUnitX', true); r.d('SceneImagePixelsPerUnitY', true);
                r.d('SceneImagePixelOffsetX', true); r.d('SceneImagePixelOffsetY', true);
                r.b('UseSceneImage'); r.b('UseUploadedSceneImage'); r.b('IsSceneImageStale');
                r.n('SceneImageOriginalHash'); r.n('SceneImageCropHash');
            }, 'WHERE Id=? COLLATE NOCASE', bind));
            const where = 'WHERE RoomId=? COLLATE NOCASE';
            if (!rooms) {
                for (const table of children) list(table, ['Id','RoomId'], r => { r.s('RoomId'); r.s('Id'); }, where, bind);
                break;
            }
            const common = ['Id','RoomId','UpdatedUtc','IsArchived','SortOrder'];
            const child = (table, names, emit) => list(table, [...common,...names], r => {
                r.s('RoomId'); r.s('Id'); r.s('UpdatedUtc'); r.b('IsArchived'); r.i('SortOrder'); emit(r);
            }, where, bind);
            child('RequirementExplanations', ['FriendlyName','ReferenceId','Link','Notes'], r => {
                r.s('FriendlyName'); r.s('ReferenceId'); r.s('Link'); r.s('Notes');
            });
            child('Subrooms', ['FriendlyName','ReferenceId','Notes','SceneUnitX','SceneUnitY','SceneUnitWidth','SceneUnitHeight','EnableAnnotation'], r => {
                r.s('FriendlyName'); r.s('ReferenceId'); r.n('Notes'); r.d('SceneUnitX', true); r.d('SceneUnitY', true);
                r.d('SceneUnitWidth', true); r.d('SceneUnitHeight', true); r.b('EnableAnnotation');
            });
            child('RoomTransitions', ['Alias','FriendlyName','SourceSubroomReferenceText','DestinationRoomReferenceText','DestinationTransitionAliasText',
                'Requirements','Notes','IsTodo','IsVerified','IsUnsafeArrival',...metadataNames,'EnableAnnotation','RequirementsParseSucceeded',
                'ResolvedSourceSubroomId','ResolvedDestinationRoomId','ResolvedDestinationTransitionId'], r => {
                r.s('Alias'); r.s('FriendlyName'); r.n('SourceSubroomReferenceText'); r.n('DestinationRoomReferenceText'); r.n('DestinationTransitionAliasText');
                r.s('Requirements'); r.s('Notes'); r.b('IsTodo'); r.b('IsVerified', true); r.b('IsUnsafeArrival'); metadata(r);
                r.b('EnableAnnotation'); r.b('RequirementsParseSucceeded', true);
                r.n('ResolvedSourceSubroomId'); r.n('ResolvedDestinationRoomId'); r.n('ResolvedDestinationTransitionId');
            });
            child('SubroomConnections', ['Alias','FriendlyName','SourceSubroomReferenceText','DestinationSubroomReferenceText','Requirements','Notes','IsTodo','IsVerified',
                'SceneUnitX','SceneUnitY','EnableAnnotation','RequirementsParseSucceeded','ResolvedSourceSubroomId','ResolvedDestinationSubroomId'], r => {
                r.s('Alias'); r.s('FriendlyName'); r.s('SourceSubroomReferenceText'); r.s('DestinationSubroomReferenceText');
                r.s('Requirements'); r.s('Notes'); r.b('IsTodo'); r.b('IsVerified', true); r.d('SceneUnitX', true); r.d('SceneUnitY', true);
                r.b('EnableAnnotation'); r.b('RequirementsParseSucceeded', true); r.n('ResolvedSourceSubroomId'); r.n('ResolvedDestinationSubroomId');
            });
            child('CheckLocations', ['FriendlyName','SubroomReferenceText','Requirements','Notes','LocationType','IsTodo','IsVerified',...metadataNames,
                'EnableAnnotation','RequirementsParseSucceeded','ResolvedSubroomId','Soul','ReelbugGroup'], r => {
                r.s('FriendlyName'); r.n('SubroomReferenceText'); r.s('Requirements'); r.s('Notes'); r.n('LocationType');
                r.b('IsTodo'); r.b('IsVerified', true); metadata(r); r.b('EnableAnnotation'); r.b('RequirementsParseSucceeded', true); r.n('ResolvedSubroomId'); r.n('Soul'); r.n('ReelbugGroup');
            });
            groups('WHERE Id IN (SELECT RoomGroupId FROM Rooms WHERE Id=? COLLATE NOCASE)', bind);
            list('Rooms', ['Id'], r => r.s('Id'));
            list('RoomGroups', ['Id'], r => r.s('Id'));
            break;
        }
        default: throw new Error('Unknown named confirmed-cache query.');
    }
    return w.finish();
}
