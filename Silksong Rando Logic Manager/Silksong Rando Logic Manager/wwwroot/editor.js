const roomZoneMapVisibilityKey = "silksong-rando-logic.room-map-context-visible";
const roomMapContextVisibilityKey = "silksong-rando-logic.room-context-panel-visible";
const roomMapContextHeightKey = "silksong-rando.v2.map-context-height";
const roomMapContextRatioMinimum = 5;
const roomMapContextRatioMaximum = 9;
const roomContextPreferenceStyle = document.getElementById("room-context-preferences");
const roomContextPreferences = { contextVisible: true, zoneVisible: true, ratioTerm: null };
const applyRoomContextPreferences = () => {
    if (!(roomContextPreferenceStyle instanceof HTMLStyleElement)) return;
    const ratio = Number.isFinite(roomContextPreferences.ratioTerm)
        ? Math.min(roomMapContextRatioMaximum, Math.max(roomMapContextRatioMinimum, roomContextPreferences.ratioTerm))
        : roomMapContextRatioMaximum;
    const contextDisplay = roomContextPreferences.contextVisible ? "block" : "none";
    const showToggleDisplay = roomContextPreferences.contextVisible ? "none" : "inline-block";
    const hideToggleDisplay = roomContextPreferences.contextVisible ? "inline-block" : "none";
    const zoneDisplay = roomContextPreferences.zoneVisible ? "flex" : "none";
    const dividerDisplay = roomContextPreferences.zoneVisible ? "block" : "none";
    const sceneBasis = roomContextPreferences.zoneVisible ? "0" : "100%";
    roomContextPreferenceStyle.textContent = `
:root { --room-map-context-ratio-term: ${ratio}; }
.room-editor-v2 .room-map-context-height-host { display: ${contextDisplay}; }
.room-editor-v2 .room-map-context-toggle-show { display: ${showToggleDisplay}; }
.room-editor-v2 .room-map-context-toggle-hide { display: ${hideToggleDisplay}; }
.room-editor-v2 .room-map-context > .room-context-zone-pane { display: ${zoneDisplay}; }
.room-editor-v2 .room-map-context > .room-context-divider { display: ${dividerDisplay}; }
.room-editor-v2 .room-map-context > .room-context-scene-pane { flex-basis: ${sceneBasis}; }
`;
};
const setRoomMapContextVisibility = visible => { roomContextPreferences.contextVisible = visible; applyRoomContextPreferences(); };
const setRoomZoneMapVisibility = visible => { roomContextPreferences.zoneVisible = visible; applyRoomContextPreferences(); };
const applyRoomMapContextRatio = value => { roomContextPreferences.ratioTerm = Number.isFinite(value) ? value : null; applyRoomContextPreferences(); };

// This parser-blocking script runs before blazor.web.js. Resolve browser-owned
// room-context composition before the prerendered document can first paint.
try { roomContextPreferences.contextVisible = sessionStorage.getItem(roomMapContextVisibilityKey) !== "false"; }
catch { roomContextPreferences.contextVisible = true; }
try { roomContextPreferences.zoneVisible = sessionStorage.getItem(roomZoneMapVisibilityKey) !== "false"; }
catch { roomContextPreferences.zoneVisible = true; }
try {
    const stored = localStorage.getItem(roomMapContextHeightKey);
    const value = stored === null || !stored.trim() ? Number.NaN : Number(stored);
    if (!Number.isFinite(value) || value < roomMapContextRatioMinimum || value > roomMapContextRatioMaximum) {
        localStorage.removeItem(roomMapContextHeightKey);
    } else {
        roomContextPreferences.ratioTerm = value;
    }
} catch { roomContextPreferences.ratioTerm = null; }
applyRoomContextPreferences();

window.focusAndSelect = (element) => {
    if (!element) {
        return;
    }

    element.focus();
    element.select();
};

/* V2 scene navigation is isolated to its mounted pane. It has no .NET callback
   or durable persistence. Its zone-pane preference is tab-local browser state. */
window.initializeV2SceneViewport = (svg, viewKey, ownerGeneration, placementCallback, useCurrentViewportBasis = false, settleKeyboardNudges = false, pointerReader = null) => {
    if (!(svg instanceof SVGElement)) return;
    // Test and legacy callers without an explicit owner generation remain a
    // browser-only owner; mounted V2 panes always provide the fourth argument.
    if (placementCallback === undefined && ownerGeneration && typeof ownerGeneration === "object") { placementCallback = ownerGeneration; ownerGeneration = 0; }
    const pane = svg.closest(".room-context-scene-pane");
    const authoringAllowed = () => pane?.dataset.sceneAuthoringAllowed === "true";
    let initial = String(svg.dataset.sceneInitialViewbox).split(" ").map(Number);
    if (!(pane instanceof HTMLElement) || initial.length !== 4 || !initial.every(Number.isFinite)) return;
    let state = svg.__v2SceneViewport;
    // Blazor may replace the image/control subtree after Apply or recapture while
    // retaining this SVG and room key. Reconcile those current nodes without
    // resetting the pane-local shown state or viewport lifecycle.
    if (useCurrentViewportBasis && (Number(svg.dataset.sceneOwnerGeneration) !== ownerGeneration || !svg.isConnected)) return;
    if (state?.key === viewKey && (!pointerReader || state.ownsOwner?.(ownerGeneration))) { state.reconcile?.(ownerGeneration, useCurrentViewportBasis ? initial : null); svg.closest(".room-editor-v2")?.[v2ChildInteractionOwnerKey]?.reconcileAttention?.(); return; }
    state?.dispose();
    const parse = value => String(value).split(" ").map(Number), apply = view => svg.setAttribute("viewBox", view.join(" "));
    const clamp = view => { const width = Math.min(initial[2], Math.max(initial[2] / 8, view[2])), height = width * initial[3] / initial[2]; return [Math.max(initial[0], Math.min(initial[0] + initial[2] - width, view[0])), Math.max(initial[1], Math.min(initial[1] + initial[3] - height, view[1])), width, height]; };
    const point = (x, y) => { const value = svg.createSVGPoint(); value.x = x; value.y = y; return value.matrixTransform(svg.getScreenCTM().inverse()); };
    // A reused SVG can receive a new room owner before an earlier marker command
    // settles. Marker-command continuations may update only their owner generation.
    const generation = (Number(svg.__v2SceneViewportGeneration) || 0) + 1;
    svg.__v2SceneViewportGeneration = generation;
    let down = null, imageShown = true, zoneShown = true, selected = null, armed = null, nudgeTail = Promise.resolve(), nudgeGeometry = null, nudgeEpoch = 0, active = true, draft = null, failedMarker = null, frameVisual = null, relationshipThreads = [], currentOwnerGeneration = ownerGeneration;
    const layers = { subroom: true, exit: true, check: true }, layerEpochs = { subroom: 0, exit: 0, check: 0 };
    const cancelledArms = { subroom: false, exit: false, check: false };
    let explicitIntent = null, capturedIntent = null;
    let latestArmRevision = -1, latestSelectionRevision = -1;
    const category = kind => kind === "connection" ? "exit" : kind;
    const visibleKind = kind => layers[category(kind)] === true;
    const visibleItem = item => !!item && visibleKind(item.dataset.sceneSelectionKind);
    const layerOperation = kind => { const key = category(kind), epoch = layerEpochs[key]; return currentOperation(() => layerEpochs[key] === epoch && layers[key]); };
    const ownsCurrentGeneration = () => active && svg.__v2SceneViewportGeneration === generation;
    // Every scene-owned async continuation captures this owner generation. This
    // is deliberately local to the named scene browser owner: a route/SVG-owner
    // replacement or disposal invalidates all prior completions without creating
    // a global async framework or changing command admission.
    const currentOperation = (operationIsCurrent = () => true) => {
        const operationGeneration = generation;
        return () => ownsCurrentGeneration() && operationGeneration === generation && operationIsCurrent();
    };
    // Every .NET scene callback carries the mounted page owner. The page repeats
    // this admission before any transient-state mutation or durable command.
    const callback = (method, ...args) => placementCallback?.invokeMethodAsync(method, viewKey, currentOwnerGeneration, ...args);
    // Passive synchronous presentation handoff only. The child owner owns
    // projection/cleanup; this owner remains the sole gesture/selection owner.
    const attentionRoot = svg.closest(".room-editor-v2");
    const syncAttention = () => { attentionRoot?.[v2ChildInteractionOwnerKey]?.syncAttention?.(); };
    // Pointer-up clears `down`, but a committed marker drag is allowed to retain
    // its browser visual until its one command/refresh settles. Track that visual
    // separately so replacing or disposing this room owner cannot strand it.
    const markerVisuals = new Set();
    const pointerDrops = new Map();
    let pointerRevision = 0, pointerRetryEpoch = 0, unconfirmedPointer = null, pointerSelection = null;
    const cancelledPointerIds = new Set();
    const consumePointerRelease = pointerId => { if (pointerReader) cancelledPointerIds.add(pointerId); };
    const pointerKey = (kind, id) => `${kind}:${id.toLowerCase()}`;
    const ownsPointerTarget = item => pointerReader && item && pointerDrops.has(pointerKey(item.dataset.sceneSelectionKind, item.dataset.sceneId));
    const pointerPreview = (kind, id) => {
        const value = kind && id && pointerDrops.get(pointerKey(kind, id));
        return value?.hasGeometry && !["unsent", "blocked", "unexecuted"].includes(value.state) ? value : null;
    };
    // Retained keyboard intent is independent of pointer visuals and selection.
    // No queued item is ever changed here. Only the current unqueued burst mutates.
    const keyboardDrafts = new Map(), keyboardNodes = new Set();
    let keyboardBurst = 0, keyboardTimer = null, keyboardCurrent = null, keyboardGate = "", keyboardStatusOwned = false;
    const keyboardPreview = id => {
        if (["blocked", "unsent"].includes(keyboardGate)) return null;
        const latest = [...keyboardDrafts.values()].reverse().find(x => x.entityId.toLowerCase() === id.toLowerCase());
        return latest && ["local", "queued", "unknown", "projection", "incorporated"].includes(latest.state) ? latest : null;
    };
    const markerVisual = id => { let found = null; markerVisuals.forEach(value => { if (value.id === id) found = value; }); return found; };
    const relationshipGeometry = thread => {
        const drag = pointerReader && down?.markerPose;
        const marker = (drag && drag.id === thread.markerId && drag.kind === thread.markerKind ? drag : null)
            || pointerPreview(thread.markerKind, thread.markerId) || keyboardPreview(thread.markerId) || markerVisual(thread.markerId), markerGeometry = marker ? { x: marker.x, y: marker.y } : thread.marker;
        const keyboardFrame = keyboardPreview(thread.frameId);
        const pointerFrame = pointerPreview("subroom", thread.frameId);
        const frameGeometry = pointerFrame ? { x: pointerFrame.x, y: pointerFrame.y, w: pointerFrame.width, h: pointerFrame.height } : keyboardFrame ? { x: keyboardFrame.x, y: keyboardFrame.y, w: keyboardFrame.width, h: keyboardFrame.height } : frameVisual?.item?.dataset?.sceneId?.toLowerCase() === thread.frameId ? frameVisual.geometry : thread.frame;
        return { marker: markerGeometry, frame: frameGeometry };
    };
    const renderRelationship = (thread, markerOverride = null, frameOverride = null) => {
        const activeGeometry = relationshipGeometry(thread), marker = markerOverride || activeGeometry.marker, frame = frameOverride || activeGeometry.frame;
        const right = frame.x + frame.w, top = frame.y + frame.h;
        const inside = marker.x >= frame.x && marker.x <= right && marker.y >= frame.y && marker.y <= top;
        thread.node.style.display = inside || !layers.subroom || !visibleKind(thread.markerKind) ? "none" : "";
        thread.node.setAttribute("x1", marker.x); thread.node.setAttribute("y1", -marker.y);
        thread.node.setAttribute("x2", Math.max(frame.x, Math.min(right, marker.x))); thread.node.setAttribute("y2", -Math.max(frame.y, Math.min(top, marker.y)));
    };
    const rebuildRelationships = () => {
        relationshipThreads = [...(svg.querySelectorAll?.("[data-scene-relationship-thread=true]") || [])].map(node => ({
            node, markerId: node.dataset.sceneThreadMarkerId?.toLowerCase(), frameId: node.dataset.sceneThreadFrameId?.toLowerCase(),
            markerKind: svg.querySelector(`[data-scene-layout-marker][data-scene-id='${node.dataset.sceneThreadMarkerId}']`)?.dataset.sceneSelectionKind,
            marker: { x: Number(node.dataset.sceneThreadMarkerX), y: Number(node.dataset.sceneThreadMarkerY) },
            frame: { x: Number(node.dataset.sceneThreadFrameX), y: Number(node.dataset.sceneThreadFrameY), w: Number(node.dataset.sceneThreadFrameWidth), h: Number(node.dataset.sceneThreadFrameHeight) }
        })).filter(thread => thread.markerId && thread.frameId && [thread.marker.x, thread.marker.y, thread.frame.x, thread.frame.y, thread.frame.w, thread.frame.h].every(Number.isFinite) && thread.frame.w > 0 && thread.frame.h > 0);
        relationshipThreads.forEach(thread => renderRelationship(thread));
    };
    const updateMarkerRelationships = (id, geometry = null) => { relationshipThreads.forEach(thread => { if (thread.markerId === id.toLowerCase()) renderRelationship(thread, geometry); }); syncAttention(); };
    const updateFrameRelationships = (id, geometry = null) => { relationshipThreads.forEach(thread => { if (thread.frameId === id.toLowerCase()) renderRelationship(thread, null, geometry); }); syncAttention(); };
    const settleMarkerVisual = item => { const id = item.dataset.sceneId.toLowerCase(), visual = [...markerVisuals].find(value => value.id === id); item.style.transform=""; if (visual) { visual.item.style.transform=""; markerVisuals.delete(visual); updateMarkerRelationships(visual.id); } };
    const clearMarkerVisuals = () => { markerVisuals.forEach(value => value.item.style.transform=""); markerVisuals.clear(); syncAttention(); };
    const reset = pane.querySelector("[data-scene-reset-view=true]"), status = pane.querySelector("[data-scene-status-text=true]"), retryButton = pane.querySelector("[data-scene-marker-retry=true]");
    let layerControls = [];
    let image = svg.querySelector?.("[data-scene-layout-image=true]"), imageToggle = pane.querySelector("[data-scene-image-toggle=true]"), zoneToggle = pane.querySelector("[data-scene-zone-toggle=true]");
    const applyLayers = () => {
        svg.querySelectorAll("[data-scene-selection-kind]").forEach(item => item.style.display = visibleItem(item) ? "" : "none");
        for (const { node, key } of layerControls) {
            const shown = key ? layers[key] : Object.values(layers).every(Boolean);
            const label = `${shown ? "Hide" : "Show"} ${!key ? "annotations" : key === "subroom" ? "subrooms" : key === "exit" ? "exits and connections" : "check locations and enemies"}`;
            node.setAttribute("aria-pressed", String(shown)); node.setAttribute("aria-label", label); node.setAttribute("title", label);
        }
        relationshipThreads.forEach(thread => renderRelationship(thread));
        syncAttention();
    };
    const setLayer = (kind, shown) => {
        const key = category(kind);
        if (!active || !(key in layers) || layers[key] === shown) return;
        if (!shown && settleKeyboardNudges) transferKeyboard();
        layers[key] = shown;
        if (!shown) {
            layerEpochs[key]++;
            cancelledArms[key] = true;
            if (category(explicitIntent?.kind) === key) explicitIntent = null;
            if (category(capturedIntent?.kind) === key) capturedIntent = null;
            if (category(armed?.kind) === key) { armed = null; clearDraft(); if (status) status.textContent = ""; svg.classList.remove("scene-layout-placement-armed"); svg.style.cursor = ""; }
            if (category(pointerSelection?.kind) === key) pointerSelection = null;
            if (category(selected?.dataset.sceneSelectionKind) === key) { selected.classList.remove("selected"); selected = null; nudgeEpoch++; nudgeGeometry = null; }
            const gestureKind = down?.drawStart ? "subroom" : down?.pointerTarget?.kind ?? (down?.frame || down?.drag)?.dataset.sceneSelectionKind;
            if (category(gestureKind) === key) cancelGesture();
            if (key === "subroom") {
                restoreFrameVisual(); clearSnap();
                // A different category's gesture is preserved; remove only the
                // now-ineligible frame targets/locks from its snap candidates.
                if (down?.frame && down.pointerTarget) refreshPointerSnapCandidates();
                else if (down?.candidates) down.candidates = candidates(down.frame);
            }
            for (const visual of [...markerVisuals]) if (category(visual.item.dataset.sceneSelectionKind) === key) { visual.item.style.transform = ""; markerVisuals.delete(visual); }
            if (category(failedMarker?.kind) === key) clearFailure();
        }
        applyLayers();
        callback("SetSceneLayerVisibilityAsync", key, shown)?.catch(() => {});
    };
    const bindLayerControls = () => {
        for (const { node, click } of layerControls) node.removeEventListener("click", click);
        layerControls = [...pane.querySelectorAll("[data-scene-layer-toggle], [data-scene-annotation-toggle=true]")].map(node => {
            const key = node.dataset.sceneLayerToggle, click = () => {
                if (!active) return;
                if (key) setLayer(key, !layers[key]);
                else {
                    const shown = !Object.values(layers).every(Boolean);
                    for (const categoryKey of Object.keys(layers)) setLayer(categoryKey, shown);
                }
            };
            node.addEventListener("click", click); return { node, key, click };
        });
    };
    const clearDraft = () => { draft?.remove(); draft=null; };
    const keyboardSnapshot = () => ({ roomId: svg.dataset.sceneViewportKey, ownerGeneration: currentOwnerGeneration, drafts: [...keyboardDrafts.values()].map(x => ({ ...x })) });
    const paintKeyboard = () => {
        if (!settleKeyboardNudges || !ownsCurrentGeneration()) return;
        for (const node of keyboardNodes) node.style.transform = "";
        keyboardNodes.clear();
        for (const value of keyboardDrafts.values()) {
            const latest = keyboardPreview(value.entityId);
            if (latest !== value) continue;
            const item = svg.querySelector(`[data-scene-id='${value.entityId}'][data-scene-selection-kind]`);
            if (!item) continue;
            const frame = value.kind === "subroom";
            item.style.transform = `translate(${value.x - Number(frame ? item.dataset.sceneFrameX : item.dataset.sceneMarkerX)}px, ${-(value.y - Number(frame ? item.dataset.sceneFrameY : item.dataset.sceneMarkerY))}px)`;
            keyboardNodes.add(item);
        }
        const failed = [...keyboardDrafts.values()].some(x => x.state === "prequeueFailed");
        if (failed) {
            keyboardStatusOwned = true;
            if (status) status.textContent = "Movement was not saved. Retry retains the attempted position.";
            if (retryButton) retryButton.hidden = !!keyboardGate;
        } else {
            if (keyboardStatusOwned && status) status.textContent = armed ? armedInstruction(armed) : status.title;
            keyboardStatusOwned = false;
            if (retryButton && !failedMarker) retryButton.hidden = true;
        }
        relationshipThreads.forEach(thread => renderRelationship(thread)); syncAttention();
    };
    const finishKeyboardAdmission = (room, owner, burst, revision, result) => {
        const value = keyboardDrafts.get(burst);
        if (!ownsCurrentGeneration() || room !== svg.dataset.sceneViewportKey || owner !== currentOwnerGeneration || !value || value.revision !== revision) return false;
        if (result.state === "unaccepted") {
            if (revision !== 0 || value.state !== "capturing" || value.sequence != null) return false;
            keyboardDrafts.delete(burst);
            if (keyboardCurrent === value) keyboardCurrent = null;
            return true;
        }
        if (revision <= 0) return false;
        if (value.sequence != null) {
            if (value.sequence !== result.sequence || value.operationId !== result.operationId) return false;
            // Managed render/drain observation can arrive before the synchronous
            // admission returns. Acknowledge that exact ownership idempotently;
            // an older queued receipt must not regress recovery/incorporation.
            if (result.state === "queued" || value.state === "incorporated" || value.state === result.state) {
                if (keyboardCurrent === value) keyboardCurrent = null;
                return true;
            }
        } else if (!["admitting", "unknown", "prequeueFailed"].includes(value.state)) return false;
        Object.assign(value, result);
        if (value.state === "settled" || value.state === "resolved") value.state = "incorporated";
        if (keyboardCurrent === value) keyboardCurrent = null;
        paintKeyboard();
        return true;
    };
    const takeKeyboard = (retry = false) => {
        if (!settleKeyboardNudges || !ownsCurrentGeneration()) return { state: "unavailable" };
        if ([...keyboardDrafts.values()].some(x => x.state === "admitting" || x.state === "capturing" || x.state === "unknown" && x.sequence == null)) return { state: "blocked" };
        const failed = [...keyboardDrafts.values()].find(x => x.state === "prequeueFailed");
        if (failed && !retry) return { state: "blocked" };
        const value = retry ? failed : keyboardCurrent;
        if (!value) return { state: retry ? "blocked" : "clean" };
        clearTimeout(keyboardTimer); keyboardTimer = null;
        value.state = "admitting";
        return { state: "draft", draft: { ...value } };
    };
    const transferKeyboard = () => {
        if (!settleKeyboardNudges) return true;
        const taken = takeKeyboard();
        if (taken.state !== "draft") return taken.state === "clean";
        const value = taken.draft;
        let result;
        try { result = placementCallback.invokeMethod("AdmitKeyboardNudge", viewKey, currentOwnerGeneration, { ...value }); }
        catch {
            // The independent root/direct Room path inspects ownership. Another
            // call on this same callback dependency cannot prove no append.
            result = { state: "unknown" };
        }
        return finishKeyboardAdmission(svg.dataset.sceneViewportKey, currentOwnerGeneration, value.burst, value.revision, result) && result.state === "queued";
    };
    const observeKeyboard = (observations, gate) => {
        if (!ownsCurrentGeneration()) return;
        keyboardGate = gate;
        for (const observation of observations) {
            const value = keyboardDrafts.get(observation.burst);
            if (!value || value.revision !== observation.revision || (value.sequence != null && (value.sequence !== observation.sequence || value.operationId !== observation.operationId))) continue;
            value.sequence = observation.sequence; value.operationId = observation.operationId;
            if (value.sequence != null && keyboardCurrent === value) keyboardCurrent = null;
            if (observation.state === "settled" || observation.state === "resolved") value.state = "incorporated";
            else value.state = observation.state;
        }
        paintKeyboard();
    };
    const localNudge = event => {
        if (!authoringAllowed()) return;
        if (!ownsCurrentGeneration() || down || armed || !visibleItem(selected) || !["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key)) return;
        event.preventDefault();
        if (keyboardGate || [...keyboardDrafts.values()].some(x => ["prequeueFailed", "unsent", "unknown", "projection", "blocked", "capturing", "admitting"].includes(x.state))) return;
        const item = selected, kind = item.dataset.sceneSelectionKind, id = item.dataset.sceneId;
        if (keyboardCurrent && keyboardCurrent.entityId !== id && !transferKeyboard()) return;
        let value = keyboardCurrent;
        if (!value) {
            const frame = kind === "subroom", previous = keyboardPreview(id);
            value = { burst: ++keyboardBurst, revision: 0, kind, entityId: id,
                x: previous?.x ?? Number(frame ? item.dataset.sceneFrameX : item.dataset.sceneMarkerX),
                y: previous?.y ?? Number(frame ? item.dataset.sceneFrameY : item.dataset.sceneMarkerY),
                width: frame ? Number(item.dataset.sceneFrameWidth) : null, height: frame ? Number(item.dataset.sceneFrameHeight) : null, state: "capturing" };
            keyboardCurrent = value; keyboardDrafts.set(value.burst, value); // dirty BEFORE the managed capture
            try {
                if (placementCallback.invokeMethod("CaptureKeyboardNudge", viewKey, currentOwnerGeneration, { ...value }) !== true) { keyboardDrafts.delete(value.burst); keyboardCurrent = null; return; }
            } catch {
                // The return may be ambiguous, but no displacement was accepted.
                // Keep revision zero (no paint/timer) for exact root/Room cleanup.
                return;
            }
            value.state = "local";
        }
        const amount = event.shiftKey ? 5 : 1;
        value.x += event.key === "ArrowLeft" ? -amount : event.key === "ArrowRight" ? amount : 0;
        value.y += event.key === "ArrowDown" ? -amount : event.key === "ArrowUp" ? amount : 0;
        value.revision++;
        clearTimeout(keyboardTimer);
        const owner = currentOwnerGeneration;
        keyboardTimer = setTimeout(() => { keyboardTimer = null; if (ownsCurrentGeneration() && owner === currentOwnerGeneration) transferKeyboard(); }, 300);
        // Accepted typed intent and its quiet boundary survive a presentation fault.
        paintKeyboard();
    };
    // A resize cannot use a group translation: the body, each exterior target,
    // and the upright label all have distinct prospective geometry.  Keep their
    // durable attributes so cancellation/rejection can restore the exact frame.
    const frameParts = item => ({
        body: item.querySelector?.("[data-scene-frame-target='move']"), n: item.querySelector?.(".edge-n"), s: item.querySelector?.(".edge-s"), e: item.querySelector?.(".edge-e"), w: item.querySelector?.(".edge-w"),
        nw: item.querySelector?.(".corner-nw"), ne: item.querySelector?.(".corner-ne"), sw: item.querySelector?.(".corner-sw"), se: item.querySelector?.(".corner-se"), label: item.querySelector?.("text")
    });
    const captureFrameValues = item => {
        const values = [];
        const remember = (node, names) => { if (node) for (const name of names) values.push([node, name, node.getAttribute(name)]); };
        const parts = frameParts(item);
        remember(parts.body, ["x", "y", "width", "height"]);
        [parts.n, parts.s, parts.e, parts.w, parts.nw, parts.ne, parts.sw, parts.se].forEach(node => remember(node, ["x", "y", "width", "height"]));
        remember(parts.label, ["x", "y"]);
        return values;
    };
    const rememberFrameVisual = item => {
        if (frameVisual?.item === item) return frameVisual;
        restoreFrameVisual();
        // Labels are upright presentation, never frame geometry.  Restore their
        // durable coordinates, but never retain a prior SVG transform that could
        // vertically flip a label after an interrupted client-first resize.
        return frameVisual = { item, values: captureFrameValues(item), geometry: null, mode: null, reconciled: false };
    };
    const restoreFrameVisual = () => {
        if (!frameVisual) return;
        const frameId = frameVisual.item.dataset.sceneId;
        frameVisual.item.style.transform = "";
        if (frameVisual.reconciled || down?.pointerTarget?.node === frameVisual.item) {
            if (!pointerReader || frameVisual.item.matches("[data-scene-layout-frame=true]") && valid(frameVisual.item))
                applyFrameGeometry(frameVisual.item, { x: Number(frameVisual.item.dataset.sceneFrameX), y: Number(frameVisual.item.dataset.sceneFrameY), w: Number(frameVisual.item.dataset.sceneFrameWidth), h: Number(frameVisual.item.dataset.sceneFrameHeight) });
        } else {
            for (const [node, name, value] of frameVisual.values) {
                if (value === null) node.removeAttribute?.(name); else node.setAttribute(name, value);
            }
        }
        frameParts(frameVisual.item).label?.removeAttribute("transform");
        frameVisual = null;
        updateFrameRelationships(frameId);
    };
    const applyFrameGeometry = (item, value) => {
        const p = frameParts(item), x = value.x, y = value.y, w = value.w, h = value.h, top = -y - h, bottom = -y, middle = -y - h / 2;
        const set = (node, attrs) => { if (node) for (const [name, attribute] of Object.entries(attrs)) node.setAttribute(name, attribute); };
        set(p.body, { x, y: top, width: w, height: h });
        set(p.n, { x, y: top - 1, width: w, height: 1 }); set(p.s, { x, y: bottom, width: w, height: 1 });
        set(p.e, { x: x + w, y: top, width: 1, height: h }); set(p.w, { x: x - 1, y: top, width: 1, height: h });
        set(p.nw, { x: x - 1, y: top - 1, width: 2, height: 2 }); set(p.ne, { x: x + w - 1, y: top - 1, width: 2, height: 2 });
        set(p.sw, { x: x - 1, y: bottom - 1, width: 2, height: 2 }); set(p.se, { x: x + w - 1, y: bottom - 1, width: 2, height: 2 });
        set(p.label, { x: x + w / 2, y: middle });
        p.label?.removeAttribute("transform");
    };
    const showFrameVisual = (item, value, mode) => {
        rememberFrameVisual(item);
        frameVisual.geometry = value;
        frameVisual.mode = mode;
        if (mode === "move") {
            item.style.transform = `translate(${value.x - Number(item.dataset.sceneFrameX)}px, ${-(value.y - Number(item.dataset.sceneFrameY))}px)`;
        } else {
            item.style.transform = "";
            applyFrameGeometry(item, value);
        }
        updateFrameRelationships(item.dataset.sceneId, value);
    };
    const settleFrameVisual = (item, committed) => {
        if (!frameVisual || frameVisual.item.dataset.sceneId !== item.dataset.sceneId) return;
        if (!committed) { restoreFrameVisual(); return; }
        const currentItem = frameVisual.item;
        currentItem.style.transform = "";
        applyFrameGeometry(currentItem, { x: Number(currentItem.dataset.sceneFrameX), y: Number(currentItem.dataset.sceneFrameY), w: Number(currentItem.dataset.sceneFrameWidth), h: Number(currentItem.dataset.sceneFrameHeight) });
        frameVisual = null;
        updateFrameRelationships(currentItem.dataset.sceneId);
    };
    const pointerItem = value => svg.querySelector(`[data-scene-selection-kind='${value.kind}'][data-scene-id='${value.id}']`);
    const rememberPointerSelection = item => {
        if (pointerReader) pointerSelection = item ? { kind:item.dataset.sceneSelectionKind, id:item.dataset.sceneId.toLowerCase() } : null;
    };
    const rebindPointerSelection = () => {
        if (!pointerReader || !pointerSelection) return;
        const item = pointerItem(pointerSelection);
        const typedMatch = pane.dataset.sceneSelectedKind === pointerSelection.kind
            && pane.dataset.sceneSelectedId?.toLowerCase() === pointerSelection.id;
        if (item && item === selected && visibleKind(pointerSelection.kind)) {
            if (typedMatch) item.classList.add("selected");
            return;
        }
        // A replacement must still match both the local selection (not a
        // discarded drag) and the Room's rendered typed selection. Never focus.
        selected?.classList.remove("selected");
        if (visibleItem(item) && typedMatch) {
            selected = item;
            selected.classList.add("selected");
        } else { selected = null; pointerSelection = null; }
    };
    const restorePointerNode = value => {
        if (!value.node) return;
        const item = value.node;
        item.style.transform = "";
        if (value.kind === "subroom") applyFrameGeometry(item, { x: Number(item.dataset.sceneFrameX), y: Number(item.dataset.sceneFrameY), w: Number(item.dataset.sceneFrameWidth), h: Number(item.dataset.sceneFrameHeight) });
        value.node = null;
    };
    const paintPointerDrop = value => {
        const item = pointerItem(value);
        if (!item || !pointerPreview(value.kind, value.id)) { restorePointerNode(value); return; }
        if (value.node && value.node !== item) restorePointerNode(value);
        value.node = item;
        if (value.kind === "subroom") applyFrameGeometry(item, { x: value.x, y: value.y, w: value.width, h: value.height });
        else item.style.transform = `translate(${value.x - Number(item.dataset.sceneMarkerX)}px, ${Number(item.dataset.sceneMarkerY) - value.y}px)`;
    };
    const refreshPointerRelationships = () => { relationshipThreads.forEach(thread => renderRelationship(thread)); syncAttention(); };
    const receivePointerReceipt = (value, receipt, rendered) => {
        const key = pointerKey(value.kind, value.id);
        if (!ownsCurrentGeneration() || !svg.isConnected || Number(svg.dataset.sceneOwnerGeneration) !== value.owner
            || currentOwnerGeneration !== value.owner || pointerDrops.get(key) !== value || !receipt
            || receipt.attemptOwner !== value.attemptOwner || receipt.revision !== value.revision || receipt.kind !== value.kind || receipt.entityId.toLowerCase() !== value.id
            || value.sequence != null && (value.sequence !== receipt.sequence || value.operationId !== receipt.operationId)) return false;
        if (receipt.sequence != null) { value.sequence = receipt.sequence; value.operationId = receipt.operationId; }
        // The callback must never release an incorporated revision or roll back
        // a newer failure/render observation. Only this SVG's render can settle.
        if (!rendered && value.observedRender) return true;
        if (rendered) value.observedRender = true;
        if (receipt.geometry) { Object.assign(value, receipt.geometry); value.hasGeometry = true; }
        if (receipt.state === "prequeueFailed" && value.sequence == null) {
            restorePointerNode(value);
            pointerDrops.delete(key);
            if (value.kind !== "subroom" && pointerItem(value) && visibleKind(value.kind) && value.retryEpoch === pointerRetryEpoch)
                failure({ ...value, pointerRetry: true });
        } else if (rendered && (receipt.state === "settled" || receipt.state === "resolved")) {
            restorePointerNode(value);
            pointerDrops.delete(key);
        } else if (receipt.state !== "settled" && receipt.state !== "resolved") value.state = receipt.state;
        return true;
    };
    const inspectPointerDrop = value => {
        const { revision, kind, entityId, x, y, width, height, retryOf } = value;
        try { return pointerReader.invokeMethod("Inspect", viewKey, value.owner, { revision, kind, entityId, x, y, width, height, retryOf }); }
        catch { return null; }
    };
    const renderedPointerReceipts = () => JSON.parse(svg.dataset.scenePointerReceipts || "{}").receipts || [];
    const pointerReceiptPending = receipt => receipt.sequence != null && receipt.state !== "settled" && receipt.state !== "resolved";
    const reconcilePointerDrops = (receipts = null) => {
        if (!pointerReader || !ownsCurrentGeneration() || !svg.isConnected || Number(svg.dataset.sceneOwnerGeneration) !== currentOwnerGeneration) return;
        // Razor emitted this ledger with the same authoritative geometry/identity
        // datasets, even when a no-op retained every marker/frame DOM node.
        for (const receipt of receipts || renderedPointerReceipts()) {
            const id = receipt.entityId.toLowerCase(), key = pointerKey(receipt.kind, id);
            let value = pointerDrops.get(key);
            if (unconfirmedPointer?.id === id && unconfirmedPointer.kind === receipt.kind
                && unconfirmedPointer.attemptOwner === receipt.attemptOwner && unconfirmedPointer.revision === receipt.revision) {
                if (!value && receipt.state === "prequeueFailed") {
                    value = unconfirmedPointer;
                    pointerDrops.set(key, value);
                }
                clearPointerUnconfirmed();
            }
            // A replacement pane may paint/reserve admitted work (even without
            // a rendered target). It never inherits a callback, retry or selection.
            if (!value && pointerReceiptPending(receipt)) {
                value = { id, kind: receipt.kind, owner: currentOwnerGeneration, attemptOwner: receipt.attemptOwner, revision: receipt.revision };
                pointerDrops.set(key, value);
            }
            if (value && value.failureRender !== svg.dataset.scenePointerReceipts) {
                delete value.failureRender;
                receivePointerReceipt(value, receipt, true);
            }
        }
        // Razor may reuse a node for a different identity. Clear all obsolete
        // node ownership before painting any current targets, independent of order.
        pointerDrops.forEach(value => { if (value.node && value.node !== pointerItem(value)) restorePointerNode(value); });
        pointerDrops.forEach(paintPointerDrop);
    };
    const restoreDefinitePointerFailures = (room, owner, receipts) => {
        if (!pointerReader || !ownsCurrentGeneration() || !svg.isConnected || room !== viewKey
            || owner !== currentOwnerGeneration || Number(svg.dataset.sceneOwnerGeneration) !== owner) return;
        let restored = false;
        for (const receipt of receipts) {
            if (receipt.sequence == null || !receipt.operationId || !["blocked", "unsent", "unexecuted"].includes(receipt.state)) continue;
            const value = pointerDrops.get(pointerKey(receipt.kind, receipt.entityId));
            if (!value || !receivePointerReceipt(value, receipt, true)) continue;
            // Do not consume an older SVG batch that is already in the DOM and
            // awaiting its observer. Only the next authoritative batch advances.
            value.failureRender = svg.dataset.scenePointerReceipts;
            restorePointerNode(value);
            restored = true;
        }
        if (restored) { rebuildRelationships(); syncAttention(); }
    };
    // Receive the result even if the existing managed setup flight skips an
    // OnAfterRender rebind. The observer runs after the authoritative DOM batch,
    // not on transport success; our own presentation never writes this attribute.
    const pointerRender = pointerReader ? new MutationObserver(() => {
        if (!ownsCurrentGeneration() || !svg.isConnected || Number(svg.dataset.sceneOwnerGeneration) !== currentOwnerGeneration) return;
        const receipts = renderedPointerReceipts();
        if (!down?.pointerTarget && !pointerSelection && !pointerDrops.size && !unconfirmedPointer && !receipts.some(pointerReceiptPending)) return;
        validateActivePointer(true);
        rebindPointerSelection();
        rebuildRelationships();
        reconcilePointerDrops(receipts);
        repaintActivePointer();
        refreshPointerRelationships();
    }) : null;
    const submitPointerDrop = (kind, id, x, y, width = null, height = null, retryOf = null) => {
        id = id.toLowerCase();
        const key = pointerKey(kind, id), owner = currentOwnerGeneration;
        if (!ownsCurrentGeneration() || !svg.isConnected || Number(svg.dataset.sceneOwnerGeneration) !== owner || pointerDrops.has(key)) return;
        const drop = { revision: ++pointerRevision, kind, entityId: id, x, y, width, height, retryOf };
        const value = { ...drop, id, owner, attemptOwner: owner, retryEpoch: pointerRetryEpoch, state: "unknown", hasGeometry: true };
        pointerDrops.set(key, value);
        paintPointerDrop(value);
        refreshPointerRelationships();
        let receipt;
        try { receipt = placementCallback.invokeMethod("AdmitPointerDrop", viewKey, owner, drop); }
        catch { /* No proof. Inspect via the independent reference below. */ }
        // The synchronous admission has unwound, even after a null return.
        // Never ask the original callback to execute the command again.
        if (!receivePointerReceipt(value, receipt, false) && pointerDrops.get(key) === value
            && !receivePointerReceipt(value, inspectPointerDrop(value), false)) queueMicrotask(() => {
            if (!ownsCurrentGeneration() || !svg.isConnected || Number(svg.dataset.sceneOwnerGeneration) !== owner
                || currentOwnerGeneration !== owner || pointerDrops.get(key) !== value || value.sequence != null) return;
            if (!receivePointerReceipt(value, inspectPointerDrop(value), false)) {
                // Bounded local inspection could not prove rejection or admission.
                // Release only the browser claim; any actual append still has a Room
                // owner and a later render can adopt it without rerunning the gesture.
                restorePointerNode(value);
                pointerDrops.delete(key);
                if (value.retryEpoch === pointerRetryEpoch && !armed && !keyboardStatusOwned && !failedMarker && status) {
                    unconfirmedPointer = value;
                    status.textContent = "Movement could not be confirmed.";
                }
                reconcilePointerDrops();
            } else if (pointerDrops.get(key) === value) paintPointerDrop(value);
            refreshPointerRelationships();
        });
        if (!ownsCurrentGeneration() || currentOwnerGeneration !== owner || !svg.isConnected) return;
        if (pointerDrops.get(key) === value) paintPointerDrop(value);
        refreshPointerRelationships();
    };
    const armedInstruction = value => value?.kind === "subroom"
        ? "draw subroom rectangle; drag to the opposite corner, or press Escape to cancel"
        : value ? `place ${value.kind} annotation; click the scene, or press Escape to cancel` : "";
    const clearPointerUnconfirmed = () => { if (unconfirmedPointer && status && !armed && !keyboardStatusOwned && !failedMarker) status.textContent = status.title; unconfirmedPointer = null; };
    const clearFailure = () => { if (pointerReader) { pointerRetryEpoch++; clearPointerUnconfirmed(); } failedMarker=null; if(status && !armed) status.textContent=""; if(retryButton) retryButton.hidden=true; paintKeyboard(); };
    // The typed .NET identity is authoritative and deliberately survives a
    // nonrenderable item. The browser mirrors only currently rendered geometry.
    const notifySelection = item => { const valid=currentOperation(), owner=currentOwnerGeneration; const call=item ? placementCallback?.invokeMethodAsync("SelectSceneItemAsync",viewKey,owner,item.dataset.sceneSelectionKind,item.dataset.sceneId) : placementCallback?.invokeMethodAsync("ClearSceneSelectionAsync",viewKey,owner); call?.then(()=>{if(!valid()||owner!==currentOwnerGeneration)return;}).catch(()=>{}); };
    const failure = value => { failedMarker=value; if(status) status.textContent="marker save failed"; if(retryButton) retryButton.hidden=false; };
    const retryMarker = () => { if(settleKeyboardNudges && [...keyboardDrafts.values()].some(x=>x.state==="prequeueFailed"))return; const value=failedMarker; if(!value || !visibleKind(value.kind)) return; if (pointerReader) { if (!value.pointerRetry || !authoringAllowed() || !pointerItem(value)) return; clearFailure(); submitPointerDrop(value.kind,value.id,value.x,value.y,null,null,value.revision); return; } const valid=layerOperation(value.kind); callback("CommitMarkerDragAsync",value.kind,value.id,value.x,value.y).then(ok=>{if(valid()&&ok)clearFailure();}).catch(()=>{}); };
    // Image visibility is deliberately owned entirely by this named mounted-pane
    // owner. It has no .NET callback, command, map load, or projection work.
    const showImage = shown => { if (!active) return; imageShown = shown; if (image) image.style.display = shown ? "" : "none"; if (imageToggle) { imageToggle.setAttribute("aria-pressed", String(shown)); imageToggle.setAttribute("aria-label", shown ? "Hide scene image" : "Show scene image"); imageToggle.setAttribute("title", shown ? "Hide scene image" : "Show scene image"); } };
    // This named scene owner, rather than the legacy map child, owns the V2
    // tab-local split-pane preference.  Hiding retains the compatibility child
    // and its own browser state, but removes its pane and divider from layout.
    const setZoneVisible = shown => { if (!active) return; zoneShown = shown; setRoomZoneMapVisibility(shown); const context = pane.closest(".room-map-context"), zonePane = context?.querySelector?.(".room-context-zone-pane"), divider = context?.querySelector?.(".room-context-divider"); context?.classList.toggle("scene-layout-only", !shown); context?.classList.toggle("with-zone-map", shown); if (zonePane) { zonePane.hidden = !shown; zonePane.setAttribute("aria-hidden", String(!shown)); } if (divider) { divider.hidden = !shown; divider.setAttribute("aria-hidden", "true"); } if (zoneToggle) { zoneToggle.setAttribute("aria-pressed", String(shown)); zoneToggle.setAttribute("aria-label", shown ? "Hide zone map" : "Show zone map"); zoneToggle.setAttribute("title", shown ? "Hide zone map" : "Show zone map"); const icon=zoneToggle.querySelector("i"); if(icon){icon.classList.toggle("fa-chevron-left",shown);icon.classList.toggle("fa-chevron-right",!shown);} } };
    const resetView = () => { clearFailure(); apply(initial.slice()); };
    const wheel = event => { clearFailure(); event.preventDefault(); const current = parse(svg.getAttribute("viewBox")), at = point(event.clientX, event.clientY), pixels = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? svg.clientHeight : 1), factor = Math.exp(Math.max(-.06, Math.min(.06, pixels * .003))), width = Math.min(initial[2], Math.max(initial[2] / 8, current[2] * factor)), effective = width / current[2]; apply(clamp([at.x - (at.x - current[0]) * effective, at.y - (at.y - current[1]) * effective, width, width * initial[3] / initial[2]])); };
    const snapClass = "scene-layout-snap-target-edge", guideClass = "scene-layout-snap-guide";
    const clearSnap = (resetLocks=true) => { [...(svg.querySelectorAll?.(`.${snapClass}`) || [])].forEach(x => x.classList.remove(snapClass)); [...(svg.querySelectorAll?.(`.${guideClass}`) || [])].forEach(x => x.remove()); if (resetLocks && down) down.locks = {}; };
    const valid = item => ["sceneFrameX", "sceneFrameY", "sceneFrameWidth", "sceneFrameHeight"].every(k => Number.isFinite(Number(item.dataset[k]))) && Number(item.dataset.sceneFrameWidth)>0 && Number(item.dataset.sceneFrameHeight)>0;
    const candidates = excluded => { const result={x:[],y:[]}; const add=(value,axis,node,edge)=>result[axis].push({value,node,edge,id:node.dataset.sceneId}); const room=svg.querySelector?.(".scene-layout-room-bounds"); if(room){const x=Number(room.getAttribute("x")),top=-Number(room.getAttribute("y")),w=Number(room.getAttribute("width")),h=Number(room.getAttribute("height"));if(w>0&&h>0){add(x,"x",room,"l");add(x+w,"x",room,"r");add(top-h,"y",room,"b");add(top,"y",room,"t");}} svg.querySelectorAll?.("[data-scene-layout-frame=true]").forEach(frame=>{if(frame===excluded||!visibleItem(frame)||!valid(frame))return;const x=Number(frame.dataset.sceneFrameX),y=Number(frame.dataset.sceneFrameY),w=Number(frame.dataset.sceneFrameWidth),h=Number(frame.dataset.sceneFrameHeight);add(x,"x",frame,"l");add(x+w,"x",frame,"r");add(y,"y",frame,"b");add(y+h,"y",frame,"t");}); return result; };
    const scale = axis => { const m=svg.getScreenCTM?.(); const length=axis==="x"?Math.hypot(m?.a||0,m?.b||0):Math.hypot(m?.c||0,m?.d||0); return length>0?6/length:0; };
    const targetEdge = candidate => {
        if (candidate.node.classList?.contains("scene-layout-room-bounds")) return svg.querySelector?.(`[data-scene-snap-room-edge='${candidate.edge}']`);
        const pending = pointerPreview("subroom", candidate.node.dataset.sceneId);
        const edge = candidate.edge;
        if (pending && candidate.value !== (edge === "l" ? pending.x : edge === "r" ? pending.x + pending.width : edge === "b" ? pending.y : pending.y + pending.height)) return null;
        return candidate.node.querySelector?.(edge === "l" ? ".edge-w" : edge === "r" ? ".edge-e" : edge === "b" ? ".edge-s" : ".edge-n");
    };
    const renderSnap = (locked, axis) => { const target=targetEdge(locked); target?.classList.add(snapClass); if(!document.createElementNS)return;const line=document.createElementNS("http://www.w3.org/2000/svg","line");line.classList.add(guideClass);if(axis==="x"){line.setAttribute("x1",locked.value);line.setAttribute("x2",locked.value);line.setAttribute("y1",-Number(svg.dataset.sceneMinY));line.setAttribute("y2",-Number(svg.dataset.sceneMaxY));}else{const y=-locked.value;line.setAttribute("x1",Number(svg.dataset.sceneMinX));line.setAttribute("x2",Number(svg.dataset.sceneMaxX));line.setAttribute("y1",y);line.setAttribute("y2",y);}svg.appendChild(line); };
    const snap = (rectangle,event) => { clearSnap(false); if(!down||down.snapDisabled||event.ctrlKey){if(down)down.locks={};return rectangle;}const edge=(name,value,axis)=>{const threshold=scale(axis), list=down.candidates[axis], lock=down.locks[name];let choice=lock&&Math.abs(lock.value-value)<=threshold*2?lock:null;if(!choice)choice=list.map(c=>({c,d:Math.abs(c.value-value)})).filter(x=>x.d<=threshold).sort((a,b)=>a.d-b.d||a.c.value-b.c.value)[0]?.c;if(choice){down.locks[name]=choice;renderSnap(choice,axis);return choice.value;}delete down.locks[name];return value;};const l=edge("l",rectangle.x,"x"),r=edge("r",rectangle.x+rectangle.w,"x"),b=edge("b",rectangle.y,"y"),t=edge("t",rectangle.y+rectangle.h,"y");return{x:Math.min(l,r),y:Math.min(b,t),w:Math.max(.0001,Math.abs(r-l)),h:Math.max(.0001,Math.abs(t-b))}; };
    const geometry = event => { const at=point(event.clientX,event.clientY); if(down.drawStart){const start=down.drawStart, sy=-start.y, ay=-at.y;return{x:Math.min(start.x,at.x),y:Math.min(sy,ay),w:Math.abs(at.x-start.x),h:Math.abs(ay-sy)};}const item=down.frame,dx=at.x-down.origin.x,dy=-(at.y-down.origin.y),x=Number(item.dataset.sceneFrameX),y=Number(item.dataset.sceneFrameY),w=Number(item.dataset.sceneFrameWidth),h=Number(item.dataset.sceneFrameHeight),m=down.mode;if(m==="move")return{x:x+dx,y:y+dy,w,h};return{x:m.includes("l")?x+dx:x,y:m.includes("b")?y+dy:y,w:m.includes("l")?w-dx:m.includes("r")?w+dx:w,h:m.includes("b")?h-dy:m.includes("t")?h+dy:h}; };
    const pinPointerTarget = (item, handle = null) => pointerReader ? { node:item, kind:item.dataset.sceneSelectionKind, id:item.dataset.sceneId.toLowerCase(), owner:currentOwnerGeneration, handle } : null;
    const validateActivePointer = (rebound = false) => {
        const target = down?.pointerTarget;
        if (!target) return true;
        if (rebound && frameVisual?.item === target.node) frameVisual.reconciled = true;
        const sameNode = pointerItem(target) === target.node;
        if (ownsCurrentGeneration() && svg.isConnected && target.owner === currentOwnerGeneration && Number(svg.dataset.sceneOwnerGeneration) === target.owner
            && sameNode && !armed && visibleKind(target.kind) && !ownsPointerTarget(target.node)
            && (!target.handle || valid(target.node) && target.node.querySelector(`[data-scene-frame-target='${down.mode}']`) === target.handle)) return true;
        if (!sameNode && selected === target.node) { selected.classList.remove("selected"); selected = null; }
        if (!sameNode && frameVisual?.item === target.node) frameVisual.reconciled = true;
        cancelGesture();
        return false;
    };
    const refreshPointerSnapCandidates = () => {
        const current = candidates(down.frame);
        const locks = {};
        for (const [name, lock] of Object.entries(down.locks)) {
            const match = current[name === "l" || name === "r" ? "x" : "y"].find(x => x.node === lock.node
                && x.id === lock.id && x.edge === lock.edge && x.value === lock.value);
            if (match) locks[name] = match;
        }
        down.candidates = current; down.locks = locks;
    };
    const repaintActivePointer = () => {
        if (!down?.pointerTarget || !validateActivePointer(true)) return;
        if (down.frame) {
            refreshPointerSnapCandidates();
            if (down.frameSample) showFrameVisual(down.frame, snap(geometry(down.frameSample), down.frameSample), down.mode);
        } else if (down.markerPose) {
            const { x, y } = down.markerPose;
            down.drag.style.transform = `translate(${x - Number(down.drag.dataset.sceneMarkerX)}px, ${Number(down.drag.dataset.sceneMarkerY) - y}px)`;
        }
    };
    const start = event => { if (event.button !== 0) return; if (!authoringAllowed() && event.target !== svg && !event.target?.classList?.contains("scene-layout-room-bounds")) return; if (pointerReader) { if (down?.pointerTarget) cancelGesture(); cancelledPointerIds.delete(event.pointerId); } clearFailure(); const at=point(event.clientX,event.clientY), snapStart=(extra={})=>Object.assign({id:event.pointerId,x:event.clientX,y:event.clientY,locks:{},snapDisabled:!!event.ctrlKey},extra); if (armed?.kind === "subroom") { event.preventDefault(); down=snapStart({drawStart:at}); down.candidates=candidates(); return; } if (armed) { event.preventDefault(); return; } const target=event.target?.closest?.("[data-scene-frame-target]"), item=event.target?.closest?.("[data-scene-selection-kind]"); if(item && item===selected && item.dataset.sceneSelectionKind==="subroom" && target) {down=snapStart({frame:item,mode:target.dataset.sceneFrameTarget,origin:at,pointerTarget:pinPointerTarget(item,target)});down.candidates=candidates(item);} else if(item && item===selected && (item.dataset.sceneSelectionKind==="exit"||item.dataset.sceneSelectionKind==="check"||item.dataset.sceneSelectionKind==="connection")) down={id:event.pointerId,x:event.clientX,y:event.clientY,lastX:event.clientX,lastY:event.clientY,drag:item,pointerTarget:pinPointerTarget(item)}; else if(event.target===svg||event.target?.classList?.contains("scene-layout-room-bounds")) down={id:event.pointerId,x:event.clientX,y:event.clientY,lastX:event.clientX,lastY:event.clientY,panning:false}; };
    const move = event => { if (!down || event.pointerId !== down.id || !validateActivePointer() || Math.hypot(event.clientX-down.x,event.clientY-down.y)<5) return; if(down.drawStart||down.frame){down.moved=true;if(down.frame && down.pointerTarget) down.frameSample = { clientX:event.clientX, clientY:event.clientY, ctrlKey:event.ctrlKey }; const value=snap(geometry(event),event); if(down.drawStart && document.createElementNS){clearDraft();draft=document.createElementNS("http://www.w3.org/2000/svg","rect");draft.classList.add("scene-layout-draft");draft.setAttribute("x",value.x);draft.setAttribute("y",-value.y-value.h);draft.setAttribute("width",value.w);draft.setAttribute("height",value.h);svg.appendChild(draft);} if(down.frame)showFrameVisual(down.frame,value,down.mode); return;} if(down.drag){
        down.moved=true;const current=point(event.clientX,event.clientY), origin=point(down.x,down.y), dx=current.x-origin.x, svgDy=current.y-origin.y;
        const pose = { x:Number(down.drag.dataset.sceneMarkerX)+dx, y:Number(down.drag.dataset.sceneMarkerY)-svgDy };
        if (down.pointerTarget) down.markerPose = { ...pose, id: down.pointerTarget.id, kind: down.pointerTarget.kind };
        down.drag.style.transform=`translate(${dx}px, ${svgDy}px)`;updateMarkerRelationships(down.drag.dataset.sceneId,pose);return;
    } if (!down.panning) { down.panning = true; svg.setPointerCapture(down.id); } const previous = point(down.lastX, down.lastY), current = point(event.clientX, event.clientY), view = parse(svg.getAttribute("viewBox")); down.lastX = event.clientX; down.lastY = event.clientY; apply(clamp([view[0] - (current.x - previous.x), view[1] - (current.y - previous.y), view[2], view[3]])); };
    const select = event => {
        if (event.button !== 0) return;
        if (pointerReader && cancelledPointerIds.delete(event.pointerId)) return;
        if (down?.pointerTarget && (event.pointerId !== down.id || !validateActivePointer())) return;
        if (settleKeyboardNudges && !down?.moved) transferKeyboard();
        clearFailure();
        if (down?.drawStart) { const value=snap(geometry(event),event); clearDraft(); if(down.moved && value.w>0 && value.h>0) callback("CommitSubroomGeometryAsync", armed.entityId,value.x,value.y,value.w,value.h).catch(()=>{}); else callback("CancelPlacementAsync").catch(()=>{}); return; }
        if (armed) {
            const at = point(event.clientX, event.clientY), request = armed;
            // This is the sole durable scene gesture boundary. Arming, cursor,
            // hover, pan, zoom, and cancellation never invoke .NET.
            callback("CommitPlacementAsync", request.kind, request.entityId, at.x, -at.y).catch(() => {});
            return;
        }
        if (down?.moved && down.pointerTarget) {
            const { node:item, kind, id } = down.pointerTarget;
            if (down.frame) refreshPointerSnapCandidates();
            const at = down.frame ? snap(geometry(event), event) : point(event.clientX, event.clientY);
            // Move/resize's single-gesture preview stops owning the node now.
            // The retained drop uses the final snap/absolute release, not the
            // grab-offset marker preview. End clears pointer capture and guides.
            if (down.frame && (![at.x, at.y, at.w, at.h].every(Number.isFinite) || !(at.w > 0 && at.h > 0))) { restoreFrameVisual(); end(event); refreshPointerRelationships(); return; }
            if (down.frame) { frameVisual = null; item.style.transform = ""; }
            end(event);
            submitPointerDrop(kind, id, at.x, kind === "subroom" ? at.y : -at.y, at.w, at.h);
            return;
        }
        if(down && down.frame && down.moved){const item=down.frame,value=snap(geometry(event),event),valid=layerOperation("subroom");if(value.w>0&&value.h>0) callback("CommitSubroomGeometryAsync",item.dataset.sceneId,value.x,value.y,value.w,value.h).then(ok=>{if(!valid())return;settleFrameVisual(item,ok);}).catch(()=>{if(!valid())return;settleFrameVisual(item,false);}); return;} if(down && down.drag && down.moved){const item=down.drag, at=point(event.clientX,event.clientY),origin=point(down.x,down.y),dx=at.x-origin.x,svgDy=at.y-origin.y,valid=layerOperation(item.dataset.sceneSelectionKind),visual={item,id:item.dataset.sceneId.toLowerCase(),x:Number(item.dataset.sceneMarkerX)+dx,y:Number(item.dataset.sceneMarkerY)-svgDy};item.style.transform=`translate(${dx}px, ${svgDy}px)`;markerVisuals.add(visual);updateMarkerRelationships(visual.id); callback("CommitMarkerDragAsync",item.dataset.sceneSelectionKind,item.dataset.sceneId,at.x,-at.y).then(ok=>{if(!valid())return;settleMarkerVisual(item);if(ok){clearFailure();}else failure({kind:item.dataset.sceneSelectionKind,id:item.dataset.sceneId,x:at.x,y:-at.y});}).catch(()=>{if(!valid())return;settleMarkerVisual(item);failure({kind:item.dataset.sceneSelectionKind,id:item.dataset.sceneId,x:at.x,y:-at.y});}); return;} const item = event.target?.closest?.("[data-scene-selection-kind]");
        if (!item && down?.panning) return;
        if (item && !visibleItem(item)) return;
        if (selected === item) return;
        selected?.classList.remove("selected"); selected = item || null;
        rememberPointerSelection(selected);
        explicitIntent = null;
        capturedIntent = null;
        if (selected) { selected.classList.add("selected"); cancelledArms[category(selected.dataset.sceneSelectionKind)] = false; }
        syncAttention();
        notifySelection(selected);
        clearFailure();
    };
    const end = (event, cancelled=false) => { if (cancelled) clearFailure(); if (down?.id === event.pointerId) { if (cancelled && down.drag) { if (pointerReader) down.markerPose = null; down.drag.style.transform=""; updateMarkerRelationships(down.drag.dataset.sceneId); } if (cancelled && down.frame) restoreFrameVisual(); if (svg.hasPointerCapture(event.pointerId)) svg.releasePointerCapture(event.pointerId); clearDraft(); clearSnap(); down = null; } };
    const toggleImage = () => showImage(!imageShown), toggleZone = () => { clearFailure(); const shown = !zoneShown; setZoneVisible(shown); window.saveRoomZoneMapVisibility?.(shown); };
    const reconcile = (ownerGeneration, currentBasis = null) => {
        // A usable result is accounted before Razor updates these datasets. Keep
        // its last visual through that gap; release it only against the fresh DOM.
        if (settleKeyboardNudges) for (const [burst, value] of keyboardDrafts) if (value.state === "incorporated") keyboardDrafts.delete(burst);
        // V3 supplies current authoritative reset/clamp inputs. This assignment is
        // not a camera operation; retained V2 callers never supply this capability.
        if (currentBasis && ownsCurrentGeneration() && Number(svg.dataset.sceneOwnerGeneration) === ownerGeneration && svg.isConnected)
            initial = currentBasis.slice();
        currentOwnerGeneration = ownerGeneration;
        bindLayerControls();
        // Detach replaced controls before observing the new DOM. A stale control
        // cannot mutate the current owner after a render replacement.
        imageToggle?.removeEventListener("click", toggleImage);
        zoneToggle?.removeEventListener("click", toggleZone);
        image = svg.querySelector?.("[data-scene-layout-image=true]");
        imageToggle = pane.querySelector("[data-scene-image-toggle=true]");
        zoneToggle = pane.querySelector("[data-scene-zone-toggle=true]");
        imageToggle?.addEventListener("click", toggleImage);
        zoneToggle?.addEventListener("click", toggleZone);
        // A same-room authoritative reconciliation may replace scene data while a
        // draw is active. Drafts and snap feedback are ephemeral, so remove them
        // before that refresh completes. Keep an in-flight frame/marker transform:
        // it is the separately permitted client-first visual until its command
        // resolves against the authoritative refresh.
        clearDraft();
        validateActivePointer(true);
        clearSnap(!down?.pointerTarget);
        if (down?.drawStart) down = null;
        markerVisuals.forEach(visual => {
            const currentItem = svg.querySelector?.(`[data-scene-id='${visual.id}'][data-scene-layout-marker]`);
            if (currentItem) visual.item = currentItem;
            visual.item.style.transform = `translate(${visual.x - Number(visual.item.dataset.sceneMarkerX)}px, ${-(visual.y - Number(visual.item.dataset.sceneMarkerY))}px)`;
        });
        if (frameVisual && !down?.pointerTarget) {
            const currentFrame = svg.querySelector?.(`[data-scene-id='${frameVisual.item.dataset.sceneId}'][data-scene-layout-frame=true]`);
            if (currentFrame) {
                frameVisual.item = currentFrame;
                frameVisual.item.style.transform = "";
                frameVisual.reconciled = true;
            } else frameVisual = null;
        }
        rebuildRelationships();
        if (frameVisual && !down?.pointerTarget) showFrameVisual(frameVisual.item, frameVisual.geometry, frameVisual.mode);
        applyLayers();
        showImage(imageShown);
        setZoneVisible(zoneShown);
        if (pointerReader) rebindPointerSelection();
        else if (settleKeyboardNudges && selected && !selected.isConnected) { const replacement = svg.querySelector(`[data-scene-id='${selected.dataset.sceneId}'][data-scene-selection-kind]`); selected = replacement || null; selected?.classList.add("selected"); }
        paintKeyboard();
        reconcilePointerDrops();
        repaintActivePointer();
        if (pointerReader) refreshPointerRelationships();
        syncAttention();
    };
    const cancelGesture = () => { if (down?.pointerTarget) consumePointerRelease(down.id); clearFailure(); clearDraft(); clearSnap(); if (down?.drag) { if (pointerReader) down.markerPose = null; down.drag.style.transform=""; updateMarkerRelationships(down.drag.dataset.sceneId); } if (frameVisual) restoreFrameVisual(); if (down && svg.hasPointerCapture(down.id)) svg.releasePointerCapture(down.id); down=null; };
    const cancelPlacement = event => { if (event.type === "keydown" && event.key !== "Escape") return; capturedIntent = null; cancelGesture(); if (!armed) return; event.preventDefault(); callback("CancelPlacementAsync").catch(() => {}); };
    const cancelDrag = event => { if (pointerReader) cancelledPointerIds.delete(event.pointerId); end(event, true); };
    // Key repeats arrive before the server refreshes DOM attributes.  Chain from
    // the accepted/pending geometry, never the stale rendered dataset.
    const nudge = event => { if(!authoringAllowed() || !visibleItem(selected) || !["ArrowLeft","ArrowRight","ArrowUp","ArrowDown"].includes(event.key)) return; clearFailure(); event.preventDefault(); const item=selected, kind=item.dataset.sceneSelectionKind, frame=kind==="subroom", amount=event.shiftKey?5:1, base=nudgeGeometry?.id===item.dataset.sceneId?nudgeGeometry:{id:item.dataset.sceneId,kind,x:Number(frame?item.dataset.sceneFrameX:item.dataset.sceneMarkerX),y:Number(frame?item.dataset.sceneFrameY:item.dataset.sceneMarkerY)}; const next={...base,x:base.x+(event.key==="ArrowLeft"?-amount:event.key==="ArrowRight"?amount:0),y:base.y+(event.key==="ArrowDown"?-amount:event.key==="ArrowUp"?amount:0)}, epoch=nudgeEpoch,layerCurrent=layerOperation(kind),valid=()=>layerCurrent()&&epoch===nudgeEpoch; nudgeGeometry=next; nudgeTail=nudgeTail.then(async()=>{if(!valid()||!authoringAllowed())return;try{const ok=await callback("CommitSceneNudgeAsync",kind,item.dataset.sceneId,next.x,next.y);if(valid()&&!ok){nudgeEpoch++;nudgeGeometry=null;}}catch{if(valid()){nudgeEpoch++;nudgeGeometry=null;}}}); };
    const keyboardHandler = settleKeyboardNudges ? localNudge : nudge;
    svg.addEventListener("wheel", wheel, { passive:false }); svg.addEventListener("pointerdown", start); svg.addEventListener("pointermove", move); svg.addEventListener("pointerup", select); svg.addEventListener("pointerup", end); svg.addEventListener("pointercancel", cancelDrag); svg.addEventListener("keydown", cancelPlacement); svg.addEventListener("keydown", keyboardHandler); svg.addEventListener("contextmenu", cancelPlacement); imageToggle?.addEventListener("click", toggleImage); zoneToggle?.addEventListener("click", toggleZone); reset?.addEventListener("click", resetView);
    retryButton?.addEventListener("click", retryMarker);
    // Capture precedes authoritative page admission. A candidate may reveal its
    // layer, but cannot retire the retained interaction or release a cancelled
    // arm. Only a matching newer page parameter delivery confirms that identity.
    const confirmCapturedIntent = (kind, id, revision, selection) => {
        if (!capturedIntent || capturedIntent.kind !== kind ||
            (selection ? capturedIntent.selectionId : capturedIntent.id) !== id.toLowerCase().replaceAll("-", "") ||
            revision <= (selection ? capturedIntent.selectionRevision : capturedIntent.armRevision)) return;
        cancelGesture();
        explicitIntent = capturedIntent; capturedIntent = null;
        cancelledArms[category(kind)] = false;
    };
    const arm = (kind, entityId, acquireFocus, ownerGeneration, revision) => {
        if (!ownsCurrentGeneration() || ownerGeneration !== currentOwnerGeneration || Number(svg.dataset.sceneOwnerGeneration) !== ownerGeneration || !svg.isConnected) return;
        if (!Number.isFinite(revision) || revision < latestArmRevision) return;
        if (!visibleKind(kind)) return;
        confirmCapturedIntent(kind, entityId, revision, false);
        const intentMatches = explicitIntent?.kind === kind && explicitIntent.id === entityId.toLowerCase().replaceAll("-", "");
        if (!visibleKind(kind) || cancelledArms[category(kind)] || (explicitIntent && !intentMatches && armed?.kind !== kind)) return;
        latestArmRevision = revision;
        // Owned canonical connection reconciliation may retarget the retained
        // request. It updates identity only, never visibility or focus intent.
        if (explicitIntent && !intentMatches && armed?.kind === "connection" && kind === "connection") { explicitIntent.id = entityId.toLowerCase().replaceAll("-", ""); explicitIntent.selectionId = explicitIntent.id; }
        clearFailure(); clearSnap(); armed={kind,entityId};
        if(status) status.textContent=armedInstruction(armed);
        svg.classList.add("scene-layout-placement-armed"); svg.style.cursor="crosshair";
        // Render reconciliation retains placement but never invents focus intent.
        // The current root's typed dialog fact also guards delayed interop delivery.
        if (acquireFocus === true && (!explicitIntent || !explicitIntent.focusConsumed) && attentionRoot?.isConnected && attentionRoot.dataset.v2DialogOpen === "false") { if (explicitIntent) explicitIntent.focusConsumed = true; svg.focus(); }
    };
    const ownsRevision = (owner, revision, latest) => ownsCurrentGeneration() && owner === currentOwnerGeneration && Number(svg.dataset.sceneOwnerGeneration) === owner && svg.isConnected && Number.isFinite(revision) && revision >= latest;
    const clearPlacement = (owner, revision) => { if (!ownsRevision(owner, revision, latestArmRevision)) return; latestArmRevision=revision; if (armed) clearSnap(); armed=null; svg.classList.remove("scene-layout-placement-armed"); svg.style.cursor=""; };
    const clearSelection = (owner, revision) => { if (!ownsRevision(owner, revision, latestSelectionRevision)) return; if (settleKeyboardNudges && keyboardCurrent) transferKeyboard(); latestSelectionRevision=revision; rememberPointerSelection(null); if (!selected) return; cancelGesture(); clearFailure(); nudgeEpoch++; nudgeGeometry=null; selected.classList.remove("selected"); selected=null; syncAttention(); };
    const selectItem = (id, owner, revision) => {
        if (!ownsRevision(owner, revision, latestSelectionRevision)) return;
        const item=svg.querySelector(`[data-scene-id='${id}']`);
        if (!visibleItem(item)) return;
        confirmCapturedIntent(item.dataset.sceneSelectionKind, id, revision, true);
        if (cancelledArms[category(item.dataset.sceneSelectionKind)]) return;
        if (explicitIntent?.selectionPending && (explicitIntent.kind !== item.dataset.sceneSelectionKind || explicitIntent.selectionId !== id.toLowerCase().replaceAll("-", ""))) return;
        latestSelectionRevision=revision;
        if (explicitIntent) explicitIntent.selectionPending=false;
        if (selected === item) { rememberPointerSelection(item); return; }
        if (settleKeyboardNudges) transferKeyboard();
        cancelGesture(); clearFailure(); nudgeEpoch++; nudgeGeometry=null; selected?.classList.remove("selected"); selected=item; selected.classList.add("selected"); syncAttention();
        rememberPointerSelection(item);
    };
    svg.__v2SceneViewport = { key:viewKey, isLive:()=>active, reconcile, arm, clearPlacement, clearSelection, select:selectItem, dispose:() => { active=false; clearFailure(); nudgeEpoch++; nudgeGeometry=null; cancelGesture(); clearMarkerVisuals(); selected?.classList.remove("selected"); attentionRoot?.[v2ChildInteractionOwnerKey]?.retireSceneAttention?.(svg); svg.removeEventListener("wheel", wheel); svg.removeEventListener("pointerdown", start); svg.removeEventListener("pointermove", move); svg.removeEventListener("pointerup", select); svg.removeEventListener("pointerup", end); svg.removeEventListener("pointercancel", cancelDrag); svg.removeEventListener("keydown", cancelPlacement); svg.removeEventListener("keydown", nudge); svg.removeEventListener("contextmenu", cancelPlacement); for (const { node, click } of layerControls) node.removeEventListener("click", click); layerControls=[]; imageToggle?.removeEventListener("click", toggleImage); zoneToggle?.removeEventListener("click", toggleZone); reset?.removeEventListener("click", resetView); retryButton?.removeEventListener("click", retryMarker); } };
    svg.__v2SceneViewport.ownsOwner = value => ownsCurrentGeneration() && currentOwnerGeneration === value;
    if (pointerReader) svg.__v2SceneViewport.restoreDefinitePointerFailures = restoreDefinitePointerFailures;
    svg.__v2SceneViewport.keyboardSnapshot = keyboardSnapshot;
    // Passive pre-retirement observation; pan/selection alone is not authoring.
    svg.__v2SceneViewport.hasAuthoringWork = () => !!(down?.drawStart || down?.frame || down?.drag || draft || failedMarker || frameVisual || markerVisuals.size
        || [...pointerDrops.values()].some(value => value.sequence == null));
    svg.__v2SceneViewport.takeKeyboard = takeKeyboard;
    svg.__v2SceneViewport.finishKeyboardAdmission = finishKeyboardAdmission;
    svg.__v2SceneViewport.observeKeyboard = observeKeyboard;
    // Guard competing geometry before acquiring its pointer origin. If transfer
    // just queued this item's geometry, normal pending eligibility must settle
    // before starting a pointer gesture; never jump from prospective to old data.
    const keyboardPointerBoundary = event => {
        if (!settleKeyboardNudges || event.button !== 0) return;
        const item = event.target?.closest?.("[data-scene-selection-kind]");
        if (!keyboardCurrent && !keyboardDrafts.size) return;
        const transferred = transferKeyboard();
        if (item && (!transferred || keyboardGate || [...keyboardDrafts.values()].some(x => x.entityId === item.dataset.sceneId))) { consumePointerRelease(event.pointerId); event.preventDefault(); event.stopImmediatePropagation(); }
    };
    svg.addEventListener("pointerdown", keyboardPointerBoundary, true);
    // Through the DOM handoff neither input may start from stale geometry on
    // the same target. Distinct targets retain the existing eligibility path.
    const pointerTargetBoundary = event => {
        const item = event.type === "pointerdown" ? !armed && event.button === 0 && event.target?.closest?.("[data-scene-selection-kind]") === selected && selected
            : ["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key) && selected;
        if (ownsPointerTarget(item)) { if (event.type === "pointerdown") consumePointerRelease(event.pointerId); event.preventDefault(); event.stopImmediatePropagation(); }
    };
    if (pointerReader) {
        pointerRender.observe(svg, { attributes: true, attributeFilter: ["data-scene-pointer-receipts"] });
        svg.addEventListener("pointerdown", pointerTargetBoundary, true);
        svg.addEventListener("keydown", pointerTargetBoundary, true);
    }
    const disposeScene = svg.__v2SceneViewport.dispose;
    svg.__v2SceneViewport.dispose = () => {
        if (pointerReader) {
            pointerRender.disconnect();
            svg.removeEventListener("pointerdown", pointerTargetBoundary, true);
            svg.removeEventListener("keydown", pointerTargetBoundary, true);
            pointerDrops.forEach(restorePointerNode);
            pointerDrops.clear();
        }
        clearTimeout(keyboardTimer); keyboardTimer = null;
        svg.removeEventListener("keydown", keyboardHandler);
        svg.removeEventListener("pointerdown", keyboardPointerBoundary, true);
        for (const node of keyboardNodes) node.style.transform = "";
        keyboardNodes.clear(); keyboardDrafts.clear(); keyboardCurrent = null;
        disposeScene();
    };
    svg.__v2SceneViewport.isKindVisible = visibleKind;
    // The existing root child click owner forwards only actual explicit row/re-arm
    // activations. Reveal is synchronous with that browser intent, never a delayed
    // render callback that could undo a subsequent hide. Reconciliation cannot
    // release a cancelled arm; a newer matching admitted parameter can.
    svg.__v2SceneViewport.explicitLayerIntent = (kind, id, selectionId) => {
        if (!ownsCurrentGeneration() || Number(svg.dataset.sceneOwnerGeneration) !== currentOwnerGeneration || !svg.isConnected || !(category(kind) in layers) || !id) return;
        capturedIntent = { kind, id: id.toLowerCase().replaceAll("-", ""), selectionId: (selectionId || id).toLowerCase().replaceAll("-", ""), selectionPending: true, focusConsumed: false, armRevision: latestArmRevision, selectionRevision: latestSelectionRevision };
        setLayer(kind, true);
    };
    bindLayerControls(); rebuildRelationships(); reconcilePointerDrops(); applyLayers(); showImage(true);
    // Resolve before making the host visible so reload/navigation never paint
    // the opposite split state. A missing/invalid stored value defaults shown.
    try { zoneShown = window.loadRoomZoneMapVisibility?.() !== false; } catch { zoneShown = true; }
    setZoneVisible(zoneShown); resetView();
    svg.closest(".room-editor-v2")?.[v2ChildInteractionOwnerKey]?.reconcileAttention?.();
};
window.restoreV3ScenePointerFailures = (svg, room, owner, receipts) => svg?.__v2SceneViewport?.restoreDefinitePointerFailures?.(room, owner, receipts);
window.disposeV2SceneViewport = (svg, ownerGeneration) => {
    const state = svg?.__v2SceneViewport;
    if (ownerGeneration !== undefined && !state?.ownsOwner?.(ownerGeneration)) return;
    state?.dispose(); if (svg) delete svg.__v2SceneViewport;
};
window.armV2ScenePlacement = (svg, kind, entityId, acquireFocus, ownerGeneration, revision) => svg?.__v2SceneViewport?.arm(kind, entityId, acquireFocus, ownerGeneration, revision);
window.clearV2ScenePlacement = (svg, ownerGeneration, revision) => svg?.__v2SceneViewport?.clearPlacement(ownerGeneration, revision);
window.selectV2SceneLayoutItem = (svg, entityId, ownerGeneration, revision) => svg?.__v2SceneViewport?.select(entityId, ownerGeneration, revision);
window.clearV2SceneLayoutSelection = (svg, ownerGeneration, revision) => svg?.__v2SceneViewport?.clearSelection(ownerGeneration, revision);

/* Separate modal-local V2 owner. Pointer edits remain browser-local; all numeric
   bounds, mapping and mode reconcile together at field/reset/Apply boundaries. */
window.initializeV2SceneImageCapturePreview = (svg, minX, minY, maxX, maxY, scaleX, scaleY, pixelOffsetX, pixelOffsetY, useSceneImage, annotationToggle,
    interpretation, resolution, customTarget, preparationSummary, initial) => {
    if (!(svg instanceof SVGElement)) return;
    svg.__v2SceneImageCapturePreview?.dispose();
    const base = String(svg.dataset.baseViewbox).split(" ").map(Number);
    if (base.length !== 4 || !base.every(Number.isFinite)) return;
    let down = null, frame = null, sample = null, active = true, disabled = false, frozen = false, annotationsShown = true;
    // Canonical offsets remain oriented INPUT pixels. Only their displayed native
    // fields are retained pixels; reduction changes never move the source.
    let inputOffsetX = initial.pixelOffsetX, inputOffsetY = initial.pixelOffsetY, ratios = null;
    const pending = () => svg.dataset.pendingUpload === "true" && useSceneImage.checked;
    const native = () => pending() && interpretation.value === "native";
    const alignment = () => useSceneImage.checked && !native();
    const showAnnotations = () => {
        if (!active) return;
        for (const node of svg.querySelectorAll("[data-v2-scene-capture-frame=true],[data-v2-scene-capture-marker]")) node.style.display = annotationsShown ? "" : "none";
        const label = annotationsShown ? "Hide annotations" : "Show annotations";
        annotationToggle?.setAttribute("aria-pressed", String(annotationsShown));
        annotationToggle?.setAttribute("aria-label", label);
        annotationToggle?.setAttribute("title", label);
    };
    const toggleAnnotations = () => { if (!active || !svg.isConnected) return; annotationsShown = !annotationsShown; showAnnotations(); };
    const value = input => { const text = input?.value; return text == null || text.trim() === "" ? NaN : Number(text); };
    const number = text => String(text ?? "").trim() === "" ? NaN : Number(text);
    const setAttribute = (node, name, next) => {
        const text = String(next);
        if (node.getAttribute(name) !== text) node.setAttribute(name, text);
    };
    const setValue = (input, next) => { if (input.value !== next) input.value = next; };
    const setDisabled = (input, next) => { if (input.disabled !== next) input.disabled = next; };
    const setDisplay = (node, shown) => {
        const next = shown ? "" : "none";
        if (node.style.display !== next) node.style.display = next;
    };
    const summary = text => { if (preparationSummary.textContent !== text) preparationSummary.textContent = text; };
    const sourceNode = () => svg.querySelector("[data-v2-scene-capture-source=true]");
    const point = (matrix, x, y) => {
        const at = svg.createSVGPoint();
        at.x = x; at.y = y;
        return at.matrixTransform(matrix);
    };
    const roundEven = n => { const floor = Math.floor(n), fraction = n - floor; return fraction === .5 ? (floor % 2 === 0 ? floor : floor + 1) : Math.round(n); };
    const preparation = () => {
        if (!pending()) { ratios = { x:1, y:1 }; return; }
        const l=value(minX), b=value(minY), r=value(maxX), t=value(maxY), sx=value(scaleX), sy=value(scaleY);
        const validBounds=[l,b,r,t,r-l,t-b].every(Number.isFinite) && r>l && t>b;
        const longest=Math.max(r-l,t-b), recommended=validBounds ? (longest<=40?64:longest<=80?32:longest<=160?16:8) : null;
        const target=resolution.value==="recommended" ? recommended : resolution.value==="custom" ? value(customTarget) : Number(resolution.value);
        const w=Number(svg.dataset.sourceWidth), h=Number(svg.dataset.sourceHeight);
        ratios=null;
        if (resolution.value==="recommended" && recommended===null) { summary("Set scene bounds to calculate recommended resolution."); return; }
        if (!(sx>0 && sy>0 && [sx,sy,w,h].every(Number.isFinite) && w>0 && h>0) || resolution.value!=="keep" && !(target>0 && Number.isFinite(target))) {
            summary("Enter positive finite input calibration and target pixels/unit."); return;
        }
        const factor=resolution.value==="keep" ? 1 : Math.min(1,target/sx,target/sy);
        const width=Math.max(1,roundEven(w*factor)), height=Math.max(1,roundEven(h*factor));
        ratios={x:width/w,y:height/h};
        const format=n=>Number(n.toPrecision(8)).toString();
        summary(`${w} × ${h} input → ${width} × ${height} retained; ${format(sx*ratios.x)} / ${format(sy*ratios.y)} retained pixels/unit (X/Y).` +
            (resolution.value==="recommended" ? ` Recommended target: ${recommended} pixels/unit.` : "") +
            (width>16383||height>16383 ? " Exceeds WebP's 16383-pixel axis limit; choose a lower resolution." : " Lossless WebP."));
    };
    const updateOffsets = (x = true, y = true) => {
        const display = (input, text, ratio) => {
            const offset = number(text);
            setValue(input, ratio && Number.isFinite(offset) ? String(offset * ratio) : "");
        };
        if (x) display(pixelOffsetX, inputOffsetX, ratios?.x);
        if (y) display(pixelOffsetY, inputOffsetY, ratios?.y);
    };
    const updateOffsetAvailability = () => {
        const unavailable = disabled || !alignment() || !ratios;
        setDisabled(pixelOffsetX, unavailable); setDisabled(pixelOffsetY, unavailable);
    };
    const updateMinimum = axis => {
        const isX = axis === "x", at = isX ? value(minX) : -value(minY), maximum = value(isX ? maxY : maxX);
        const valid = Number.isFinite(at) && Number.isFinite(maximum), imageEnabled = useSceneImage.checked;
        const hit = disabled || !imageEnabled ? "none" : "stroke";
        for (const node of svg.querySelectorAll(`[data-v2-scene-minimum='${axis}'],[data-v2-scene-minimum-hit='${axis}']`)) {
            setDisplay(node, imageEnabled && valid);
            if (node.style.pointerEvents !== hit) node.style.pointerEvents = hit;
            if (!valid) continue;
            setAttribute(node, "x1", isX ? at : 0); setAttribute(node, "x2", isX ? at : maximum);
            setAttribute(node, "y1", isX ? 0 : at); setAttribute(node, "y2", isX ? -maximum : at);
        }
    };
    // Do not dispatch bound input events here: a wheel/pointer movement is not a
    // draft edit or server event. Apply reads these local displayed values once.
    const rect = (node, x, y, w, h, shown) => {
        if (!node) return;
        setDisplay(node, shown);
        if (shown) {
            setAttribute(node, "x", x); setAttribute(node, "y", y);
            setAttribute(node, "width", w); setAttribute(node, "height", h);
        }
    };
    const updateArtwork = () => {
        const source = sourceNode();
        if (!source) return;
        const sx = value(scaleX), sy = value(scaleY), px = number(inputOffsetX), py = number(inputOffsetY);
        const sourceWidth = Number(svg.dataset.sourceWidth), sourceHeight = Number(svg.dataset.sourceHeight);
        const imageWidth = sourceWidth / sx, imageHeight = sourceHeight / sy;
        const imageX = -px / sx, imageY = (py - sourceHeight) / sy;
        rect(source, imageX, imageY, imageWidth, imageHeight, useSceneImage.checked && sx > 0 && sy > 0 && [px,py,imageWidth,imageHeight,imageX,imageY].every(Number.isFinite));
    };
    const updateSource = () => {
        if (!active) return;
        preparation();
        const reference = svg.querySelector("[data-v2-scene-capture-reference=true]");
        const r = value(maxX), t = value(maxY), imageEnabled = useSceneImage.checked;
        rect(reference, Math.min(0,r), -Math.max(0,t), Math.abs(r), Math.abs(t), Number.isFinite(r) && Number.isFinite(t));
        updateArtwork();
        for (const input of [minX,minY,maxX,maxY]) setDisabled(input, disabled || !imageEnabled);
        for (const input of [scaleX,scaleY]) setDisabled(input, disabled || !alignment());
        updateOffsetAvailability();
        updateOffsets();
        setDisabled(interpretation, disabled || !pending()); setDisabled(resolution, disabled || !pending());
        setDisabled(customTarget, disabled || !pending() || resolution.value !== "custom");
        updateMinimum("x"); updateMinimum("y");
    };
    const cancelFrame = () => {
        if (frame !== null) cancelAnimationFrame(frame);
        frame = null;
    };
    const retire = () => {
        const gesture = down;
        down = sample = null;
        cancelFrame();
        if (gesture && svg.hasPointerCapture(gesture.id)) svg.releasePointerCapture(gesture.id);
    };
    const previewBasis = source => source?.getAttribute("href") + "|" +
        svg.dataset.sourceWidth + "|" + svg.dataset.sourceHeight + "|" + svg.dataset.pendingUpload + "|" + useSceneImage.checked;
    const camera = () => String(svg.getAttribute("viewBox")).split(" ").map(Number);
    const isMinimum = mode => mode === "minimum-x" || mode === "minimum-y";
    // Numeric/choice listeners run after the browser has changed the control.
    // Preserve that edit; the listener's full refresh projects the merged draft.
    const consume = (refreshFollows = false, editedInput = null) => {
        const next = sample;
        sample = null;
        if (!active || frozen || !down || !next || !svg.isConnected) return;
        const source = sourceNode();
        if (down.source !== source || down.basis !== previewBasis(source)) { retire(); return; }
        const { x, y, mode } = down;
        down.x = next.x; down.y = next.y;
        if (!isMinimum(mode) && x === next.x && y === next.y) return;
        // Read once, at consumption, before any geometry writes. Both endpoints
        // use the same current basis, including after zoom/resize/render.
        const matrix = svg.getScreenCTM()?.inverse();
        if (!matrix) return;
        const current = point(matrix, next.x, next.y);
        if (!Number.isFinite(current.x) || !Number.isFinite(current.y)) return;
        if (isMinimum(mode)) {
            const isX = mode === "minimum-x", input = isX ? minX : minY;
            const snapped = Math.round(isX ? current.x : -current.y);
            if (input === editedInput || snapped === value(input)) return;
            setValue(input, String(snapped));
            if (refreshFollows) return;
            updateMinimum(isX ? "x" : "y");
            if (pending() && resolution.value === "recommended") {
                const previous = ratios;
                preparation();
                if (!!previous !== !!ratios) updateOffsetAvailability();
                updateOffsets(previous?.x !== ratios?.x, previous?.y !== ratios?.y);
            }
            return;
        }
        const previous = point(matrix, x, y);
        const dx = current.x - previous.x, dy = current.y - previous.y;
        if (![dx,dy].every(Number.isFinite) || (dx === 0 && dy === 0)) return;
        if (mode === "pan-image") {
            if (!alignment()) { retire(); return; }
            const px = number(inputOffsetX), py = number(inputOffsetY);
            const ox = px - dx * next.scaleX, oy = py + dy * next.scaleY;
            if (!Number.isFinite(ox) || !Number.isFinite(oy)) return;
            const changedX = ox !== px, changedY = oy !== py;
            if (changedX) inputOffsetX = String(ox);
            if (changedY) inputOffsetY = String(oy);
            if (refreshFollows || (!changedX && !changedY)) return;
            if (source && source.style.display !== "none") {
                const imageX = -ox / next.scaleX, imageY = (oy - Number(svg.dataset.sourceHeight)) / next.scaleY;
                if (changedX && Number.isFinite(imageX)) setAttribute(source, "x", imageX);
                if (changedY && Number.isFinite(imageY)) setAttribute(source, "y", imageY);
            }
            updateOffsets(changedX, changedY);
            return;
        }
        const [left, top, width, height] = camera();
        const nextLeft = left - dx, nextTop = top - dy;
        if ((nextLeft !== left || nextTop !== top) && [nextLeft,nextTop,width,height].every(Number.isFinite))
            setAttribute(svg, "viewBox", `${nextLeft} ${nextTop} ${width} ${height}`);
    };
    const flush = (refreshFollows, editedInput) => {
        cancelFrame();
        consume(refreshFollows, editedInput);
    };
    const wheel = event => {
        if (!active) return; event.preventDefault();
        if (frozen) return;
        flush();
        if (event.ctrlKey) {
            if (disabled || !alignment()) return;
            const pixels = event.deltaY * (event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? svg.clientHeight : 1);
            const x = value(scaleX), y = value(scaleY), factor = Math.exp(Math.max(-.06, Math.min(.06, -pixels * .003)));
            const sx = x * factor, sy = y * factor;
            if (x > 0 && y > 0 && Number.isFinite(sx) && Number.isFinite(sy) && (sx !== x || sy !== y)) {
                if (sx !== x) setValue(scaleX, String(sx));
                if (sy !== y) setValue(scaleY, String(sy));
                preparation();
                updateArtwork();
                updateOffsetAvailability();
                updateOffsets();
            }
            return;
        }
        const factor = Math.exp(Math.max(-.06, Math.min(.06, event.deltaY * .003)));
        if (factor === 1) return;
        const matrix = svg.getScreenCTM()?.inverse();
        if (!matrix) return;
        const at = point(matrix, event.clientX, event.clientY), [left, top, width, height] = camera();
        const next = [at.x - (at.x - left) * factor, at.y - (at.y - top) * factor, width * factor, height * factor];
        if (next.every(Number.isFinite)) setAttribute(svg, "viewBox", next.join(" "));
    };
    const start = event => {
        if (!active || frozen || event.button !== 0) return;
        const minimum = event.target?.getAttribute?.("data-v2-scene-minimum-hit") || event.target?.getAttribute?.("data-v2-scene-minimum");
        if (!minimum && event.ctrlKey && event.shiftKey) return;
        const mode = minimum ? `minimum-${minimum}` : event.ctrlKey ? "pan-image" : "inspect";
        if (disabled && mode !== "inspect" || mode === "pan-image" && !alignment() || minimum && !useSceneImage.checked) return;
        event.preventDefault();
        if (down) { flush(); retire(); }
        const source = sourceNode();
        down = { id:event.pointerId, x:event.clientX, y:event.clientY, mode, source, basis:previewBasis(source) };
        svg.setPointerCapture(event.pointerId);
    };
    const move = event => {
        if (!active || frozen || !down || event.pointerId !== down.id) return;
        // A minimum is absolute: returning to the frame origin after a real
        // move still snaps. Only reject a repeat of the latest observed point.
        if (isMinimum(down.mode)) {
            const latest = sample ?? down;
            if (latest.x === event.clientX && latest.y === event.clientY) return;
        }
        sample = { x:event.clientX, y:event.clientY };
        if (down.mode === "pan-image") { sample.scaleX = value(scaleX); sample.scaleY = value(scaleY); }
        if (frame !== null) return;
        const scheduled = requestAnimationFrame(() => {
            if (frame !== scheduled) return;
            frame = null;
            consume();
        });
        frame = scheduled;
    };
    const end = event => { if (down?.id === event.pointerId) { flush(); retire(); } };
    const cancel = event => { if (down?.id === event.pointerId) retire(); };
    const lostCapture = event => {
        if (event.target === svg && !svg.hasPointerCapture(event.pointerId)) cancel(event);
    };
    const numeric = event => {
        if (!active || disabled || frozen) return;
        const input=event.currentTarget;
        const offsetAxis = input === pixelOffsetX ? "x" : input === pixelOffsetY ? "y" : null;
        const ratio = offsetAxis && alignment() ? ratios?.[offsetAxis] : null;
        const offset = ratio ? (Number.isFinite(value(input)) ? String(value(input) / ratio) : input.value) : null;
        flush(true, input);
        if (offsetAxis === "x" && offset !== null) inputOffsetX = offset;
        if (offsetAxis === "y" && offset !== null) inputOffsetY = offset;
        updateSource();
    };
    const prepareChoice = () => {
        if (!active || disabled || frozen || !pending()) return;
        flush(true);
        retire();
        if (native()) { scaleX.value="64"; scaleY.value="64"; inputOffsetX="0"; inputOffsetY="0"; }
        updateSource();
    };
    const numericInputs=[minX,minY,maxX,maxY,scaleX,scaleY,pixelOffsetX,pixelOffsetY,customTarget];
    for (const input of numericInputs) input.addEventListener("input",numeric);
    interpretation.addEventListener("change",prepareChoice); resolution.addEventListener("change",prepareChoice);
    svg.addEventListener("wheel", wheel, { passive:false }); svg.addEventListener("pointerdown", start); svg.addEventListener("pointermove", move); svg.addEventListener("pointerup", end); svg.addEventListener("pointercancel", cancel); svg.addEventListener("lostpointercapture", lostCapture);
    annotationToggle?.addEventListener("click", toggleAnnotations);
    updateSource(); showAnnotations();
    svg.__v2SceneImageCapturePreview = {
        reconcile: (nextDisabled, nextToggle, nextFrozen) => {
            if (!active) return;
            if (annotationToggle !== nextToggle) {
                annotationToggle?.removeEventListener("click", toggleAnnotations);
                annotationToggle = nextToggle;
                annotationToggle?.addEventListener("click", toggleAnnotations);
            }
            frozen = !!nextFrozen;
            disabled = !!nextDisabled;
            if (down && (frozen || disabled && down.mode !== "inspect")) retire();
            else flush(true);
            if (annotationToggle) annotationToggle.disabled = disabled;
            updateSource(); showAnnotations();
        },
        reset: next => {
            if (!active) return;
            retire();
            for (const [input,key] of [[minX,"minX"],[minY,"minY"],[maxX,"maxX"],[maxY,"maxY"],[scaleX,"pixelsPerUnitX"],[scaleY,"pixelsPerUnitY"]]) input.value = String(next[key]);
            inputOffsetX=next.pixelOffsetX; inputOffsetY=next.pixelOffsetY;
            interpretation.value=next.nativeUpload ? "native" : "advanced"; resolution.value=next.uploadResolution; customTarget.value=next.uploadCustomTarget;
            useSceneImage.checked = next.useSceneImage;
            updateSource();
        },
        values: () => {
            if (!active || !svg.isConnected) return null;
            flush();
            return { minX:minX.value, minY:minY.value, maxX:maxX.value, maxY:maxY.value, pixelsPerUnitX:scaleX.value, pixelsPerUnitY:scaleY.value, pixelOffsetX:String(inputOffsetX), pixelOffsetY:String(inputOffsetY), useSceneImage:useSceneImage.checked,
                nativeUpload:interpretation.value==="native", uploadResolution:resolution.value, uploadCustomTarget:customTarget.value };
        },
        dispose: () => { active = false; retire(); for(const input of numericInputs) input.removeEventListener("input",numeric); interpretation.removeEventListener("change",prepareChoice); resolution.removeEventListener("change",prepareChoice); annotationToggle?.removeEventListener("click", toggleAnnotations); svg.removeEventListener("wheel", wheel); svg.removeEventListener("pointerdown", start); svg.removeEventListener("pointermove", move); svg.removeEventListener("pointerup", end); svg.removeEventListener("pointercancel", cancel); svg.removeEventListener("lostpointercapture", lostCapture); }
    };
};
window.reconcileV2SceneImageCapturePreview = (svg, disabled, annotationToggle, frozen = false) => svg?.__v2SceneImageCapturePreview?.reconcile?.(disabled, annotationToggle, frozen);
window.resetV2SceneImageCapturePreview = (svg, values) => svg?.__v2SceneImageCapturePreview?.reset?.(values);
window.readV2SceneImageCapturePreview = svg => {
    const state = svg?.__v2SceneImageCapturePreview;
    return state?.values?.() ?? null;
};
window.disposeV2SceneImageCapturePreview = svg => { svg?.__v2SceneImageCapturePreview?.dispose(); if (svg) delete svg.__v2SceneImageCapturePreview; };

// One dialog-local numeric context, independent of preview availability and draft
// values. Direct element references avoid document scanning or global focus policy.
window.createV2SceneCaptureFocusOwner = (fields, ...inputs) => {
    const dialog = fields?.closest?.("[role=dialog]");
    if (!(fields instanceof HTMLElement) || !(dialog instanceof HTMLElement) || !fields.isConnected || !dialog.isConnected) return null;
    fields.__v2SceneCaptureFocusOwner?.dispose();
    let active = true, lastNumeric = null;
    const usable = input => input instanceof HTMLInputElement && input.type === "number" && input.isConnected && fields.contains(input) && !input.disabled && !input.closest("[hidden]");
    lastNumeric = inputs.find(input => input === document.activeElement && usable(input)) || null;
    const remember = event => { if (active && usable(event.currentTarget)) lastNumeric = event.currentTarget; };
    inputs.forEach(input => input?.addEventListener("focus", remember));
    const owner = {
        restore: () => {
            if (!active || fields.__v2SceneCaptureFocusOwner !== owner || !fields.isConnected || !dialog.isConnected || !dialog.contains(fields) || dialog.dataset.v2ModalStage !== "ProposalOpen") return;
            // Committing temporarily disables every numeric control; do not clear
            // the context then. Hidden Native/None fields remain ineligible at restoration.
            if (usable(lastNumeric)) lastNumeric.focus(); else dialog.focus();
        },
        dispose: () => {
            active = false; lastNumeric = null;
            inputs.forEach(input => input?.removeEventListener("focus", remember));
            if (fields.__v2SceneCaptureFocusOwner === owner) delete fields.__v2SceneCaptureFocusOwner;
        }
    };
    fields.__v2SceneCaptureFocusOwner = owner;
    return owner;
};

window.focusAndSelectById = (id) => {
    requestAnimationFrame(() => window.focusAndSelect(document.getElementById(id)));
};

window.getElementSize = (element) => {
    const rectangle = element.getBoundingClientRect();
    return { width: rectangle.width, height: rectangle.height };
};

const sidebarSessionStateKey = "silksong-rando-logic.sidebar-state";
let sidebarScrollTimer = null;

document.addEventListener("scroll", (event) => {
    const sidebar = event.target;
    if (!(sidebar instanceof HTMLElement) || !sidebar.classList.contains("sidebar")) {
        return;
    }

    sidebar.classList.add("sidebar-scrolling");
    clearTimeout(sidebarScrollTimer);
    sidebarScrollTimer = setTimeout(() => sidebar.classList.remove("sidebar-scrolling"), 700);
}, true);

window.loadSidebarSessionState = () => {
    const value = sessionStorage.getItem(sidebarSessionStateKey);
    if (!value) {
        return null;
    }

    try {
        return JSON.parse(value);
    } catch {
        sessionStorage.removeItem(sidebarSessionStateKey);
        return null;
    }
};

window.saveSidebarSessionState = (state) => {
    sessionStorage.setItem(sidebarSessionStateKey, JSON.stringify(state));
};

window.loadRoomMapContextVisibility = () => {
    const visible = sessionStorage.getItem(roomMapContextVisibilityKey) !== "false";
    setRoomMapContextVisibility(visible);
    return visible;
};

window.saveRoomMapContextVisibility = (visible) => {
    setRoomMapContextVisibility(visible);
    sessionStorage.setItem(roomMapContextVisibilityKey, String(visible));
};

/* One mounted V2 page owns its map-context height interaction. The owner keeps
   this browser-local presentation preference out of room state and commits only
   a completed pointer gesture. */
window.createV2MapContextHeightOwner = (root) => {
    const host = root?.querySelector?.("[data-v2-map-context-height-host=true]"), handle = host?.querySelector?.("[data-v2-map-context-height-handle=true]");
    if (!(host instanceof HTMLElement) || !(handle instanceof HTMLElement)) return { dispose() {} };
    let disposed = false, ratio = roomContextPreferences.ratioTerm, drag = null;
    const clamp = value => Math.min(roomMapContextRatioMaximum, Math.max(roomMapContextRatioMinimum, value));
    const apply = value => applyRoomMapContextRatio(value);
    const commit = value => { ratio = clamp(value); apply(ratio); localStorage.setItem(roomMapContextHeightKey, String(ratio)); };
    const ratioFor = (height, width) => clamp(16 * height / width);
    const move = event => {
        if (!drag || disposed || event.pointerId !== drag.pointerId) return;
        apply(ratioFor(drag.height + event.clientY - drag.y, drag.width));
    };
    const end = event => {
        if (!drag || disposed || event.pointerId !== drag.pointerId) return;
        const current = ratioFor(drag.height + event.clientY - drag.y, drag.width); drag = null; window.removeEventListener("pointermove", move); window.removeEventListener("pointerup", end); window.removeEventListener("pointercancel", cancel); commit(current);
    };
    const cancel = () => {
        if (!drag) return;
        drag = null; window.removeEventListener("pointermove", move); window.removeEventListener("pointerup", end); window.removeEventListener("pointercancel", cancel); apply(ratio);
    };
    const down = event => {
        if (disposed || event.button !== 0) return;
        const bounds = host.getBoundingClientRect();
        if (bounds.width <= 0) return;
        event.preventDefault(); drag = { pointerId: event.pointerId, y: event.clientY, height: bounds.height, width: bounds.width };
        window.addEventListener("pointermove", move); window.addEventListener("pointerup", end); window.addEventListener("pointercancel", cancel);
    };
    handle.addEventListener("pointerdown", down); apply(ratio);
    return {
        dispose: () => { if (disposed) return; disposed = true; cancel(); handle.removeEventListener("pointerdown", down); }
    };
};

// One modal-local owner: resize/hover stay local; native search belongs to Blazor.
// Shared native picker helper is also used by distributed room import.
window.openSceneUploadPicker = (inputId) => {
    const input = document.getElementById(inputId);
    if (input instanceof HTMLInputElement && !input.disabled) {
        input.click();
    }
};

window.loadRoomZoneMapVisibility = () => {
    const visible = sessionStorage.getItem(roomZoneMapVisibilityKey) !== "false";
    setRoomZoneMapVisibility(visible);
    return visible;
};

window.saveRoomZoneMapVisibility = (visible) => {
    setRoomZoneMapVisibility(visible);
    sessionStorage.setItem(roomZoneMapVisibilityKey, String(visible));
};

// Editor navigation supplies direct stable field IDs. It never infers a row
// from DOM order, entity IDs, headings, anchors, or generated replacement IDs.
window.focusEditorField = (id) => {
    const field = document.getElementById(id);
    if (!(field instanceof HTMLElement)) {
        return;
    }

    field.closest(".room-editor-v2")?.[v2ChildInteractionOwnerKey]?.beforeFocus?.();
    field.focus();
    if (field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement) {
        field.select();
    }
};
window.focusV2ModalDialog = (id, externalModal) => {
    if (externalModal?.open) return false;
    const dialog = document.getElementById(id);
    if (!(dialog instanceof HTMLElement) || !dialog.isConnected) return false;
    dialog.focus();
    return document.activeElement === dialog;
};
const caretAtBoundary = (editor, key) => {
    if (editor instanceof HTMLSelectElement || editor.type === "checkbox") {
        return true;
    }

    const start = editor.selectionStart ?? 0;
    const end = editor.selectionEnd ?? 0;
    if (key === "ArrowLeft") return start === 0 && end === 0;
    if (key === "ArrowRight") return start === editor.value.length && end === editor.value.length;
    if (!(editor instanceof HTMLTextAreaElement)) return true;

    // Textarea up/down remains native until the caret reaches its first/last
    // visual line. Measure its own text/wrapping; navigation never discovers
    // another control or row from the DOM.
    const style = getComputedStyle(editor);
    const horizontalInsets = (Number.parseFloat(style.paddingLeft) || 0) + (Number.parseFloat(style.paddingRight) || 0) + (Number.parseFloat(style.borderLeftWidth) || 0) + (Number.parseFloat(style.borderRightWidth) || 0);
    const availableWidth = Math.max(1, editor.clientWidth - horizontalInsets);
    const canvas = document.createElement("canvas");
    const context = canvas.getContext("2d");
    if (!context) return false;
    context.font = style.font;
    const visualLines = (text) => {
        let lines = 1;
        let width = 0;
        for (const character of text) {
            if (character === "\n") { lines++; width = 0; continue; }
            const characterWidth = context.measureText(character).width;
            if (width && width + characterWidth > availableWidth) { lines++; width = characterWidth; }
            else width += characterWidth;
        }
        return lines;
    };
    const beforeLines = visualLines(editor.value.slice(0, start));
    const afterLines = visualLines(editor.value.slice(start));
    return key === "ArrowUp" ? beforeLines === 1 : afterLines === 1;
};

/* A mounted V2 page creates one root-local shared child owner for table
   dispatch, focus, drag feedback, and transient Requirements presentation. */
const v2ChildInteractionOwnerKey = Symbol("v2-child-interaction-owner");
window.createV2ChildInteractionOwner = (root, initialRequirementsContext) => {
      const existing = root[v2ChildInteractionOwnerKey];
      if(existing?.isLive?.())throw new Error("A V2 child interaction owner is already installed for this page root.");
      existing?.dispose?.();
        const owners = {}, configs = {}, tabSources = new WeakSet(), feedback = new Map(); let drag = null, disposed = false, requirementsContext = initialRequirementsContext ?? { rooms: [], checks: [], predicates: [], items: [], countables: [], souls: [], crests: [], methods: [] }, activeRequirement = null, suppressedRequirementBlur = null, closingRequirement = false, pointerRequirementCaret = null;
     const config = kind => configs[kind];
     const control = x => x instanceof HTMLInputElement || x instanceof HTMLTextAreaElement || x instanceof HTMLSelectElement;
      const requirementEditor = x => x instanceof HTMLTextAreaElement && x.matches("[data-v2-requirements-editor]");
      const expandedRequirementEditor = x => x instanceof HTMLTextAreaElement && x.matches("[data-v2-requirements-expanded-editor]");
       const identify = text => String(text).toLowerCase().replace(/[^\p{L}\p{Nd}\s]/gu, "").replace(/\s+/g, " ").trim();
       const sq1Syntax = "{difficulty} {predicate} [{soul}] {quantity?}";
       const dod1Syntax = "{difficulty} {predicate} [{direction?}]";
       const minSoulQuantityCuts = 2; // Difficulty, predicate and Soul; quantity may be omitted.
       const minDifficultyDirectionCuts = 1; // Difficulty and predicate; Direction may be omitted.
       const usesServerOperandView = syntax => syntax===sq1Syntax||syntax===dod1Syntax;
       // .NET char/Rune.IsWhiteSpace: NEL is whitespace, BOM/FEFF is not.
       const serverSpace = character => /[\u0009-\u000D\u0020\u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000]/u.test(character);
       const legacySpace = character => /\s/u.test(character);
       const trimRange = (text, start, end, space) => {
           while(start<end&&space(text[start]))start++;
           while(end>start&&space(text[end-1]))end--;
           return {start,end};
       };
       const identifyServer = text => {
           let result="", pendingSpace=false;
           for(const rune of text){
               if(serverSpace(rune))pendingSpace=result.length>0;
               else if(/[\p{L}\p{Nd}]/u.test(rune)){
                   // Invariant simple casing (not JS contextual or expanding casing).
                   result+=(pendingSpace?" ":"")+(rune==="\u0130"?rune:rune.toLowerCase());
                   pendingSpace=false;
               }
           }
           return result;
       };
       const addRequirementLookup = (lookup, key, value) => { const matches=lookup.get(key);if(matches)matches.push(value);else lookup.set(key,[value]); };
        // Keep every alias hit for Requirements recognition. Only Name coloring
        // consumes this distinct-definition summary on the same compiled bucket.
        const addFriendlyNameAliasLookup = (lookup, key, definition) => {
            addRequirementLookup(lookup,key,definition);
            const matches=lookup.get(key);
            matches.uniqueDefinition=matches.length===1?definition:matches.uniqueDefinition===definition?definition:null;
        };
         const compileRequirementView = (context,space,normalize) => {
               const roomsByReference=new Map(),checksByName=new Map(),checksByRoom=new Map(),itemAliases=new Map(),countableAliases=new Map(),soulAliases=new Map(),crestAliases=new Map(),methodAliases=new Map(),predicateAliasesByFirstToken=new Map(),predicateAliases=[],sq1Predicates=[],dod1Predicates=[];
             for(const room of context.rooms||[])addRequirementLookup(roomsByReference,normalize(room.referenceId),room);
             for(const check of context.checks||[]){const name=normalize(check.friendlyName);addRequirementLookup(checksByName,name,check);let roomChecks=checksByRoom.get(check.roomId);if(!roomChecks){roomChecks=new Map();checksByRoom.set(check.roomId,roomChecks);}addRequirementLookup(roomChecks,name,check);}
               for(const [rows,map] of [[context.items,itemAliases],[context.countables,countableAliases],[context.souls,soulAliases],[context.crests,crestAliases],[context.methods,methodAliases]])
                 for(const row of rows||[])for(const alias of row.aliases||[])addFriendlyNameAliasLookup(map,normalize(alias),row);
               for(const predicate of context.predicates||[])for(const alias of predicate.aliases||[]){
                   const input=predicate.inputSyntax;
                   if(space===legacySpace&&usesServerOperandView(input))continue;
                   const normalized=normalize(alias),tokens=normalized?normalized.split(" "):[];
                   if(!tokens.length)continue;
                   const candidate={predicate,tokens,normalizedAlias:normalized};
                   if(input===sq1Syntax)sq1Predicates.push(candidate);
                   else if(input===dod1Syntax)dod1Predicates.push(candidate);
                   else {addRequirementLookup(predicateAliasesByFirstToken,tokens[0],candidate);predicateAliases.push(candidate);}
               }
                return {space,normalize,roomsByReference,checksByName,checksByRoom,itemAliases,countableAliases,soulAliases,crestAliases,methodAliases,predicateAliasesByFirstToken,predicateAliases,sq1Predicates,dod1Predicates};
         };
          // Match the server's trimmed ordinal-ignore-case policy, not the
          // requirement vocabulary's punctuation-insensitive identification.
          const explanationKey = text => {
              const {start,end}=trimRange(text,0,text.length,serverSpace);
              let key="";
              for(const rune of text.slice(start,end)){
                  const code=rune.codePointAt(0),upper=rune.toUpperCase();
                  if((code>=0x1f80&&code<=0x1f87)||(code>=0x1f90&&code<=0x1f97)||(code>=0x1fa0&&code<=0x1fa7))
                      key+=String.fromCodePoint(code+8);
                  else if(code===0x1fb3||code===0x1fc3||code===0x1ff3)key+=String.fromCodePoint(code+9);
                  else key+=[...upper].length!==1||(code>127&&upper.codePointAt(0)<128)?rune:upper;
              }
              return key;
          };
          const compileRequirementsLookups = context => {
              const server=(context.predicates||[]).some(predicate=>usesServerOperandView(predicate.inputSyntax))
                  ?compileRequirementView(context,serverSpace,identifyServer):null;
              let postfixView=server;
              return {
                  ...compileRequirementView(context,legacySpace,identify),
                  explanationRoom:context.explanationRoomId?.toLowerCase(),
                  explanationCounts:(context.explanationReferences||[]).reduce((counts,reference)=>{
                      const key=explanationKey(reference);
                      if(key)counts.set(key,(counts.get(key)||0)+1);
                      return counts;
                  },new Map()),
                  server,
                  postfixView:()=>postfixView??=compileRequirementView(context,serverSpace,identifyServer)
              };
          };
       let requirementsLookups=compileRequirementsLookups(requirementsContext);
        const friendlyNameEditor = field => field instanceof HTMLTextAreaElement && field.matches("[data-v2-friendly-name-space]");
        const renderFriendlyName = field => {
            if(disposed||!friendlyNameEditor(field))return;
             mountedPaint.delete(field);
            const identity=identify(field.value), space=field.dataset.v2FriendlyNameSpace;
            let role=null;
              const namespaces=space==="enemies"?[[requirementsLookups.soulAliases,"soul"]]:space==="checks"?[[requirementsLookups.itemAliases,"item"],[requirementsLookups.countableAliases,"countable"]]:[];
             if(identity&&namespaces.length){
                 const probe=phrase=>namespaces.map(([lookup])=>lookup.get(phrase));
                 const exact=probe(identity), maximal=[];
                 // Any exact bucket is final, even when its definitions are ambiguous.
                 if(exact.some(Boolean))maximal.push(exact);
                 else{
                     const words=identity.split(" ");
                     let furthestEnd=0;
                     // Earlier starts and descending ends let a single frontier reject
                     // strict containment, without suppressing overlaps or separate hits.
                     for(let start=0;start<words.length;start++){
                         for(let end=words.length;end>start;end--){
                             const buckets=probe(words.slice(start,end).join(" "));
                             if(!buckets.some(Boolean))continue;
                             if(end>furthestEnd){maximal.push(buckets);furthestEnd=end;}
                             // Every shorter hit at this start is strictly contained.
                             break;
                         }
                     }
                 }
                 let definition=null, ambiguous=false;
                 for(const buckets of maximal)for(let index=0;index<buckets.length;index++){
                     const bucket=buckets[index];if(!bucket)continue;
                     const candidate=bucket.uniqueDefinition, candidateRole=namespaces[index][1];
                     if(!candidate||(definition&&(definition!==candidate||role!==candidateRole)))ambiguous=true;
                     else{definition=candidate;role=candidateRole;}
                 }
                 if(ambiguous)role=null;
             }
            if(role)field.dataset.v2FriendlyNameRole=role;
            else field.removeAttribute("data-v2-friendly-name-role");
             mountedPaint.set(field,{source:field.value,context:requirementsLookups,space,role:field.getAttribute("data-v2-friendly-name-role")});
        };
        const reconcileFriendlyNames = () => { if(!disposed)root.querySelectorAll("textarea[data-v2-friendly-name-space]").forEach(renderFriendlyName); };
      const setText = (node, text, cls = "") => { const span = document.createElement("span"); span.textContent = text; if (cls) span.className = cls; node.append(span); };
          const codePointBefore=(text,index)=>{if(index<=0)return "";const trailing=text.charCodeAt(index-1),leading=index>1?text.charCodeAt(index-2):0,start=trailing>=0xDC00&&trailing<=0xDFFF&&leading>=0xD800&&leading<=0xDBFF?index-2:index-1;return text.slice(start,index);};
          const codePointAt=(text,index)=>index>=text.length?"":String.fromCodePoint(text.codePointAt(index));
          const identifierCodePoint=value=>/[\p{L}\p{Nd}]/u.test(value);
          const wordAtIn=(text,word,index)=>text.slice(index,index+word.length)===word&&!identifierCodePoint(codePointBefore(text,index))&&!identifierCodePoint(codePointAt(text,index+word.length));
         const parseRequirementsV2 = (source, roomId, archivedLookups=null) => {
             const seePositions=[];
             for(let at=source.indexOf("SEE");at>=0;at=source.indexOf("SEE",at+3))
                 if(wordAtIn(source,"SEE",at))seePositions.push(at);
             const trackOpaque=seePositions.length>0;
             let postfix;
             const exposesSee = ({opaque}) => {
                 let range=0;
                 return seePositions.some(at=>{
                     while(range<opaque.length&&opaque[range].end<=at)range++;
                     return range===opaque.length||opaque[range].start>at||opaque[range].end<at+3;
                 });
             };
             if(trackOpaque){
                 postfix=parseRequirementsV2WithSpace(source,roomId,serverSpace,true,true,archivedLookups);
                 if(exposesSee(postfix)){
                     if(!postfix.sawSee)postfix.danger=true;
                     return postfix;
                 }
             }
             let ordinary=parseRequirementsV2WithSpace(source,roomId,legacySpace,false,trackOpaque,archivedLookups);
             if(ordinary.boundaryDifference){
                 // Either walk can find participation by a server-lexical shape;
                 // a divergent gap alone must not replace legacy expression paint.
                 const server=parseRequirementsV2WithSpace(source,roomId,serverSpace,false,trackOpaque,archivedLookups);
                 if(ordinary.usedServerOperands||server.usedServerOperands)ordinary=server;
             }
             // Only the selected ordinary walk can confirm that every SEE
             // was opaque. Disagreement must not authorize fallback.
             return postfix&&exposesSee(ordinary)?{...postfix,danger:true}:ordinary;
        };
         const parseRequirementsV2WithSpace = (source, roomId, expressionSpace, seeMode=false, trackOpaque=false, archivedLookups=null) => {
           const spans=[], attachments=[], opaque=[], add=(text,cls="")=>spans.push([text,cls]); let danger=false, at=0, stopped=false;
          const serverView=requirementsLookups.server;
          let usedServerOperands=false,boundaryDifference=false,sawSee=false;
         const mark=(text,cls="requirements-malformed")=>{danger=true;add(text,cls);};
          const wordAt=(word,index)=>wordAtIn(source,word,index);
                const syntax = { only:"{predicate}", optional:"{difficulty?} {predicate}", required:"{difficulty} {predicate}", direction:"{predicate} [{direction}]", optionalDirection:"{predicate} [{direction?}]", item:"{predicate} {item}", check:"{predicate} {check}", quantity:"{predicate} {quantity}", difficultySoul:"{difficulty} {predicate} [{soul}]", soul:"{predicate} [{soul}]", countable:"{predicate} {quantity} {countable}", countableFirst:"{predicate} {countable} {quantity}", crestDirection:"[{crest}] {predicate} {direction}", difficultyCrest:"{difficulty} [{crest}] {predicate}", optionalCrestDirection:"[{crest?}] {predicate} {direction}", difficultyOptionalCrest:"{difficulty} [{crest?}] {predicate}", difficultyMethod:"{difficulty} [{method}] {predicate}" };
             const quantityShapes = ["{predicate} {quantity?}", "{predicate} [{direction}] {quantity?}", "{difficulty} {predicate} {quantity?}", "{difficulty} {predicate} {quantity}", "{difficulty} [{method}] {predicate} {quantity?}", "{predicate} [{direction?}] {quantity?}", "{difficulty} [{crest}] {predicate} {quantity?}", sq1Syntax];
            const additionalOperandShapes = ["{predicate} [{method}]", "{difficulty} {predicate} [{direction}]", dod1Syntax];
            const operandShapes=new Map([...Object.values(syntax).filter(pattern=>pattern.includes("[")),...quantityShapes,...additionalOperandShapes].map(pattern=>[pattern,pattern.split(" ").map(marker=>({role:marker.replace(/[\[\]{}?]/gu,""),optional:marker.includes("?"),list:marker.startsWith("[")}))]));
            // Composed final Quantity is raw syntax: optional omission, N, or separate plain x/X N.
           // Legacy Quantity only uses normalized/unbounded digits; Countable has no marker.
           const rawChunks = (text,space) => {
               if(space===legacySpace)return [...text.matchAll(/\S+/gu)].map(match=>({start:match.index,end:match.index+match[0].length}));
               const chunks=[],end=text.length;
               let start=0;
               while(start<end){
                   if(space(text[start])){start++;continue;}
                   let next=start+1;
                   while(next<end&&!space(text[next]))next++;
                   chunks.push({start,end:next});
                   start=next;
               }
               return chunks;
            };
           const composedQuantity = (text, part, optional, space) => {
                const raw=text.slice(part.start,part.end), tokens=rawChunks(raw,space);
                if(!tokens.length)return optional?{identity:"",roles:[]}:null;
                const spelling=token=>raw.slice(token.start,token.end);
                if(tokens.length!==1&&(tokens.length!==2||!/^[xX]$/u.test(spelling(tokens[0]))))return null;
                const number=tokens.at(-1),token=spelling(number),start=part.start+number.start;
                if(!/^(?:0|[1-9][0-9]*)$/u.test(token)||Number(token)>2147483647)return null;
                return {identity:raw,roles:[{start,end:start+token.length,className:"requirements-quantity"}]};
           };
           const difficulty = new Set(["easy","medium","hard","cbt","intended"]), direction = new Set(["left","right","up","down","both","either","any","all"]);
            const tokenizeAtom = (text,view) => { const chunks=rawChunks(text,view.space).map(chunk=>({...chunk,identity:view.normalize(text.slice(chunk.start,chunk.end))})),meaningful=chunks.filter(chunk=>chunk.identity);return {text,chunks,meaningful}; };
               const matchingCandidates = (tokens,view) => { if(!tokens.length)return [];const matches=(view.predicateAliasesByFirstToken.get(tokens[0].identity)||[]).map(candidate=>({candidate,difficultyEnabled:false,invalidDifficulty:false}));if(tokens.length>1)for(const candidate of view.predicateAliasesByFirstToken.get(tokens[1].identity)||[]){const input=candidate.predicate.inputSyntax;if(difficulty.has(tokens[0].identity)&&(input===syntax.optional||input===syntax.required||input===syntax.difficultySoul))matches.push({candidate,difficultyEnabled:true,invalidDifficulty:false});else if(!difficulty.has(tokens[0].identity)&&(input===syntax.required||input===syntax.difficultySoul))matches.push({candidate,difficultyEnabled:false,invalidDifficulty:true});}return matches; };
           const matchedPrefix = (tokens,candidate,start) => { if(start+candidate.tokens.length>tokens.length)return null;for(let index=0;index<candidate.tokens.length;index++)if(tokens[start+index].identity!==candidate.tokens[index])return null;return {next:start+candidate.tokens.length,prefixEnd:tokens[start+candidate.tokens.length-1].end}; };
            const trimText = (text,space) => {const range=trimRange(text,0,text.length,space);return text.slice(range.start,range.end);};
            const argumentStart = (text,prefixEnd,space) => {while(prefixEnd<text.length&&space(text[prefixEnd]))prefixEnd++;return prefixEnd;};
          const scoped = (raw,prefixEnd,space) => { const rest=raw.slice(argumentStart(raw,prefixEnd,space)), words=[]; for(let index=0;index<rest.length;){const word=wordAtIn(rest,"IN",index)?"IN":wordAtIn(rest,"THE",index)?"THE":wordAtIn(rest,"GLOBAL",index)?"GLOBAL":null;if(word){words.push({word,index});index+=word.length;}else index++;} if(words.some(x=>x.word==="GLOBAL"))return { state:"unknown" }; if(words.length===0)return { state:"local", name:rest }; if(words.length!==1)return { state:"malformed" }; const qualifier=words[0]; if(qualifier.word==="THE"&&qualifier.index===0)return trimText(rest.slice(3),space)?{state:"the",name:rest.slice(argumentStart(rest,3,space)),qualifier}:{state:"malformed"}; if(qualifier.word==="IN"&&qualifier.index>0&&trimText(rest.slice(qualifier.index+2),space))return {state:"in",name:rest.slice(0,trimRange(rest,0,qualifier.index,space).end),room:rest.slice(argumentStart(rest,qualifier.index+2,space)),qualifier}; return {state:"malformed"}; };
           const validListStructure = (text,space=legacySpace) => {
              let opening=-1;
              for(let index=0;index<text.length;index++){
                  const character=text[index];
                  if(character==="["){if(opening>=0)return false;opening=index;}
                  else if(character==="]"){
                      if(opening<0)return false;
                      const entries=text.slice(opening+1,index).split(",");
                       if(entries.some(entry=>space===legacySpace?!entry.trim():trimRange(entry,0,entry.length,space).start===entry.length))return false;
                      opening=-1;
                  }else if(character===","&&opening<0)return false;
                   else if(opening>=0&&(character==="("||character===")"||wordAtIn(text,"AND",index)||wordAtIn(text,"OR",index)||wordAtIn(text,"SEE",index)))return false;
              }
              return opening<0;
          };
           // Callers have already validated list structure. Cuts never lie
           // inside a list and are shared by applications, guidance and pairs.
           const operandCuts = (text,space) => {
               const cuts=[];let bracket=false;
              for(let index=0;index<text.length;index++){
                  if(text[index]==="[")bracket=true;else if(text[index]==="]")bracket=false;
                   if(!bracket&&space(text[index])&&index>0&&!space(text[index-1]))cuts.push(index);
               }
               return cuts;
           };
           const operandPartitions = (text,slots,{space,normalize},cuts) => {
              const result=[];
              const hasMeaningfulTail=()=>{
                  let start=text.length;
                  while(start>0&&!space(text[start-1]))start--;
                  return normalize(text.slice(start));
              };
              const split=(start,slot,prefix)=>{
                   while(start<text.length&&space(text[start]))start++;
                  if(slot===slots.length-1){if(start<text.length||slots[slot].optional)result.push([...prefix,{start,end:text.length}]);return;}
                  for(const end of cuts)if(end>start)split(end,slot+1,[...prefix,{start,end}]);
                   // Punctuation-only raw suffix is not optional Direction/Quantity omission.
                  if(slot===slots.length-2&&slots.at(-1).optional&&start<text.length&&(hasMeaningfulTail()||slots[slot].role==="soul"&&text.endsWith("]")))result.push([...prefix,{start,end:text.length},{start:text.length,end:text.length}]);
              };
               split(0,0,[]);
               // Only the approved leading optional Crest may be absent; all present boundaries still compete.
                if(slots.length===3&&slots[0].role==="crest"&&slots[0].optional&&slots[0].list&&slots[1].role==="predicate"&&!slots[1].optional&&!slots[1].list&&slots[2].role==="direction"&&!slots[2].optional&&!slots[2].list)
                    split(0,1,[{start:0,end:0}]);
                // The fifteenth descriptor alone admits an empty middle Crest. Keep every
                // full difficulty/predicate boundary and exact raw ranges, without skipping text.
                if(slots.length===3&&slots[0].role==="difficulty"&&!slots[0].optional&&!slots[0].list&&slots[1].role==="crest"&&slots[1].optional&&slots[1].list&&slots[2].role==="predicate"&&!slots[2].optional&&!slots[2].list)
                    for(const end of cuts){
                        let start=end;while(start<text.length&&space(text[start]))start++;
                        if(start<text.length)result.push([{start:0,end},{start:end,end},{start,end:text.length}]);
                    }
                 // QTY2 alone admits both supporting slots absent and empty-middle Direction
                 // with present Quantity. Keep every complete boundary and actual source range.
                 if(slots.length===3&&slots[0].role==="predicate"&&!slots[0].optional&&!slots[0].list&&slots[1].role==="direction"&&slots[1].optional&&slots[1].list&&slots[2].role==="quantity"&&slots[2].optional&&!slots[2].list){
                     if(text.length&&hasMeaningfulTail())result.push([{start:0,end:text.length},{start:text.length,end:text.length},{start:text.length,end:text.length}]);
                     for(const end of cuts){
                         let start=end;while(start<text.length&&space(text[start]))start++;
                         if(start<text.length)result.push([{start:0,end},{start:end,end},{start,end:text.length}]);
                     }
                 }
                 return result;
          };
           const operandValues = (text,part,slot,space) => {
              const raw=text.slice(part.start,part.end);
              if(!raw)return slot.optional?[]:null;
              if(!/[\[\],]/u.test(raw))return [part];
              if(!slot.list||!raw.startsWith("[")||!raw.endsWith("]")||/[\[\]]/u.test(raw.slice(1,-1)))return null;
              const entries=[];let start=part.start+1;
              for(const entry of raw.slice(1,-1).split(",")){
                   entries.push(trimRange(text,start,start+entry.length,space));start+=entry.length+1;
              }
              return entries;
          };
           const positionedServerPredicate = ({tokenized,cuts},view) => {
               const {text}=tokenized,{space,normalize}=view;
               const aliases=new Set([...view.sq1Predicates,...view.dod1Predicates].map(candidate=>candidate.normalizedAlias));
               const ends=[...cuts,text.length];
               const isPredicate=(start,end)=>{
                   const raw=text.slice(start,end);
                   return !/[\[\],]/u.test(raw)&&aliases.has(normalize(raw));
               };
               // Only a full predicate span at the application start (missing
               // Difficulty) or following a complete Difficulty can guide.
               for(const end of ends)if(isPredicate(0,end))return true;
               for(const cut of cuts){
                   const leading=text.slice(0,cut);
                   if(/[\[\],]/u.test(leading)||!difficulty.has(normalize(leading)))continue;
                   const start=argumentStart(text,cut,space);
                   for(const end of ends)if(end>start&&isPredicate(start,end))return true;
               }
               return false;
           };
           const operandCandidates = ({tokenized,cuts},view,candidates,guidance=true) => {
               const complete=[];let incomplete=false,rejectedAllocation=false;
               const {text,meaningful:tokens}=tokenized,{space,normalize}=view;
               for(const candidate of candidates){
                   const slots=operandShapes.get(candidate.predicate.inputSyntax);if(!slots)continue;
                  // Per managed alias, not across definitions/aliases or formatted outputs.
                  const interpretations=new Map();
                  // Recognition guidance only; complete interpretation always uses all raw boundaries below.
                   if(guidance&&!incomplete&&tokens.some((_,start)=>matchedPrefix(tokens,candidate,start)))incomplete=true;
                   for(const parts of operandPartitions(text,slots,view,cuts)){
                      const predicateIndex=slots.findIndex(slot=>slot.role==="predicate"),predicateRaw=text.slice(parts[predicateIndex].start,parts[predicateIndex].end);
                       if(/[\[\],]/u.test(predicateRaw)||normalize(predicateRaw)!==candidate.normalizedAlias)continue;
                       if(guidance)incomplete=true;
                       let valid=true;const roles=[],identities=[];
                      for(let index=0;index<slots.length&&valid;index++){
                           const slot=slots[index];if(slot.role==="predicate")continue;
                           if(slot.role==="quantity"){
                                const quantity=composedQuantity(text,parts[index],slot.optional,space);
                                if(!quantity){valid=false;if(/[\[\],]/u.test(text.slice(parts[index].start,parts[index].end)))rejectedAllocation=true;break;}
                               identities.push(quantity.identity);roles.push(...quantity.roles);continue;
                           }
                           const values=operandValues(text,parts[index],slot,space);
                           if(values===null){valid=false;if(/[\[\],]/u.test(text.slice(parts[index].start,parts[index].end)))rejectedAllocation=true;break;}
                           identities.push(values.map(value=>normalize(text.slice(value.start,value.end))));
                          for(const value of values){
                               const identity=normalize(text.slice(value.start,value.end));
                              if(slot.role==="difficulty")valid=difficulty.has(identity);
                              else if(slot.role==="direction")valid=direction.has(identity);
                                 else {const map={crest:view.crestAliases,method:view.methodAliases,soul:view.soulAliases}[slot.role];if(!map)throw new Error("Unexpected approved typed operand role.");valid=(map.get(identity)?.length??0)===1;}
                              if(!valid)break;
                              roles.push({...value,className:`requirements-${slot.role}`});
                          }
                      }
                      if(valid){
                          // Arrays retain slot/entry boundaries, order and repeated authored alternatives.
                          const key=JSON.stringify(identities),existing=interpretations.get(key);
                           if(!existing)interpretations.set(key,{type:"non-check",roles});
                          else for(let index=0;index<roles.length;index++){
                              // Equivalent allocations differ only at ignored boundary punctuation. Color their
                              // common exact operand span; leave the boundary in raw ordinary foreground, no winner.
                              existing.roles[index].start=Math.max(existing.roles[index].start,roles[index].start);
                              existing.roles[index].end=Math.min(existing.roles[index].end,roles[index].end);
                          }
                      }
                  }
                  complete.push(...interpretations.values());
              }
               return {complete,incomplete,rejectedAllocation};
          };
            const renderDependency = (raw,candidate,space) => {
                const operandStart=argumentStart(raw,candidate.prefixEnd,space),operand=raw.slice(operandStart);
                add(raw.slice(0,candidate.prefixEnd));add(raw.slice(candidate.prefixEnd,operandStart));
                const typedName = name => {
                    const range=trimRange(name,0,name.length,space);
                    add(name.slice(0,range.start));add(name.slice(range.start,range.end),candidate.className);add(name.slice(range.end));
                };
                if(candidate.scope.state==="the"){add("THE","requirements-syntax");typedName(operand.slice(3));}
                else if(candidate.scope.state==="in"){
                    const offset=candidate.scope.qualifier.index;
                    typedName(operand.slice(0,offset));add("IN","requirements-syntax");typedName(operand.slice(offset+2));
                }else add(operand,candidate.className);
            };
             const renderNonCheck = (raw,candidate) => {
                if(!candidate.roles){if(!candidate.className){add(raw);return;}add(raw.slice(0,candidate.argumentStart));add(raw.slice(candidate.argumentStart,candidate.argumentEnd),candidate.className);add(raw.slice(candidate.argumentEnd));return;}
               const roles=candidate.roles;
               let cursor=0;
                for(const role of roles){add(raw.slice(cursor,role.start));add(raw.slice(role.start,role.end),role.className);cursor=role.end;}
               add(raw.slice(cursor));
           };
           // Quantity spelling is raw, unlike alias identity. Never skip a punctuation-only chunk here.
            const countableArgument = (text,prefixEnd,view,countableFirst) => {
                const start=argumentStart(text,prefixEnd,view.space),tail=text.slice(start),chunks=rawChunks(tail,view.space);
                if(chunks.length<2)return null;
                const quantity=countableFirst?chunks.at(-1):chunks[0],token=tail.slice(quantity.start,quantity.end);
                if(!/^(?:0|[1-9][0-9]*)$/u.test(token)||Number(token)>2147483647)return null;
                const countableStart=countableFirst?start:start+chunks[1].start;
                const countableEnd=countableFirst?start+chunks.at(-2).end:text.length;
                const counted={start:countableStart,end:countableEnd,className:"requirements-countable"};
                const amount={start:start+quantity.start,end:start+quantity.end,className:"requirements-quantity"};
                return {identity:view.normalize(text.slice(countableStart,countableEnd)),roles:countableFirst?[counted,amount]:[amount,counted]};
            };
            const ordinaryCandidates = (tokenized,view,nonCheckOnly) => {
                const {text,chunks,meaningful:tokens}=tokenized,{space,normalize}=view;
                const complete=[];let incomplete=false,malformed=false,forbiddenGlobal=false;
                if(/[\[\],]/u.test(text))return {complete,incomplete,malformed,forbiddenGlobal};
                for(const entry of matchingCandidates(tokens,view)){
                    const input=entry.candidate.predicate.inputSyntax;
                    if(operandShapes.has(input)||nonCheckOnly&&input===syntax.check)continue;
                    const shifted=entry.difficultyEnabled||entry.invalidDifficulty,match=matchedPrefix(tokens,entry.candidate,shifted?1:0);
                    if(!match)continue;
                    const exact=match.next===tokens.length,restNorm=tokens.slice(match.next).map(token=>token.identity).join(" ");
                    if(input===syntax.only&&!shifted&&exact)complete.push({type:"plain"});
                    if(input===syntax.optional||input===syntax.required){
                        if(exact&&(input===syntax.optional||entry.difficultyEnabled)){
                            const first=chunks[0];
                            complete.push(entry.difficultyEnabled&&difficulty.has(first.identity)?{type:"non-check",argumentStart:first.start,argumentEnd:first.end,className:"requirements-difficulty"}:{type:"plain"});
                        }else if(exact&&!entry.difficultyEnabled)incomplete=true;
                    }
                    if(shifted)continue;
                    if(input===syntax.countable||input===syntax.countableFirst){
                        const argument=countableArgument(text,match.prefixEnd,view,input===syntax.countableFirst);
                        if(argument)for(const row of view.countableAliases.get(argument.identity)||[])complete.push({type:"non-check",roles:argument.roles});
                        incomplete=true;
                    }
                    // Quantity only allows normalized 0 or the existing positive digit spelling; Countable and
                    // composed quantity take raw chunks with the selected whitespace.
                    if(input===syntax.quantity){
                        if(/^(?:0|[1-9][0-9]*)$/u.test(restNorm))complete.push({type:"non-check",argumentStart:argumentStart(text,match.prefixEnd,space),argumentEnd:text.length,className:"requirements-quantity"});
                        else incomplete=true;
                    }
                    if(input===syntax.item){
                        for(const row of view.itemAliases.get(restNorm)||[])complete.push({type:"non-check",argumentStart:argumentStart(text,match.prefixEnd,space),argumentEnd:text.length,className:"requirements-item"});
                        incomplete=true;
                    }
                    if(input===syntax.check){
                        const scope=scoped(text,match.prefixEnd,space);
                        if(scope.state==="malformed"){malformed=true;continue;}
                        if(scope.state==="unknown"){forbiddenGlobal=true;continue;}
                        if(!trimText(scope.name,space)){incomplete=true;continue;}
                        let targetRoom=roomId,className="requirements-local";
                        if(scope.state==="the"){targetRoom=null;className="requirements-global";}
                        if(scope.state==="in"){
                            const rooms=view.roomsByReference.get(normalize(scope.room))||[];
                            if(rooms.length!==1){complete.push({type:"dependency",resolved:false,prefixEnd:match.prefixEnd,scope,className:"requirements-unresolved"});continue;}
                            targetRoom=rooms[0].roomId;className="requirements-in";
                        }
                        const name=normalize(scope.name),matches=targetRoom===null?(view.checksByName.get(name)||[]):(view.checksByRoom.get(targetRoom)?.get(name)||[]);
                        const resolved=matches.length===1;
                        complete.push({type:"dependency",resolved,prefixEnd:match.prefixEnd,scope,className:resolved?className:"requirements-unresolved"});
                    }
                }
                return {complete,incomplete,malformed,forbiddenGlobal};
            };
             const analyzeAtom = (original,view) => {
                 const range=trimRange(original,0,original.length,view.space),text=original.slice(range.start,range.end);
                 const structural=!!text&&validListStructure(text,view.space);
                 return {range,tokenized:tokenizeAtom(text,view),structural,cuts:structural?operandCuts(text,view.space):[]};
             };
             const serverOperandCandidates = (analysis,view) => {
                 const assess=(aliases,minCuts)=>analysis?.structural&&aliases.length&&analysis.cuts.length>=minCuts
                     ?operandCandidates(analysis,view,aliases,false):null;
                 return {
                     sq1:assess(view.sq1Predicates,minSoulQuantityCuts),
                     dod1:assess(view.dod1Predicates,minDifficultyDirectionCuts)
                 };
             };
             const hasServerCompletion = scoped => !!(scoped?.sq1?.complete.length||scoped?.dod1?.complete.length);
             const successfulCandidate = candidate => candidate.type!=="dependency"||candidate.resolved;
             const describeAtom = (analysis,view,scoped,nonCheckOnly=false) => {
                 if(!analysis.structural)return {complete:[],structuralFailure:true};
                 const {tokenized}=analysis;
                 const operands=operandCandidates(analysis,view,view.predicateAliases,!nonCheckOnly);
                 const ordinary=ordinaryCandidates(tokenized,view,nonCheckOnly);
                 // Keep unresolved check candidates for legacy guidance, but not
                 // as competitors against a successful whole SQ2 or DOD1 application.
                 const competitors=hasServerCompletion(scoped)
                     ?ordinary.complete.filter(successfulCandidate)
                     :ordinary.complete;
                 return {complete:[...operands.complete,...competitors,...(scoped?.sq1?.complete||[]),...(scoped?.dod1?.complete||[])],
                     incomplete:operands.incomplete||ordinary.incomplete,
                     malformedScope:ordinary.malformed,forbiddenGlobal:ordinary.forbiddenGlobal,
                     rejectedAllocation:operands.rejectedAllocation||scoped?.sq1?.rejectedAllocation||scoped?.dod1?.rejectedAllocation};
             };
             const completeNonCheck = (raw,view) => {
                 const analysis=analyzeAtom(raw,view);
                 if(!analysis.structural)return null;
                 const scoped=serverOperandCandidates(analysis,view);
                 if(scoped.dod1?.complete.length)return "dod1";
                 if(scoped.sq1?.complete.length)return "sq2";
                 return describeAtom(analysis,view,null,true).complete.length?"legacy":null;
             };
             const adjacentCompleteOperands = ({tokenized,cuts},view,requireServerOperand=false) => {
                 const {text}=tokenized;
                 const minCuts=view.dod1Predicates.length?minDifficultyDirectionCuts:minSoulQuantityCuts;
                 let pair=null;
                 for(const [index,cut] of cuts.entries()){
                     if(requireServerOperand&&index<minCuts&&cuts.length-index-1<minCuts)continue;
                     const left=completeNonCheck(text.slice(0,cut),view);
                     if(!left)continue;
                     const right=completeNonCheck(text.slice(argumentStart(text,cut,view.space)),view);
                     if(!right)continue;
                     if(left==="dod1"||right==="dod1")return "dod1";
                     if(!requireServerOperand||left!=="legacy"||right!=="legacy"){
                         pair="other";
                         if(!view.dod1Predicates.length)break;
                     }
                 }
                 return pair;
             };
                // Only a proven DOD1 pair can displace unresolved whole-check
                // guidance; keep all genuine whole competitors and scope facts.
                const preferDod1Pair = (outcome,pair) => pair==="dod1"
                    ?{...outcome,complete:outcome.complete.filter(successfulCandidate)}:outcome;
                const canAttach = ({complete}) => complete.length===1
                    &&successfulCandidate(complete[0]);
                let atomCanAnnotate=false;
                const atom = original => {
                  const legacyView=requirementsLookups;
                  const render = (analysis,outcome,view,diagnosis,scoped=null,actualArchive=false) => {
                     if(trackOpaque){
                         // Legacy/SQ2 ordinary archive paint remains cleared.
                         // Only that path needs a separate real opacity check.
                         const actual=view.space===legacySpace?archivedLookups:archivedLookups?.server;
                         atomCanAnnotate=canAttach(!actualArchive&&actual
                             ?describeAtom(analysis,actual,scoped):outcome);
                     }
                     const {range}=analysis;
                    if(range.start)add(original.slice(0,range.start));
                    const raw=original.slice(range.start),{complete}=outcome;
                     if(complete.length===1){
                         const candidate=complete[0];
                         if(candidate.type==="dependency"){
                             // When selection used real archive facts, mute only
                             // the displayed dependency, not its eligibility.
                             renderDependency(raw,actualArchive
                                 ?{...candidate,className:"requirements-unresolved"}:candidate,view.space);
                         }
                        else if(candidate.type==="non-check")renderNonCheck(raw,candidate);
                        else add(raw);
                        return true;
                    }
                    if(complete.length>1){add(raw,"requirements-unresolved");return true;}
                     mark(raw,diagnosis);
                     return false;
                 };
                  const sharedDiagnosis = (outcome,pair,guidance) => {
                     if(outcome.structuralFailure||outcome.malformedScope)return "requirements-malformed";
                     if(outcome.forbiddenGlobal)return "requirements-unknown";
                     if(pair)return "requirements-malformed";
                     if(guidance||outcome.incomplete)return "requirements-incomplete";
                      return outcome.rejectedAllocation?"requirements-malformed":"requirements-unknown";
                  };
                  const renderShared = (analysis,view,scoped,pair=null) => {
                      // A whole DOD1 match or proven DOD1 pair owns archive
                      // adjudication using actual facts. The postfix view is
                      // already actual. Neither decision depends on the paint.
                      const actualArchive=!!archivedLookups&&(seeMode||scoped.dod1?.complete.length>0||pair==="dod1");
                      const owner=actualArchive&&!seeMode?archivedLookups.server:view;
                      const whole=describeAtom(analysis,owner,scoped);
                      if(seeMode&&(!whole.complete.length||owner.dod1Predicates.length&&whole.complete.some(candidate=>!successfulCandidate(candidate))))
                          pair=adjacentCompleteOperands(analysis,owner);
                      const outcome=preferDod1Pair(whole,pair);
                      const known=render(analysis,outcome,owner,sharedDiagnosis(outcome,pair,false),scoped,actualArchive);
                      return seeMode?canAttach(outcome):known;
                  };
                  if(seeMode){
                      // Use one server-space assessment for both operand
                      // completion and paint. Legacy guidance cannot veto it.
                      const view=requirementsLookups.postfixView(),analysis=analyzeAtom(original,view);
                      return renderShared(analysis,view,serverOperandCandidates(analysis,view));
                  }
                 const server=serverView?analyzeAtom(original,serverView):null;
                 const scoped=server&&serverOperandCandidates(server,serverView);
                 const whole=hasServerCompletion(scoped);
                 // Eligibility is independent of the winning diagnostic. A proven
                 // pair can nominate a view whose whole candidate then wins.
                 const pair=server?.structural&&!scoped.dod1?.complete.length&&(!whole||serverView.dod1Predicates.length)
                     ?adjacentCompleteOperands(server,serverView,true):null;
                 if(whole||pair){
                     usedServerOperands=true;
                     return renderShared(server,serverView,scoped,pair);
                 }
                 const legacy=analyzeAtom(original,legacyView);
                 const outcome=describeAtom(legacy,legacyView,null);
                 if(server?.structural&&!outcome.complete.length&&positionedServerPredicate(server,serverView)){
                     const shared=describeAtom(server,serverView,scoped);
                     const diagnosis=sharedDiagnosis(shared,false,true);
                     if(!shared.complete.length&&diagnosis==="requirements-incomplete"){
                         usedServerOperands=true;
                          return render(server,shared,serverView,diagnosis,scoped);
                     }
                 }
                 // Preserve the historical precedence for standalone older forms.
                 const diagnosis=outcome.structuralFailure||outcome.malformedScope||outcome.rejectedAllocation?"requirements-malformed":
                     outcome.forbiddenGlobal?"requirements-unknown":outcome.incomplete?"requirements-incomplete":
                     !outcome.complete.length&&adjacentCompleteOperands(legacy,legacyView)?"requirements-malformed":"requirements-unknown";
                 return render(legacy,outcome,legacyView,diagnosis);
             };
         const expression=(end=false,depth=0,recognition={})=>{
            let expect=true, operators=new Set(), lastKnown=false, saw=false, lastOperator=null, attachable=false, attached=false, annotated=false, complete=true;
            let operandStart=0, operandEnd=0;
            while(at<source.length){
             const gapStart=at;
             if(serverView&&expressionSpace===legacySpace&&!boundaryDifference&&(legacySpace(source[at])||serverSpace(source[at]))){
                 let next=at,different=false;
                 while(next<source.length&&(legacySpace(source[next])||serverSpace(source[next]))){
                     if(legacySpace(source[next])!==serverSpace(source[next]))different=true;
                     next++;
                 }
                  boundaryDifference=different&&(next===source.length||source[next]==="("||source[next]===")"||wordAt("AND",next)||wordAt("OR",next));
              }
               while(at<source.length&&expressionSpace(source[at]))at++;
             const gap=source.slice(gapStart,at);
             if(at===source.length){if(gap)add(gap);break;}
             const operator=wordAt("AND",at)?"AND":wordAt("OR",at)?"OR":null;
               const see=seeMode&&wordAt("SEE",at);
              if(gap&&(operator||see||source[at]==="("||source[at]===")"))add(gap);
               if(end&&source[at]===")"){if(expect){if(lastOperator!==null)spans[lastOperator][1]="requirements-malformed";mark(")");}else add(")",`requirements-paren-depth-${(depth - 1) % 4}`);at++;recognition.complete=!expect&&complete;return !expect;} if(!end&&source[at]===")"){mark(")");at++;expect=false;attachable=complete=false;if(seeMode)lastKnown=false;else atomCanAnnotate=false;continue;}
              if(source[at]==="("){
                   if(!expect&&!annotated&&(seeMode?attachable:lastKnown)){
                      const start=at++;
                      let escaped=false,nested=false;
                      while(at<source.length&&source[at]!==")"){
                          if(source[at]==="\\")escaped=true;
                          if(source[at]==="(")nested=true;
                          at++;
                      }
                       if(at>=source.length||escaped||nested){
                           mark(source.slice(start,at));stopped=seeMode;return false;
                       }
                       const text=source.slice(start,++at);
                       if(trackOpaque&&atomCanAnnotate)opaque.push({start,end:at});
                       add(text,"requirements-annotation");
                      operandEnd=at;lastKnown=false;annotated=true;continue;
                  }
                   if(!expect){
                       mark("(");at++;attachable=complete=atomCanAnnotate=false;
                       if(seeMode){stopped=true;return false;}
                       continue;
                   }
                  const opening=spans.length,group={};operandStart=at;
                  add("(",`requirements-paren-depth-${depth % 4}`);at++;
                   if(!expression(true,depth+1,group))spans[opening][1]="requirements-malformed";
                   if(stopped)return false;
                  operandEnd=at;lastKnown=false;expect=false;saw=true;attachable=!!group.complete;
                  annotated=true;complete&&=attachable;attached=false;continue;
              }
                if(operator){if(expect){mark(operator);complete=false;}else{operators.add(operator);lastOperator=spans.length;add(operator,operators.size>1?"requirements-malformed":"requirements-syntax");if(operators.size>1){danger=true;complete=false;}expect=true;}at+=operator.length;lastKnown=attachable=attached=false;continue;}
               if(see){
                   sawSee=true;
                  at+=3;
                  const start=at;
                  let repeated=false, referenceDepth=0;
                  while(at<source.length){
                      const character=source[at];
                      if(referenceDepth===0){
                          if(character===")"||wordAt("AND",at)||wordAt("OR",at))break;
                          if(wordAt("SEE",at))repeated=true;
                      }
                      if(character==="(")referenceDepth++;
                      else if(character===")")referenceDepth--;
                      at++;
                  }
                   const raw=source.slice(start,at),key=explanationKey(raw);
                   if(expect||!attachable||attached||repeated||referenceDepth!==0||!key){mark("SEE"+raw);complete=false;}
                   else{
                       opaque.push({start,end:at});
                      add("SEE","requirements-syntax");
                      if(roomId?.toLowerCase()===requirementsLookups.explanationRoom&&requirementsLookups.explanationCounts.get(key)===1){
                          const reference=trimRange(source,start,at,serverSpace);
                          attachments.push({operandStart,operandEnd,suffixStart:start-3,reference});
                          if(start<reference.start)add(source.slice(start,reference.start));
                          for(let from=reference.start;from<reference.end;){
                              const space=serverSpace(source[from]);
                              let to=from+1;
                              while(to<reference.end&&serverSpace(source[to])===space)to++;
                              add(source.slice(from,to),space?"":"requirements-explanation-reference");
                              from=to;
                          }
                          if(reference.end<at)add(source.slice(reference.end,at));
                      }
                      else{mark(raw,"requirements-unresolved");complete=false;}
                  }
                   expect=lastKnown=attachable=false;annotated=attached=saw=true;
                  continue;
              }
               const start=at;let bracketDepth=0;
               while(at<source.length){
                   const character=source[at],suffix=seeMode&&wordAt("SEE",at);
                   if(bracketDepth===0&&(character==="("||character===")"||wordAt("AND",at)||wordAt("OR",at)||suffix))break;
                   if(suffix)sawSee=true; // Invalid list-entry attachment; the atom rejects it.
                   if(character==="[")bracketDepth++;if(character==="]")bracketDepth--;at++;
               }
              const raw=source.slice(start,at);
              if(!raw){if(gap)add(gap);at++;continue;}
               if(!expect){if(gap)add(gap);mark(raw);attachable=complete=atomCanAnnotate=false;continue;}
               lastKnown=atom(source.slice(gapStart,at));
               attachable=seeMode&&lastKnown;
               operandStart=start;operandEnd=trimRange(source,start,at,expressionSpace).end;
              complete&&=attachable;annotated=attached=false;expect=false;saw=true;}
           if(end){if(lastOperator!==null)spans[lastOperator][1]="requirements-malformed";mark("", "requirements-malformed");return false;}if(expect&&saw){danger=true;if(lastOperator!==null)spans[lastOperator][1]="requirements-malformed";}return !expect;};
            try {
                if(!source.trim()){add(source);return {spans,attachments,danger:false};}
                expression();
                // A malformed annotation may stop recognition. Keep the unwalked
                // source visible without inventing further spans or eligibility.
                 if(seeMode&&at<source.length)add(source.slice(at));
                 // Candidate-mode paint is a partition of the original source.
                 // If a renderer cannot preserve it, show the source, not a
                 // broken overlay or attachment offsets for the broken paint.
                 if(trackOpaque&&spans.map(([text])=>text).join("")!==source)
                     return {spans:[[source,"requirements-malformed"]],attachments:[],opaque,danger:true,usedServerOperands,boundaryDifference,sawSee};
                 return {spans,attachments,opaque,danger,usedServerOperands,boundaryDifference,sawSee};
            } catch { throw new Error("Requirements highlighter failed."); }
      };
        const rawRequirements = (layer,value) => { const target=layer?.querySelector?.("[data-v2-requirements-highlight]");if(target){target.replaceChildren();target.textContent=value;}layer?.removeAttribute?.("data-v2-requirements-highlight-ready");layer?.classList?.remove("requirements-parser-danger");if(layer?.matches?.(".requirements-inline-layer"))layer.closest("td")?.classList.remove("requirements-parser-danger"); };
         // Successful presentation applicability only: no parse results or diagnostics
         // survive a paint. Weak keys and the compiled context belong to this root.
         const mountedPaint = new WeakMap();
         const rememberRequirementPaint = (target,layer,source,roomId,context,archived=false) => {
             mountedPaint.set(target,{source,roomId,context,layer,archived,html:target.innerHTML,
                 ready:layer.hasAttribute("data-v2-requirements-highlight-ready"),danger:layer.classList.contains("requirements-parser-danger"),
                 cell:layer.closest("td"),cellDanger:layer.closest("td")?.classList.contains("requirements-parser-danger")});
         };
         const requirementPaintApplies = (target,layer,source,roomId,archived=false) => {
             const paint=target&&mountedPaint.get(target);
             return paint&&paint.source===source&&paint.roomId===roomId&&paint.context===requirementsLookups&&paint.layer===layer&&paint.archived===archived
                 &&paint.html===target.innerHTML&&paint.ready===layer.hasAttribute("data-v2-requirements-highlight-ready")
                 &&paint.danger===layer.classList.contains("requirements-parser-danger")&&paint.cell===layer.closest("td")
                 &&paint.cellDanger===layer.closest("td")?.classList.contains("requirements-parser-danger");
         };
         const renderArchivedRequirements = element => {
             const target=element.matches("[data-v2-requirements-highlight]")?element:element.querySelector("[data-v2-requirements-highlight]");
             if(!target)return;
             mountedPaint.delete(target);
             const source=target.textContent||"",savedContext=requirementsContext,savedLookups=requirementsLookups;
             try{
                 requirementsContext={...savedContext,rooms:[],checks:[]};
                  const withoutChecks = view => ({...view,roomsByReference:new Map(),checksByName:new Map(),checksByRoom:new Map()});
                  // Archived paint keeps its legacy cleared dependency lookups;
                  // the retained postfix view still assesses actual candidates.
                  requirementsLookups={...withoutChecks(savedLookups),server:savedLookups.server&&withoutChecks(savedLookups.server)};
                  const roomId=target.dataset.v2RequirementsRoom??null;
                    target.replaceChildren();const result=parseRequirementsV2(source,roomId,savedLookups);
                  for(const [text,cls] of result.spans)setText(target,text,cls);
                  rememberRequirementPaint(target,target,source,roomId,savedLookups,true);
             }catch{
                 target.replaceChildren();target.textContent=source;target.removeAttribute("data-v2-requirements-highlight-ready");target.classList.remove("requirements-parser-danger");target.closest("td")?.classList.remove("requirements-parser-danger");
             }finally{requirementsContext=savedContext;requirementsLookups=savedLookups;}
         };
         const renderRequirements = (layer, value, roomId) => {
             const target=layer?.querySelector?.("[data-v2-requirements-highlight]");if(!target)return;
             mountedPaint.delete(target);
             try{
                 target.replaceChildren();const result=parseRequirementsV2(value,roomId);
                 for(const [text,cls] of result.spans)setText(target,text,cls);
                 layer.setAttribute("data-v2-requirements-highlight-ready","");layer.classList.toggle("requirements-parser-danger",result.danger);
                 if(layer.matches(".requirements-inline-layer"))layer.closest("td")?.classList.toggle("requirements-parser-danger",result.danger);
                 rememberRequirementPaint(target,layer,value,roomId,requirementsLookups);
             }catch{rawRequirements(layer,value);}
         };
         const reconcileMountedRequirements = () => {
             if(disposed)return;
             if(activeRequirement){
                 const value=activeRequirement.value;
                 refreshRequirementAccess(activeRequirement);
                 if(value!==activeRequirement.value)renderExpandedRequirement(activeRequirement);
             }
             root.querySelectorAll("textarea[data-v2-requirements-editor]").forEach(editor=>{
                 const layer=editor.closest(".requirements-editor-layer"),target=layer?.querySelector("[data-v2-requirements-highlight]");
                 const paint=mountedPaint.get(editor);
                 if(!paint||paint.target!==target||paint.layer!==layer||!requirementPaintApplies(target,layer,editor.value,editor.dataset.v2RequirementsRoom))renderInlineRequirement(editor);
             });
             root.querySelectorAll(".requirements-preview").forEach(element=>{
                 const target=element.matches("[data-v2-requirements-highlight]")?element:element.querySelector("[data-v2-requirements-highlight]");
                  if(target&&!requirementPaintApplies(target,target,target.textContent||"",target.dataset.v2RequirementsRoom??null,true))renderArchivedRequirements(element);
             });
             root.querySelectorAll("textarea[data-v2-friendly-name-space]").forEach(field=>{
                 const paint=mountedPaint.get(field);
                 if(!paint||paint.source!==field.value||paint.context!==requirementsLookups||paint.space!==field.dataset.v2FriendlyNameSpace
                     ||paint.role!==field.getAttribute("data-v2-friendly-name-role"))renderFriendlyName(field);
             });
         };
        const growInlineRequirement = editor => { if(!requirementEditor(editor))return;editor.style.height="0px";editor.style.height=`${editor.scrollHeight}px`; };
         const paintInlineRequirement = editor => {
             mountedPaint.delete(editor);
             const layer=editor.closest(".requirements-editor-layer");
             renderRequirements(layer,editor.value,editor.dataset.v2RequirementsRoom);
             const target=layer?.querySelector("[data-v2-requirements-highlight]");
             if(target&&mountedPaint.has(target))mountedPaint.set(editor,{target,layer});
         };
         const renderInlineRequirement = editor => {
             if(!requirementEditor(editor))return;
             paintInlineRequirement(editor);
             growInlineRequirement(editor);
         };
         let firstContextAttempt = initialRequirementsContext == null;
         const canGroupInitialSizing = editors => {
             if(!roomProjectionEnabled || disposed || roomCompositionRetired || roomInteraction || activeRequirement
                 || roomComposing.size || !root.isConnected || root.contains(document.activeElement)
                 || window.scrollX || window.scrollY || root.dataset.v2DialogOpen === "true")return false;
             // A scrolled table or textarea can be affected even when the document is at zero.
             const visited=new Set();
             for(const editor of editors){
                 if(!editor.readOnly || editor.style.height || mountedPaint.has(editor) || editor.value!==editor.defaultValue)return false;
                 for(let node=editor;node&&!visited.has(node);node=node.parentElement){
                     if(node.scrollTop || node.scrollLeft)return false;
                     visited.add(node);
                 }
             }
             return true;
         };
         const alignExpandedRequirement = state => { const editor=state?.proxy,layer=state?.layer,highlight=layer?.querySelector("[data-v2-requirements-highlight]");if(!expandedRequirementEditor(editor)||!layer||!highlight)return;const scroll=roomProjectionEnabled?{top:editor.scrollTop,left:editor.scrollLeft}:null;editor.style.height="0px";const style=getComputedStyle(editor),lineHeight=Number.parseFloat(style.lineHeight)||14,padding=(Number.parseFloat(style.paddingTop)||0)+(Number.parseFloat(style.paddingBottom)||0),minimum=Math.ceil(lineHeight*3+padding),maximum=Math.max(minimum,window.innerHeight-32),desired=Math.max(minimum,editor.scrollHeight);layer.style.height=`${Math.min(desired,maximum)}px`;editor.style.height="100%";editor.style.overflowY=desired>maximum?"auto":"hidden";if(scroll){editor.scrollTop=scroll.top;editor.scrollLeft=scroll.left;}highlight.style.transform=`translate(${-editor.scrollLeft}px, ${-editor.scrollTop}px)`; };
        const refreshRequirementAccess = state => {
            if(!state)return null;
            const candidate=root.querySelector(`#${CSS.escape(state.id)}`);
            const inline=requirementEditor(candidate)&&candidate.dataset.v2RequirementsRoom===state.roomId?candidate:null;
            const editable=!disposed&&activeRequirement===state&&inline&&!inline.disabled&&!inline.readOnly;
            if(expandedRequirementEditor(state.proxy)){
                state.proxy.readOnly=!editable;
                state.proxy.disabled=!inline||inline.disabled;
                // A stale proxy is never authority over a newly readonly canonical.
                if(!editable&&inline){state.value=inline.value;if(state.proxy.value!==state.value)state.proxy.value=state.value;}
            }
            if(inline)state.inline=inline;
            return inline;
        };
        const renderExpandedRequirement = state => { if(!state)return;refreshRequirementAccess(state);renderRequirements(state.layer,state.value,state.roomId);alignExpandedRequirement(state); };
        const synchronizeRequirement = (state,renderProxy=true) => {
            const proxy=state?.proxy;if(!expandedRequirementEditor(proxy))return false;
            const inline=refreshRequirementAccess(state);
            if(!inline||disposed||activeRequirement!==state||inline.disabled||inline.readOnly){if(renderProxy)renderExpandedRequirement(state);return false;}
            state.value=proxy.value;
            if(renderProxy)renderExpandedRequirement(state);
            inline.value=state.value;renderInlineRequirement(inline);
            return true;
        };
         const saveExpandedRequirement = state => {
             // V3 reuses the canonical inline row's existing typed blur boundary.
             // The proxy never receives row identity or its own save/draft owner.
              if(!roomProjectionEnabled||disposed||closingRequirement||!state||activeRequirement!==state||!state.proxy?.isConnected)return;
             if(state.composing){state.focusLossPending=true;return;}
             state.focusLossPending=false;
             const inline=root.querySelector(`#${CSS.escape(state.id)}`),kind=kindOf(inline),c=kind&&config(kind),owner=kind&&owners[kind];
             if(!requirementEditor(inline)||inline.disabled||inline.readOnly||!c||!inline.dataset[c.client]||!owner?.invokeMethodAsync)return;
             // No proxy rendering, replacement, focus or selection/scroll writes at
             // this boundary. registerRoom freezes the complete current native frame.
             if(!synchronizeRequirement(state,false))return;
             dispatchBoundary(kind,owner,[c.blur,inline.dataset[c.client],inline.dataset[c.field],null,inline.value]).catch(()=>{});
             // Overlapping focusout/blur/hidden notifications use AcceptRow's existing
             // projected-row diff/no-op, not a second queue or a browser success flag.
         };
        const createExpandedRequirement = state => { const host=root.querySelector("[data-v2-requirements-expanded-host]");if(!host)return false;const backdrop=document.createElement("div"),layer=document.createElement("div"),highlight=document.createElement("div"),proxy=document.createElement("textarea");backdrop.className="requirements-expanded-backdrop";backdrop.dataset.v2RequirementsExpandedBackdrop="";layer.className="requirements-editor-layer requirements-expanded-layer";layer.setAttribute("role","dialog");layer.setAttribute("aria-modal","true");layer.setAttribute("aria-label",`${state.label} expanded editor`);highlight.dataset.v2RequirementsHighlight="";highlight.setAttribute("aria-hidden","true");proxy.id=`${state.id}-expanded-proxy`;proxy.className="requirements-expanded-editor";proxy.dataset.v2RequirementsExpandedEditor="";proxy.setAttribute("aria-label",`${state.label} expanded editor`);proxy.value=state.value;layer.append(highlight,proxy);backdrop.append(layer);host.replaceChildren(backdrop);const consume=event=>{event.preventDefault();event.stopImmediatePropagation();};let armedPointer=null,readyPointer=null;const clearArm=()=>{window.removeEventListener("pointerdown",interveningPointerDown,true);window.removeEventListener("pointerup",armedPointerUp,true);window.removeEventListener("pointercancel",armedPointerCancel,true);armedPointer=null;};const clearReady=()=>{window.removeEventListener("pointerdown",readyPointerDown,true);window.removeEventListener("pointercancel",readyPointerCancel,true);window.removeEventListener("click",readyClick,true);readyPointer=null;};const clearGesture=()=>{clearArm();clearReady();};const interveningPointerDown=()=>clearArm();const armedPointerCancel=()=>{clearArm();clearReady();};const armedPointerUp=event=>{const pointerId=armedPointer,matching=event.pointerId===pointerId,dismiss=matching&&event.isPrimary===true&&event.button===0&&event.target===backdrop;clearArm();clearReady();if(!dismiss)return;consume(event);readyPointer=pointerId;window.addEventListener("pointerdown",readyPointerDown,true);window.addEventListener("pointercancel",readyPointerCancel,true);window.addEventListener("click",readyClick,true);};const readyPointerDown=()=>clearReady();const readyPointerCancel=()=>clearReady();const readyClick=event=>{const dismiss=event.target===backdrop;clearReady();if(!dismiss)return;consume(event);closeRequirements(true);};backdrop.addEventListener("pointerdown",event=>{if(event.target!==backdrop)return;consume(event);clearGesture();if(event.isPrimary!==true||event.button!==0)return;armedPointer=event.pointerId;window.addEventListener("pointerdown",interveningPointerDown,true);window.addEventListener("pointerup",armedPointerUp,true);window.addEventListener("pointercancel",armedPointerCancel,true);});backdrop.addEventListener("click",event=>{if(event.target===backdrop)consume(event);});layer.addEventListener("pointerdown",event=>event.stopPropagation());layer.addEventListener("pointerup",event=>event.stopPropagation());layer.addEventListener("click",event=>event.stopPropagation());state.backdrop=backdrop;state.layer=layer;state.proxy=proxy;state.clearBackdropGesture=clearGesture;renderExpandedRequirement(state);return true; };
         const closeRequirements = (restoreFocus=false) => { if(!activeRequirement||closingRequirement)return;closingRequirement=true;pointerRequirementCaret=null;const state=activeRequirement,proxy=state.proxy;if(expandedRequirementEditor(proxy)){synchronizeRequirement(state,false);state.start=proxy.selectionStart??state.start;state.end=proxy.selectionEnd??state.end;state.direction=proxy.selectionDirection||state.direction;}const inline=refreshRequirementAccess(state);state.clearBackdropGesture?.();state.backdrop?.remove();activeRequirement=null;if(restoreFocus&&requirementEditor(inline)&&inline.isConnected){inline.focus({preventScroll:true});try{inline.setSelectionRange(Math.min(state.start,state.value.length),Math.min(state.end,state.value.length),state.direction);}catch{}}closingRequirement=false;reconcileAttention(); };
         const reconcileRequirement = () => { pointerRequirementCaret=null;if(!activeRequirement)return;const state=activeRequirement,hadProxy=expandedRequirementEditor(state.proxy)&&state.proxy.isConnected;const inline=refreshRequirementAccess(state);if(!inline){closeRequirements(false);return;}if(hadProxy)synchronizeRequirement(state,false);else if(!disposed&&!inline.disabled&&!inline.readOnly){if(inline.value!==state.value)inline.value=state.value;}else state.value=inline.value;renderInlineRequirement(inline);if(!hadProxy){state.clearBackdropGesture?.();if(!createExpandedRequirement(state)){closeRequirements(false);return;}}if(state.proxy.value!==state.value)state.proxy.value=state.value;renderExpandedRequirement(state);if(!hadProxy){if(!roomProjectionEnabled||(document.hasFocus()&&document.visibilityState!=="hidden"))state.proxy.focus({preventScroll:true});try{state.proxy.setSelectionRange(Math.min(state.start,state.value.length),Math.min(state.end,state.value.length),state.direction);}catch{}} };
        const sourceOffset = (container,node,offset) => { if(!(node instanceof Node)||!container.contains(node))return null;try{const range=document.createRange();range.selectNodeContents(container);range.setEnd(node,Math.max(0,Math.min(Number(offset)||0,node.nodeType===Node.TEXT_NODE?(node.nodeValue||"").length:node.childNodes.length)));return range.toString().length;}catch{return null;} };
        const nearestSourceOffset = (container,x,y) => { const walker=document.createTreeWalker(container,NodeFilter.SHOW_TEXT),nodes=[];let node,base=0,best={offset:0,distance:Infinity};while(node=walker.nextNode()){const text=node.nodeValue||"";nodes.push({node,text,base});base+=text.length;}const consider=(offset,rect,horizontal)=>{if(!rect||(!rect.width&&!rect.height))return;const px=horizontal,top=rect.top,bottom=rect.bottom||rect.top,dx=Math.abs(x-px),dy=y<top?top-y:y>bottom?y-bottom:0,distance=dx*dx+dy*dy;if(distance<best.distance)best={offset,distance};};for(const item of nodes){const boundaries=[0];for(let at=0;at<item.text.length;){at+=String.fromCodePoint(item.text.codePointAt(at)).length;boundaries.push(at);}for(const local of boundaries){try{const range=document.createRange();range.setStart(item.node,local);range.collapse(true);const rect=range.getBoundingClientRect();consider(item.base+local,rect,rect.left);}catch{}}for(let index=0;index<boundaries.length-1;index++){const start=boundaries[index],end=boundaries[index+1];try{const range=document.createRange();range.setStart(item.node,start);range.setEnd(item.node,end);const rects=[...range.getClientRects()];for(const rect of rects){consider(item.base+start,rect,rect.left);consider(item.base+end,rect,rect.right);}}catch{}}}return Math.max(0,Math.min(best.offset,base)); };
        const normalizeSourceOffset = (text,offset) => { const value=Math.max(0,Math.min(offset,text.length));return value>0&&value<text.length&&text.charCodeAt(value)>=0xDC00&&text.charCodeAt(value)<=0xDFFF&&text.charCodeAt(value-1)>=0xD800&&text.charCodeAt(value-1)<=0xDBFF?value-1:value; };
        const pointerSourceOffset = (editor,event) => { const container=editor.closest(".requirements-editor-layer")?.querySelector("[data-v2-requirements-highlight]");if(!container)return normalizeSourceOffset(editor.value,editor.selectionStart??0);const previousEditorPointerEvents=editor.style.pointerEvents,previousHighlightPointerEvents=container.style.pointerEvents;editor.style.pointerEvents="none";container.style.pointerEvents="auto";let offset=null;try{const at=(node,index)=>sourceOffset(container,node,index);if(typeof document.caretPositionFromPoint==="function"){const position=document.caretPositionFromPoint(event.clientX,event.clientY);offset=position&&at(position.offsetNode,position.offset);}if(offset===null&&typeof document.caretRangeFromPoint==="function"){const range=document.caretRangeFromPoint(event.clientX,event.clientY);offset=range&&at(range.startContainer,range.startOffset);}}finally{editor.style.pointerEvents=previousEditorPointerEvents;container.style.pointerEvents=previousHighlightPointerEvents;}return normalizeSourceOffset(editor.value,offset===null?nearestSourceOffset(container,event.clientX,event.clientY):offset); };
        const openRequirements = (inline,caret=null) => { pointerRequirementCaret=null;if(!requirementEditor(inline)||activeRequirement?.id===inline.id)return;if(activeRequirement)closeRequirements(false);const nativeStart=inline.selectionStart??0,nativeEnd=inline.selectionEnd??nativeStart,start=caret===null?nativeStart:Math.max(0,Math.min(caret,inline.value.length)),end=caret===null?nativeEnd:start;const state={id:inline.id,inline,label:inline.getAttribute("aria-label")||"Requirements",roomId:inline.dataset.v2RequirementsRoom,value:inline.value,start,end,direction:caret===null?(inline.selectionDirection||"none"):"none",backdrop:null,layer:null,proxy:null,clearBackdropGesture:null};activeRequirement=state;if(!createExpandedRequirement(state)){activeRequirement=null;return;}suppressedRequirementBlur=inline;state.proxy.focus({preventScroll:true});try{state.proxy.setSelectionRange(state.start,state.end,state.direction);}catch{}if(suppressedRequirementBlur===inline)suppressedRequirementBlur=null; };
      const attribute = name => name.replace(/[A-Z]/g, m => `-${m.toLowerCase()}`);
      // RH1 keeps two independent DOM associations, not scene selection or row drafts.
      // Fresh reconciliation reads actual hover/focus and C# facts; a removed row
      // never leaves its former marker identity as a sticky attention target.
      const attentionSelector = "tr[data-v2-row-annotation-kind]:is([data-v2-row-annotation-id],[data-v2-row-source-subroom-id],[data-v2-row-destination-subroom-id])";
      let hoveredAttentionRow = null, focusedAttentionRow = null;
      let attentionSurface = null;
      const suppressedAttentionParts = new Set();
      const tintedEndpointBodies = new Set();
      const attentionRow = node => {
          const row = node instanceof Element ? node.closest(attentionSelector) : null;
          if (!row || !root.contains(row)) return null;
          return Object.keys(configs).some(kind => {
              const c = config(kind);
              return row.hasAttribute(`data-${attribute(c.row)}`) && row.closest(`table[data-${attribute(c.table)}='active']`);
          }) ? row : null;
      };
      const attentionFocusRow = node => {
          if (activeRequirement?.proxy === node && expandedRequirementEditor(node))
              return attentionRow(root.querySelector(`#${CSS.escape(activeRequirement.id)}`));
          return node instanceof Element && node.matches("input,textarea,select,button") ? attentionRow(node) : null;
      };
      const paintAttention = () => {
          // Restore only browser-owned visible presentation. Opacity does not
          // change SVG visiblePainted hit testing; original geometry/strokes,
          // handles, metadata and DOM order stay with the scene owner/Blazor.
          clearAttentionSurface();
          const svg = root.querySelector(".room-context-scene-pane [data-scene-layout-canvas]"),
              layer = svg?.querySelector("[data-scene-annotations]"),
              surface = layer?.querySelector("[data-v2-row-annotation-foreground]");
          if (disposed || !svg?.__v2SceneViewport?.isLive() || !surface || layer.style.display === "none") return;
          attentionSurface = surface;
           const current = new Map(), endpointRoles = new Map();
          // Insertion order is visual only: hover first, focus last. A shared
          // canonical target is projected once at focus strength.
          for (const [row, strength] of [[hoveredAttentionRow, "hover"], [focusedAttentionRow, "focus"]]) {
              if (!attentionRow(row)) continue;
              const kind = row.dataset.v2RowAnnotationKind, id = row.dataset.v2RowAnnotationId;
               const item = id ? layer.querySelector(`[data-scene-selection-kind='${CSS.escape(kind)}'][data-scene-id='${CSS.escape(id)}']`) : null;
               if (item && svg.__v2SceneViewport.isKindVisible(kind)) { current.delete(item); current.set(item, strength); }
               // Directed facts belong to this row, not its canonical marker.
               // Each visible frame qualifies independently, even without a marker.
               if (kind === "connection" && svg.__v2SceneViewport.isKindVisible("subroom")) {
                   for (const [endpointId, role] of [[row.dataset.v2RowSourceSubroomId, "source"], [row.dataset.v2RowDestinationSubroomId, "destination"]]) {
                       if (!endpointId) continue;
                       const frame = layer.querySelector(`[data-scene-layout-frame][data-scene-id='${CSS.escape(endpointId)}']`),
                           body = frame?.querySelector(".scene-layout-subroom-body");
                       if (body && (role === "destination" || !endpointRoles.has(body))) endpointRoles.set(body, role);
                   }
               }
           }
           for (const [body, role] of endpointRoles) {
               body.classList.add(`row-connection-${role}`);
               tintedEndpointBodies.add(body);
           }
          for (const [item, strength] of current) {
              const frame = item.dataset.sceneSelectionKind === "subroom",
                  body = frame ? item.querySelector(".scene-layout-subroom-body") : item.querySelector(":scope > rect, :scope > circle"),
                  label = item.querySelector(":scope > text");
              if (!body) continue;
              const projection = document.createElementNS("http://www.w3.org/2000/svg", "g");
              // Closed presentation classes/attributes only. Never clone a scene
              // group: that would also copy command identity and resize targets.
              projection.classList.add(frame ? "scene-layout-subroom" : `scene-layout-${item.dataset.sceneSelectionKind}`, `row-annotation-${strength}`);
              if (item.classList.contains("scene-layout-enemy")) projection.classList.add("scene-layout-enemy");
              if (!frame && item.dataset.sceneMarkerTone) projection.dataset.sceneMarkerTone = item.dataset.sceneMarkerTone;
              if (item.classList.contains("selected")) projection.classList.add("row-annotation-selected");
              const transform = item.getAttribute("transform");
              if (transform !== null) projection.setAttribute("transform", transform);
              projection.style.transform = item.style.transform;
              const edge = projectAttentionPart(body), visible = projectAttentionPart(body);
              edge.classList.add("row-annotation-dark-edge");
               visible.classList.add("row-annotation-border");
               const endpointRole = endpointRoles.get(body);
               if (endpointRole) visible.classList.add(`row-connection-${endpointRole}`);
              projection.append(edge, visible);
              if (label) projection.append(projectAttentionPart(label));
              surface.append(projection);
              for (const part of label ? [body, label] : [body]) {
                  part.classList.add("row-annotation-source-suppressed");
                  suppressedAttentionParts.add(part);
              }
          }
      };
      const projectAttentionPart = source => {
          const part = document.createElementNS("http://www.w3.org/2000/svg", source.localName);
          for (const name of ["x", "y", "width", "height", "rx", "ry", "cx", "cy", "r", "text-anchor", "dominant-baseline", "transform"])
              if (source.hasAttribute(name)) part.setAttribute(name, source.getAttribute(name));
          if (source.classList.contains("scene-layout-subroom-body")) part.classList.add("scene-layout-subroom-body");
          if (source.localName === "text") part.textContent = source.textContent;
          return part;
      };
      const clearAttentionSurface = () => {
           for (const body of tintedEndpointBodies) body.classList.remove("row-connection-source", "row-connection-destination");
           tintedEndpointBodies.clear();
           for (const part of suppressedAttentionParts) part.classList.remove("row-annotation-source-suppressed");
          suppressedAttentionParts.clear();
          attentionSurface?.replaceChildren();
          attentionSurface = null;
      };
      const reconcileAttention = () => {
          hoveredAttentionRow = disposed ? null : attentionRow(root.querySelector(`${attentionSelector}:hover`));
          focusedAttentionRow = disposed ? null : attentionFocusRow(document.activeElement);
          paintAttention();
      };
      const attentionPointer = event => {
          if (disposed) return;
          const next = attentionRow(event.type === "pointerout" ? event.relatedTarget : event.target);
          if (next === hoveredAttentionRow) return;
          hoveredAttentionRow = next;
          paintAttention();
      };
       const attentionFocus = event => {
           if (disposed) return;
           if (event.type === "focusin" && roomProjectionEnabled) roomInteraction++;
          const next = attentionFocusRow(event.type === "focusout" ? event.relatedTarget : event.target);
          if (next === focusedAttentionRow) return;
          focusedAttentionRow = next;
          paintAttention();
      };
      const kindOf = x => Object.keys(configs).find(kind => x?.dataset?.[configs[kind].field]) ?? null;
      // R3 opts into native generation evidence on this SAME root owner. V2 does
      // not enable it; no second listener, save queue or native event dispatcher.
       let roomProjectionEnabled = false;
       let roomHeaderOwner = null;
        let roomInteraction = 0;
        const roomComposing = new Set();
        const subroomCompositions = new WeakMap();
        let roomCompositionRetired = false;
        let roomCompositionContinuation = 0;
        const composingRoomField = field => !roomCompositionRetired && (roomComposing.has(field)
            || activeRequirement?.inline === field && roomComposing.has(activeRequirement.proxy));
        const retireRoomComposition = () => { roomCompositionRetired=true;roomCompositionContinuation++;roomComposing.clear(); };
        const roomNative = new Map();
        const retiredRoomNative = new Set();
       const roomNativeElements = new WeakSet();
      const nativeIdentity = field => {
          const kind = kindOf(field), c = kind && config(kind);
          if (c && field.dataset[c.client]) return { kind, client: field.dataset[c.client], field: field.dataset[c.field] };
          return field?.dataset?.v2HeaderField ? { kind: "header", client: "", field: field.dataset.v2HeaderField } : null;
      };
       const nativeKey = identity => JSON.stringify([identity.kind, identity.client, identity.field]);
       const subroomReferenceField = identity => identity.kind === "subroom" && identity.field === "reference";
       const roomSubroomReference = field => {
           const identity = nativeIdentity(field);
           return identity !== null && subroomReferenceField(identity);
       };
       const settleSubroomComposition = (field, composition) => {
           if (subroomCompositions.get(field) !== composition) return;
           roomComposing.delete(field);
           observeRoomNative(field);
       };
      const roomAliasField = field => field instanceof HTMLInputElement && field.hasAttribute("data-v3-room-alias-initial");
       const projectRoomTextInput = value => value.replace(/[\r\n]/g, "");
      const nativeValue = field => activeRequirement?.inline === field && activeRequirement.proxy && !field.disabled && !field.readOnly
          ? activeRequirement.proxy.value : field instanceof HTMLInputElement && field.type === "checkbox" ? String(field.checked) : field.value;
       const nativeInitialValue = field => field instanceof HTMLInputElement && field.type === "checkbox" ? String(field.defaultChecked)
           : field instanceof HTMLSelectElement ? ([...field.options].find(option => option.defaultSelected)?.value ?? field.options[0]?.value ?? "")
           : field instanceof HTMLInputElement && field.dataset.v3RoomTextInitial !== undefined
               ? projectRoomTextInput(field.dataset.v3RoomTextInitial) : field.defaultValue;
       const writeRoomNativeValue = (field,value) => {
           if(field instanceof HTMLInputElement&&field.type==="checkbox"){field.checked=value==="true";return;}
           const identity=nativeIdentity(field);
           if(field instanceof HTMLSelectElement&&identity?.kind==="check"&&identity.field==="type"&&![...field.options].some(option=>option.value===value)){
               // Unknown authored types remain visible/diagnostic, never silently
               // become the empty selection when a merged result adds a raw value.
               const option=document.createElement("option");option.value=value;option.textContent=`Unrecognized: ${value}`;option.disabled=true;option.dataset.v3RoomUnknown="true";field.append(option);
           }
           field.value=value;
       };
        const observeRoomNative = (field, nativeEvent = false, settledInput = false) => {
          if (!roomProjectionEnabled || !control(field) || !root.contains(field)) return null;
          const identity = nativeIdentity(field);
          if (!identity) return null;
            const key = nativeKey(identity), prior = roomNative.get(key);
            // Installation can retire a field before Razor removes its old DOM.
            if (retiredRoomNative.has(key)) return null;
           const subroomReference = subroomReferenceField(identity);
           const alias = roomAliasField(field), composing = composingRoomField(field);
           const initial = alias ? field.dataset.v3RoomAliasInitial : nativeInitialValue(field);
           // A section transfer/visibility change may recreate a DOM control while
           // retaining its permanent field identity. Its old Razor initial frame is
           // not user input. Restore the installed native value before observing it;
           // a value already edited away from that frame wins instead.
           if (!roomNativeElements.has(field)) {
               roomNativeElements.add(field);
                 if (prior && !nativeEvent && !composing && nativeValue(field) === (alias ? projectRoomTextInput(initial) : initial)) {
                    writeRoomNativeValue(field,prior.subroomMirrorPreview ?? prior.value);
               }
           }
            let value = nativeValue(field);
            let preview = subroomReference ? prior?.subroomMirrorPreview : null;
            const referenceInput = subroomReference && settledInput;
            const closed = subroomReference && prior?.subroomMirrorClosed === true;
            const composition = subroomReference && !roomCompositionRetired ? subroomCompositions.get(field) : null;
            const compositionUnchanged = composition && !composing && value === composition.display;
            let editedOverPreview = false;
            if (subroomReference && composing) {
                // No provisional input can replace the authored generation or its
                // preview, even when a different cell captures the whole row.
                value = prior?.value ?? initial;
            } else if (compositionUnchanged) {
                value = composition.replacement ?? prior?.value ?? initial;
                if (closed || preview == null) {
                    if (nativeValue(field) !== value) writeRoomNativeValue(field, value);
                    preview = null;
                }
            } else if (preview != null) {
                if (referenceInput || value !== preview) {
                    preview = null;
                    editedOverPreview = true;
                } else {
                    value = prior.value;
                    if (closed) {
                        writeRoomNativeValue(field, value);
                        preview = null;
                    }
                }
            }
            if (composition && !composing) subroomCompositions.delete(field);
           if (alias) {
               // Keep the exact installed/initial Alias in the native frame until
               // an edit, even though the text input strips CR/LF from its value.
               // During IME retain the last settled value and generation, not the
               // provisional string (including on a boundary from another field).
               const baseline = prior?.value ?? initial;
               if (composing || !settledInput && value === projectRoomTextInput(baseline)) value = baseline;
           }
           if(field instanceof HTMLSelectElement)for(const option of field.querySelectorAll("option[data-v3-room-unknown]"))if(option.value!==value)option.remove();
            const state = { ...identity, value, generation: prior ? prior.generation + (!compositionUnchanged && (prior.value !== value || editedOverPreview) ? 1 : 0) : (initial === value ? 0 : 1), composing };
            if (subroomReference) Object.assign(state, { subroomMirrorPreview: preview ?? null, subroomMirrorClosed: closed });
          roomNative.set(key, state);
          return state;
      };
      const roomNativeFields = () => [...root.querySelectorAll("input,textarea,select")].filter(field => nativeIdentity(field));
      const snapshotRoomNative = () => {
          if (disposed || !roomProjectionEnabled) throw new Error("The room native owner is unavailable.");
            const composingKeys = new Set();
            for (const field of roomNativeFields()) {
                const state=observeRoomNative(field);
                if(state?.composing)composingKeys.add(nativeKey(state));
            }
            // Absent controls retain values, not an ended/removed DOM owner's IME.
            for(const [key,state] of roomNative)if(state.composing&&!composingKeys.has(key))roomNative.set(key,{...state,composing:false});
           // Absent controls retain field identity and genuine later generations.
           // Include them in preflight and the next atomic authoritative install.
           return [...roomNative.values()];
      };
        const installRoomNative = (patches, requireCompositionIdle, subroomAuthoritative = false) => {
           if (disposed || !roomProjectionEnabled || !Array.isArray(patches) || typeof requireCompositionIdle !== "boolean") throw new Error("The room native installation is unavailable.");
          const desired = new Map();
          for (const patch of patches) {
              if (!patch || typeof patch.kind !== "string" || typeof patch.client !== "string" || typeof patch.field !== "string"
                   || typeof patch.value !== "string" || !Number.isSafeInteger(patch.generation) || patch.generation < 0 || typeof patch.composing !== "boolean")
                  throw new Error("Unusable room native installation.");
              const key = nativeKey(patch);
              if (desired.has(key)) throw new Error("Duplicate room native field installation.");
              desired.set(key, patch);
          }
            // External replacement is all-or-nothing when IME started after preflight.
            // Result incorporation may proceed, but preserves each composing owner.
            const actual=snapshotRoomNative();
            if(requireCompositionIdle&&actual.some(field=>field.composing))return actual;
            // Validate first, then compare native generations at the actual write,
          // not when the HTTP response arrived. Later native typing always wins.
           for (const field of roomNativeFields()) {
               const current = observeRoomNative(field);
               if (!current) continue;
               const patch = desired.get(nativeKey(current));
                if (!patch || current.generation !== patch.generation) continue;
               const subroomReference = subroomReferenceField(current);
               if (current.composing) {
                   const composition = subroomReference ? subroomCompositions.get(field) : null;
                   if (composition && subroomAuthoritative) composition.replacement = patch.value;
                   continue;
               }
               const display = subroomReference && !patch.subroomMirrorClosed
                   ? current.subroomMirrorPreview ?? patch.value : patch.value;
               if (subroomReference ? nativeValue(field) === display : current.value === patch.value) continue;
              const focused = activeRequirement?.inline === field && activeRequirement.proxy ? activeRequirement.proxy : field;
              const selection = document.activeElement === focused && (focused instanceof HTMLInputElement || focused instanceof HTMLTextAreaElement)
                  ? { start: focused.selectionStart, end: focused.selectionEnd, direction: focused.selectionDirection } : null;
                writeRoomNativeValue(field,display);
               roomNative.set(nativeKey(current), { ...current, value: patch.value });
              if (activeRequirement?.inline === field) {
                  activeRequirement.value = patch.value;
                  if (activeRequirement.proxy) activeRequirement.proxy.value = patch.value;
                  renderExpandedRequirement(activeRequirement);
              }
              if (requirementEditor(field)) renderInlineRequirement(field);
              if (friendlyNameEditor(field)) renderFriendlyName(field);
              // Retain the CURRENT caret when an untouched field takes merged
              // values. Never focus a field or replay response-time selection.
              if (selection?.start !== null && selection?.start !== undefined && selection.end !== null) {
                  try { focused.setSelectionRange(Math.min(selection.start, patch.value.length), Math.min(selection.end, patch.value.length), selection.direction ?? "none"); } catch { }
              }
           }
           // Seed never-mounted fields and update previously mounted absent ones
           // in this installation, before returning the final native snapshot.
           // A later native edit remains newer than its supplied patch generation.
           for (const [key, patch] of desired) {
               retiredRoomNative.delete(key);
               const current = roomNative.get(key);
                 if (subroomReferenceField(patch)) {
                     if (current && current.generation !== patch.generation) continue;
                     // Close the hook before Razor removes it. Install the new
                     // baseline under IME only if the composition settles unchanged.
                     const composing = current?.composing === true;
                     const preview = !patch.subroomMirrorClosed || composing ? current?.subroomMirrorPreview : null;
                     roomNative.set(key, { ...patch, value: composing ? current.value : patch.value, composing, subroomMirrorPreview: preview ?? null });
                 } else if (!current || !current.composing && current.generation === patch.generation) roomNative.set(key, { ...patch, composing: false });
           }
            for (const [key,current] of roomNative) if (!desired.has(key) && !current.composing) { roomNative.delete(key); retiredRoomNative.add(key); }
           return snapshotRoomNative();
      };
     const data = (x,k,n) => x.dataset[`${config(k).directionPrefix}${n}`];
     const clear = kind => { for(const [item, saved] of feedback){if(kind && saved.kind!==kind)continue;item.classList.remove(saved.before,saved.tail);feedback.delete(item);} };
        const owned = event => !disposed && event.target instanceof Node && root.contains(event.target);
       const noteRoomInteraction = event => {if(roomProjectionEnabled&&owned(event))roomInteraction++;};
      const followNative = () => {
          const focused = document.activeElement;
          const field = activeRequirement?.proxy === focused ? activeRequirement.inline : focused;
          if (!control(field) || !root.contains(field) || field.disabled || field.readOnly) return { field: null, native: null };
          const kind = kindOf(field), c = kind && config(kind);
          const value = activeRequirement?.proxy === focused ? focused.value : field instanceof HTMLInputElement && field.type === "checkbox" ? String(field.checked) : field.value;
          if (c) return { field, native: { kind, client: field.dataset[c.client], field: field.dataset[c.field], value } };
          if (field.dataset.v2HeaderField) return { field, native: { kind: "header", client: "", field: field.dataset.v2HeaderField, value } };
          return { field, native: { kind: "unowned", client: "", field: "", value } };
      };
      const followBoundary = async (token, callback, page) => {
          const ap = window.archipelagoConnection;
          const current = () => !disposed && ap?.followCurrent(token, root) && !ap.followBlocked();
          if (!current() || drag) return false;
          const captured = followNative();
          if (!await callback.invokeMethodAsync("PreflightArchipelagoBoundary", token, captured.native, page)) return false;
          if (!current() || drag) return false;
          const final = followNative();
          // A user changed editor/final value during preflight. Consume, not queue.
          if (final.field !== captured.field || JSON.stringify(final.native) !== JSON.stringify(captured.native)) return false;
          if (captured.field) {
              if (activeRequirement) closeRequirements(true);
              // Normal blur delivers the exact native value to the established
              // editor handler. Its save is independent of AP cancellation.
              // Expanded Requirements first returns its proxy text to the inline
              // field via normal dismissal; that field then receives normal blur.
              captured.field.blur();
          }
          if (!current()) return false;
          return true; // No AP save invocation, completion observation or wait.
      };
     // Consume only C#-supplied proposal reconciliation facts. This is native
     // value cleanup on the existing boundary completion/render, not a browser
     // row draft, save queue, revision protocol or another circuit callback.
      const reconciledFacts = new WeakMap();
       const reconcileBoundaryFacts = (kind=null,client=null) => {
          if(roomProjectionEnabled)return; // R3 installs only generation-reviewed native values.
         for(const registered of kind?[kind]:Object.keys(configs)){
             const c=config(registered);if(!c)return;
             for(const field of root.querySelectorAll(`[data-${attribute(c.field)}][data-v2-child-reconcile-value]`)){
                 if(client&&field.dataset[c.client]!==client)continue;
                  if(!control(field)||field.disabled||field.readOnly)continue;
                  const value=field.dataset.v2ChildReconcileValue;
                  const exclusive=field.dataset.v2ChildReconcileExclusive==="true", previous=reconciledFacts.get(field);
                  // Consume a released instruction once, even if Blazor's value
                  // frame was unchanged. Ordinary later typing is not swept/reset.
                  if(!exclusive&&previous?.exclusive===false&&previous.value===value)continue;
                  reconciledFacts.set(field,{exclusive,value});
                 if(field instanceof HTMLInputElement&&field.type==="checkbox")field.checked=value==="true";
                 else field.value=value;
                 if(activeRequirement?.id===field.id){activeRequirement.value=value;if(activeRequirement.proxy)activeRequirement.proxy.value=value;renderExpandedRequirement(activeRequirement);}
                 if(requirementEditor(field))renderInlineRequirement(field);
                  if(friendlyNameEditor(field))renderFriendlyName(field);
             }
         }
     };
      const dispatchBoundary = (kind,owner,args) => {
          const c=config(kind),field=root.querySelector(`#${CSS.escape(`editor-row-${args[1]}-${args[2]}`)}`),value=args[args.length-1];
          if(field?.hasAttribute("data-v2-child-reconcile-value")&&value!==null&&value!==undefined&&String(value)!==field.dataset.v2ChildReconcileValue)
              for(const target of root.querySelectorAll(`[data-${attribute(c.client)}]`))if(target.dataset[c.client]===args[1])reconciledFacts.delete(target);
          return owner.invokeMethodAsync(...args).then(result=>{
              if(!disposed&&owners[kind]===owner)reconcileBoundaryFacts(kind,args[1]);
              return result;
          });
      };
            const keydown = event => { if(!owned(event)||typeof event.key!=="string")return; const field=event.target;if(expandedRequirementEditor(field)){refreshRequirementAccess(activeRequirement);if(event.key==="Tab"||event.key==="Escape"){event.preventDefault();event.stopImmediatePropagation();closeRequirements(true);}return;}if(field.disabled||field.readOnly)return; const kind=kindOf(field); if(!kind||!control(field))return; if(event.key==="Tab"){if(field.value?.length>0)tabSources.add(field);return;} if(!event.key.startsWith("Arrow")||field instanceof HTMLSelectElement||(field instanceof HTMLInputElement&&field.type==="checkbox"))return;
                const composingKey = event.isComposing===true || event.keyCode===229;
                if(requirementEditor(field)&&composingKey || roomProjectionEnabled&&(roomAliasField(field)||roomSubroomReference(field))&&(composingKey||composingRoomField(field)))return;
                const c=config(kind), owner=owners[kind], direction=event.key.slice(5).toLowerCase(), suffix=`${direction[0].toUpperCase()}${direction.slice(1)}`, encoded=data(field,kind,suffix); if(!encoded||!caretAtBoundary(field,event.key)||!owner?.invokeMethodAsync)return; const [row,target]=encoded.split("|"), latent=data(field,kind,`${suffix}Latent`)==="true"; if(!row||!target||(!latent&&!root.querySelector(`#editor-row-${row}-${target}`)))return; event.preventDefault();event.stopImmediatePropagation(); const args=[c.method,field.dataset[c.client],field.dataset[c.field],direction,field.value];dispatchBoundary(kind,owner,args).catch(()=>{}); };
         const pointerdown = event => { pointerRequirementCaret=null;if(!owned(event)||event.isPrimary!==true||event.button!==0)return;const inline=event.target;if(requirementEditor(inline))pointerRequirementCaret={id:inline.id,pointerId:event.pointerId,offset:pointerSourceOffset(inline,event)}; };
         const pointercancel = () => { pointerRequirementCaret=null; };
         const dblclick = event => { if(!owned(event))return;const inline=event.target;if(!requirementEditor(inline))return;event.stopImmediatePropagation();const caret=pointerRequirementCaret?.id===inline.id?pointerRequirementCaret.offset:null;pointerRequirementCaret=null;openRequirements(inline,caret); };
            const focusout = event => { if(!owned(event))return; attentionFocus(event); const field=event.target;if(field.disabled||field.readOnly){tabSources.delete(field);return;}if(roomProjectionEnabled&&activeRequirement?.proxy===field){saveExpandedRequirement(activeRequirement);return;}if(field===suppressedRequirementBlur){suppressedRequirementBlur=null;event.stopImmediatePropagation();return;}if(roomProjectionEnabled&&roomHeaderOwner&&field.dataset?.v2HeaderField){event.stopImmediatePropagation();roomHeaderOwner.invokeMethodAsync("DispatchRoomHeaderBoundary",field.dataset.v2HeaderField,snapshotRoomNative()).catch(()=>{});return;}const kind=kindOf(field); if(!kind||!control(field))return; const c=config(kind),owner=owners[kind]; if(!field.dataset[c.client]||!owner?.invokeMethodAsync)return; event.stopImmediatePropagation(); const target=tabSources.has(field)&&event.relatedTarget instanceof HTMLElement&&event.relatedTarget.id?event.relatedTarget.id:null; tabSources.delete(field); const textField=field instanceof HTMLTextAreaElement||(field instanceof HTMLInputElement&&field.type!=="checkbox");const args=[c.blur,field.dataset[c.client],field.dataset[c.field],target,textField?field.value:null];dispatchBoundary(kind,owner,args).catch(()=>{}); };
        const dragstart = event => { if(!owned(event)||!(event.target instanceof Element))return;const kind=Object.keys(configs).find(k=>event.target.closest(`[data-${attribute(configs[k].grip)}]`));if(!kind)return;const c=config(kind),grip=event.target.closest(`[data-${attribute(c.grip)}]`);if(grip.disabled||grip.draggable!==true||!event.dataTransfer)return;const row=grip.closest(`tr[data-${attribute(c.row)}]`),id=row?.dataset[c.row],owner=owners[kind],table=row?.closest("table");if(!id||!owner?.invokeMethodAsync||table?.dataset[c.table]!=="active")return;closeRequirements(false);try{event.dataTransfer.setData("text/plain",id);}catch{return;}drag={kind,id,partition:table.dataset[c.table],section:c.section?table.dataset[c.section]:null};event.dataTransfer.effectAllowed="move"; };
      // Resolve the receiving table independently of drag state so no-drag drops
      // remain harmless browser-only events.
      const dropTarget=event=>{const kind=event.target instanceof Element?Object.keys(configs).find(k=>event.target.closest(`table[data-${attribute(configs[k].table)}]`)):null;return {kind,table:kind?event.target.closest(`table[data-${attribute(configs[kind].table)}]`):null};};
     const tableFor=(event,c)=>event.target instanceof Element?event.target.closest(`table[data-${c.table.replace(/[A-Z]/g,m=>`-${m.toLowerCase()}`)}]`):null;
       const acceptsDrag=(table,saved)=>{const c=config(saved.kind);return c&&table&&saved.partition==="active"&&table.dataset[c.table]===saved.partition&&(!c.section||saved.section&&saved.section===table.dataset[c.section]);};
       const dragover=event=>{if(!owned(event)||!drag)return;const c=config(drag.kind),table=tableFor(event,c);if(!acceptsDrag(table,drag)){clear(drag.kind);return;}event.preventDefault();clear(drag.kind);const target=event.target instanceof Element?event.target.closest(`tr[data-${attribute(c.row)}],tr[data-${attribute(c.tailRow)}='true']`):null;const item=target??table;item.classList.add(target?c.before:c.tail);feedback.set(item,{kind:drag.kind,before:c.before,tail:c.tail});};
        const drop=event=>{
            if(!owned(event))return;
            const receiving=dropTarget(event),table=receiving.table,saved=drag;
            drag=null;if(!saved)return;
            const c=config(saved.kind);clear(saved.kind);
            if(receiving.kind!==saved.kind||!acceptsDrag(table,saved))return;
            event.preventDefault();event.stopImmediatePropagation();
            if(!c.drop||!owners[saved.kind]?.invokeMethodAsync)return;
            const target=event.target instanceof Element?event.target.closest(`tr[data-${attribute(c.row)}]`):null;
             const raw=target?target.dataset.v2ChildIndex:table.dataset.v2ChildCount;
             if(typeof raw!=="string"||!/^\d+$/.test(raw))return;
             const index=Number(raw);if(!Number.isSafeInteger(index))return;
             const args=[c.drop,saved.id,saved.partition,index];
            if(c.section)args.push(saved.section);
            owners[saved.kind].invokeMethodAsync(...args).catch(()=>{});
        };
          const change=event=>{if(!owned(event))return;const field=event.target,kind=kindOf(field);observeRoomNative(field,true);if(!kind||field.disabled||!(field instanceof HTMLSelectElement||(field instanceof HTMLInputElement&&field.type==="checkbox")))return;const c=config(kind),owner=owners[kind];if(!c.control||!field.dataset[c.client]||!owner?.invokeMethodAsync)return;event.stopImmediatePropagation();dispatchBoundary(kind,owner,[c.control,field.dataset[c.client],field.dataset[c.field],field instanceof HTMLInputElement?String(field.checked):field.value]).catch(()=>{});};
        const click=event=>{if(!owned(event))return;sceneLayerClick(event);if(event.target instanceof Element&&!control(event.target)){const cell=event.target.closest("td");let editor=cell?.querySelector("input:not([type='checkbox']), textarea");if(!editor&&(cell?.classList.contains("verification-cell")||cell?.classList.contains("check-type-cell")))editor=cell.querySelector("select");if(editor&&!editor.disabled&&!editor.readOnly)editor.focus();}const button=event.target instanceof Element?event.target.closest("button[data-v2-child-action]"):null;if(!button||button.disabled)return;const action=button.dataset.v2ChildAction,kind=Object.keys(configs).find(k=>configs[k].action&&button.closest(`table[data-${attribute(configs[k].table)}]`));if(!kind)return;const c=config(kind),id=button.closest("tr")?.dataset[c.row],owner=owners[kind];if(!c.actions?.includes(action)||!id||!owner?.invokeMethodAsync)return;event.preventDefault();event.stopImmediatePropagation();owner.invokeMethodAsync(c.action,action,id).catch(()=>{});};
        const sceneLayerClick = event => {
            const button = event.target instanceof Element ? event.target.closest("button") : null;
            if (!button || button.disabled) return;
            const pane = root.querySelector(".room-context-scene-pane"), scene = pane?.querySelector("[data-scene-layout-canvas]")?.__v2SceneViewport;
            if (!scene?.isLive()) return;
            if (button.matches("[data-scene-action='rearm']") && pane.contains(button)) {
                scene.explicitLayerIntent(pane.dataset.sceneSelectedKind, pane.dataset.sceneSelectedId); return;
            }
            const match = button.id.match(/^v2-(subroom|transition|connection|check)-(select|show|place)-([0-9a-f-]+)$/i);
            if (!match) return;
            const tableKind = match[1], c = config(tableKind), row = button.closest("tr"), kind = tableKind === "transition" ? "exit" : tableKind;
            if (!c || !owners[tableKind] || !row?.closest(`table[data-${attribute(c.table)}='active']`) || row.dataset[c.row]?.toLowerCase() !== match[3].toLowerCase()) return;
            scene.explicitLayerIntent(kind, match[3], row.dataset.v2RowAnnotationId);
        };
    const dragend=()=>{if(drag)clear(drag.kind);drag=null;};
          const input=event=>{
              const field=event.target;
              const mirrorTarget = field.dataset?.v2ChildMirrorTarget;
              let ordinaryMirrorTarget = null;
               if(owned(event)&&friendlyNameEditor(field))renderFriendlyName(field);
              if(owned(event)&&!field.disabled&&!field.readOnly&&(field instanceof HTMLInputElement||field instanceof HTMLTextAreaElement)&&mirrorTarget){
                  const target=root.querySelector(`#${CSS.escape(mirrorTarget)}`);
                  if(target instanceof HTMLInputElement&&!target.disabled&&!target.readOnly&&field.closest("tr")?.contains(target)){
                      const identity = roomProjectionEnabled ? nativeIdentity(target) : null;
                      if (identity && subroomReferenceField(identity)) {
                          const reference = observeRoomNative(target);
                          if (reference && !reference.subroomMirrorClosed && !reference.composing) {
                              target.value = field.value;
                              roomNative.set(nativeKey(reference), { ...reference, subroomMirrorPreview: target.value });
                          }
                      } else {
                          target.value=field.value;
                          ordinaryMirrorTarget=target;
                      }
                  }
              }
                if(expandedRequirementEditor(field)){if(activeRequirement?.proxy===field&&synchronizeRequirement(activeRequirement))observeRoomNative(activeRequirement.inline,true);return;}
                if(owned(event)){
                    if(roomProjectionEnabled && !roomCompositionRetired && event.isComposing===true && roomSubroomReference(field) && !roomComposing.has(field)){
                        const prior=roomNative.get(nativeKey(nativeIdentity(field)));
                        const display=prior?.subroomMirrorPreview ?? (prior?.value ?? nativeInitialValue(field)).replace(/[\r\n]/g,"");
                        subroomCompositions.set(field,{display});
                        roomComposing.add(field);
                    }
                    observeRoomNative(field,true,!event.isComposing && !event.inputType?.includes("Composition"));
                    if(ordinaryMirrorTarget)observeRoomNative(ordinaryMirrorTarget,true);
                }
              if(requirementEditor(field))renderInlineRequirement(field);
         };
        const scroll=event=>{if(activeRequirement?.proxy===event.target)alignExpandedRequirement(activeRequirement);};
        const resize=()=>{root.querySelectorAll("textarea[data-v2-requirements-editor]").forEach(growInlineRequirement);alignExpandedRequirement(activeRequirement);};
          const compositionstart=event=>{
              if(!roomProjectionEnabled||roomCompositionRetired||!owned(event))return;
              const field=activeRequirement?.proxy===event.target?refreshRequirementAccess(activeRequirement):event.target;
              if(!control(field)||field.disabled||field.readOnly||!nativeIdentity(field))return;
              if(roomAliasField(field))observeRoomNative(field);
              if(roomSubroomReference(field)){
                  const previous=subroomCompositions.get(field);
                  if(previous?.ending)settleSubroomComposition(field,previous);
                  observeRoomNative(field);
                  subroomCompositions.set(field,{display:nativeValue(field)});
              }
              roomCompositionContinuation++;roomComposing.add(event.target);
              if(activeRequirement?.proxy===event.target)activeRequirement.composing=true;
              observeRoomNative(field,true);
          };
          const compositionend=event=>{
              if(!roomProjectionEnabled||roomCompositionRetired||!owned(event))return;
              const composition=subroomCompositions.get(event.target);
              const ended=composition ? roomComposing.has(event.target) : roomComposing.delete(event.target);
              if(composition)composition.ending=true;
              const state=activeRequirement?.proxy===event.target?activeRequirement:null;
              if(state){state.composing=false;refreshRequirementAccess(state);}
             // Sample the actual final native value after composition's synchronous
             // event sequence. Retirement/close is rechecked; this is not a retry.
              if(state?.focusLossPending)queueMicrotask(()=>{if(state.focusLossPending)saveExpandedRequirement(state);});
              if(!ended)return;
              const continuation=++roomCompositionContinuation, owner=roomHeaderOwner;
              queueMicrotask(()=>{
                  // A final input may follow compositionend in the same native
                  // turn. Keep provisional Reference out of any intervening
                  // whole-row boundary, then settle without issuing a save.
                  if(composition&&!disposed&&!roomCompositionRetired)settleSubroomComposition(event.target,composition);
                   if(disposed||roomCompositionRetired||continuation!==roomCompositionContinuation||owner!==roomHeaderOwner||!owner)return;
                  snapshotRoomNative();
                  owner.invokeMethodAsync("RoomNativeCompositionEnded").catch(()=>{});
              });
         };
         const windowBlur=()=>saveExpandedRequirement(activeRequirement);
         const visibilitychange=()=>{if(document.visibilityState==="hidden")saveExpandedRequirement(activeRequirement);};
         const rootHandlers={keydown,pointerdown,pointercancel,dblclick,focusout,input,scroll,change,click,dragstart,dragover,drop,dragend,compositionstart,compositionend};
        for(const type of Object.keys(rootHandlers)){const handler=rootHandlers[type];rootHandlers[type]=event=>{if(["keydown","pointerdown","input","change"].includes(type))noteRoomInteraction(event);handler(event);};root.addEventListener(type,rootHandlers[type],true);}window.addEventListener("resize",resize);
          window.addEventListener("blur",windowBlur);
          document.addEventListener("visibilitychange",visibilitychange);
          root.addEventListener("pointerover", attentionPointer, true);
         root.addEventListener("pointerout", attentionPointer, true);
         root.addEventListener("focusin", attentionFocus, true);
         // focusout updates attention inside its existing capture handler before
         // stopImmediatePropagation, without altering the independent save callback.
           const api={
                // Observe existing identities before register can close a Requirements proxy on retry.
                enableRoomProjection:()=>{if(disposed)throw new Error("The room native owner is unavailable.");roomProjectionEnabled=true;snapshotRoomNative();},
                registerRoomHeader:reference=>{if(disposed)throw new Error("The room native owner is unavailable.");roomProjectionEnabled=true;roomHeaderOwner=reference;},
                 readRoomCoordinates:dialog=>{if(disposed||!roomProjectionEnabled||!(dialog instanceof HTMLElement)||dialog.getAttribute("role")!=="dialog"||!root.contains(dialog)||!dialog.isConnected)throw new Error("The room coordinate dialog is unavailable.");return [...dialog.querySelectorAll("input[data-room-coordinate]")].map(input=>({field:input.dataset.roomCoordinate,value:input.value,valid:input.validity.valid}));},
                  clearRoomMetadataAnnotation:dialog=>{if(disposed||!roomProjectionEnabled||!(dialog instanceof HTMLElement)||dialog.getAttribute("role")!=="dialog"||!root.contains(dialog)||!dialog.isConnected)throw new Error("The room coordinate dialog is unavailable.");const fields=["annotation X","annotation Y"].map(name=>dialog.querySelector(`input[data-room-coordinate='${name}']`));if(fields.some(field=>!(field instanceof HTMLInputElement)))throw new Error("The annotation draft fields are unavailable.");for(const field of fields)field.value="";},
               registerRoom:(reference,kind,descriptor)=>{
                   if(disposed)throw new Error("The room native owner is unavailable.");
                   roomProjectionEnabled=true;
                   // Freeze native row facts at the ACTUAL blur/Arrow/control/drop
                   // boundary, not after a .NET/HTTP continuation. Retain the same
                   // listener and Requirements owner used by the retained tables.
                    const receiver={invokeMethodAsync:(method,...args)=>{
                        let focusTarget=null;
                        if(method===descriptor.method){
                            const field=root.querySelector(`#${CSS.escape(`editor-row-${args[0]}-${args[1]}`)}`);
                            const direction=String(args[2]??""), suffix=direction[0]?.toUpperCase()+direction.slice(1);
                            const encoded=field?.dataset?.[`${descriptor.directionPrefix}${suffix}`];
                            if(encoded){const [client,fieldName]=encoded.split("|");if(client&&fieldName)focusTarget=`editor-row-${client}-${fieldName}`;}
                        }
                        const fields=snapshotRoomNative();
                        // The retained positional text argument is not the V3
                         // edit source. Do not forward provisional Alias or subroom
                         // Reference text there either.
                         if(method===descriptor.blur && (args[1]==="alias" || kind==="subroom" && args[1]==="reference")
                             && fields.some(field=>field.kind===kind && field.client===args[0] && field.field===args[1] && field.composing))args[3]=null;
                        return reference.invokeMethodAsync("DispatchRoomBoundary",kind,method,args,fields,roomInteraction,focusTarget);
                    }};
                   api.register(receiver,kind,descriptor);
               },
                 snapshotRoomNative,
                 retireRoomComposition,
                // Separate scene-draft evidence; never fake native text fields.
                 snapshotRoomSceneDraft:()=>{if(disposed)throw new Error("The room native owner is unavailable.");return root.querySelector("[data-scene-layout-canvas=true]")?.__v2SceneViewport?.keyboardSnapshot?.()??null;},
                 hasRoomAuthoringGesture:()=>{if(disposed)throw new Error("The room native owner is unavailable.");return !!drag || root.querySelector("[data-scene-layout-canvas=true]")?.__v2SceneViewport?.hasAuthoringWork?.() === true;},
                takeRoomSceneDraft:(retry=false)=>{if(disposed)throw new Error("The room native owner is unavailable.");return root.querySelector("[data-scene-layout-canvas=true]")?.__v2SceneViewport?.takeKeyboard?.(retry)??{state:"unavailable"};},
                finishRoomSceneDraft:(room,owner,burst,revision,result)=>{if(disposed)throw new Error("The room native owner is unavailable.");return root.querySelector("[data-scene-layout-canvas=true]")?.__v2SceneViewport?.finishKeyboardAdmission?.(room,owner,burst,revision,result)===true;},
                observeRoomSceneDrafts:(values,gate)=>{if(disposed)throw new Error("The room native owner is unavailable.");root.querySelector("[data-scene-layout-canvas=true]")?.__v2SceneViewport?.observeKeyboard?.(values,gate);},
                roomInteractionGeneration:()=>roomInteraction,
                focusedRoomHistoryInteraction:key=>{
                    if(disposed||!roomProjectionEnabled||!document.hasFocus())return null;
                    const dialog=document.activeElement?.closest("#v3-room-history-dialog[data-room-history-focus-key]");
                    return dialog&&root.contains(dialog)&&dialog.dataset.roomHistoryFocusKey===key ? roomInteraction : null;
                },
                 installRoomNative,
                focusRoomBoundary:(id,interaction)=>{if(disposed||!roomProjectionEnabled||interaction!==roomInteraction)return false;const target=document.getElementById(id);if(!target||!root.contains(target)||target.disabled||target.readOnly)return false;window.focusEditorField(id);return true;},
              followBoundary,
              reconcileAttention,
              syncAttention:paintAttention,
              retireSceneAttention:svg=>{if(attentionSurface && svg.contains(attentionSurface))clearAttentionSurface();},
            isLive:()=>!disposed,
            beforeFocus:()=>{if(!disposed)reconcileBoundaryFacts();},
            register:(reference,kind,descriptor)=>{if(!disposed&&typeof kind==="string"&&descriptor&&["method","blur","drop","row","table","grip","field","client","directionPrefix","before","tail","tailRow"].every(key=>typeof descriptor[key]==="string"&&descriptor[key])){pointerRequirementCaret=null;if(activeRequirement&&kindOf(activeRequirement.inline)===kind)closeRequirements(false);clear(kind);if(drag?.kind===kind)drag=null;configs[kind]=Object.freeze({...descriptor});owners[kind]=reference;reconcileAttention();}},
            unregister:kind=>{pointerRequirementCaret=null;if(activeRequirement&&kindOf(activeRequirement.inline)===kind)closeRequirements(false);clear(kind);if(drag?.kind===kind)drag=null;delete owners[kind];delete configs[kind];reconcileAttention();},
                setRequirementsContext:(context,allowInitialSizing)=>{
                    const first=firstContextAttempt;
                    firstContextAttempt=false; // A failure anywhere below must not re-arm the fast path.
                    const next=context??{rooms:[],checks:[],predicates:[],items:[],countables:[],souls:[],crests:[],methods:[]},lookups=compileRequirementsLookups(next);
                    requirementsContext=next;requirementsLookups=lookups;
                    const initial=first && allowInitialSizing===true && !activeRequirement;
                    reconcileBoundaryFacts();reconcileRequirement();
                    const editors=root.querySelectorAll("textarea[data-v2-requirements-editor]");
                    if(initial && canGroupInitialSizing(editors)){
                        editors.forEach(paintInlineRequirement);
                        editors.forEach(editor=>editor.style.height="0px");
                        const heights=Array.from(editors,editor=>editor.scrollHeight);
                        editors.forEach((editor,i)=>editor.style.height=`${heights[i]}px`);
                    }else editors.forEach(renderInlineRequirement);
                    root.querySelectorAll(".requirements-preview").forEach(renderArchivedRequirements);
                    reconcileFriendlyNames();reconcileAttention();
                },
                reconcileMountedRequirements,
            commitActiveRequirement:async()=>{let field;if(activeRequirement){const state=activeRequirement;closeRequirements(true);field=root.querySelector(`#${CSS.escape(state.id)}`);}else{const focused=document.activeElement;if(!requirementEditor(focused)||!root.contains(focused))return true;field=focused;}if(requirementEditor(field)&&(field.disabled||field.readOnly))return true;const kind=kindOf(field),c=kind&&config(kind),owner=kind&&owners[kind];if(!requirementEditor(field)||!c||!owner?.invokeMethodAsync||!field.dataset[c.client])return false;suppressedRequirementBlur=field;field.blur();if(suppressedRequirementBlur===field)suppressedRequirementBlur=null;try{return await owner.invokeMethodAsync(c.blur,field.dataset[c.client],field.dataset[c.field],null,field.value)!==false;}catch{return false;}},
            focus:id=>{if(!disposed)window.focusEditorField(id);},
            clear,
              dispose:()=>{if(disposed)return;retireRoomComposition();disposed=true;root.removeEventListener("pointerover",attentionPointer,true);root.removeEventListener("pointerout",attentionPointer,true);root.removeEventListener("focusin",attentionFocus,true);reconcileAttention();Object.keys(rootHandlers).forEach(type=>root.removeEventListener(type,rootHandlers[type],true));window.removeEventListener("resize",resize);window.removeEventListener("blur",windowBlur);document.removeEventListener("visibilitychange",visibilitychange);closeRequirements(false);clear();drag=null;pointerRequirementCaret=null;roomHeaderOwner=null;Object.keys(owners).forEach(k=>delete owners[k]);Object.keys(configs).forEach(k=>delete configs[k]);if(root[v2ChildInteractionOwnerKey]===api)delete root[v2ChildInteractionOwnerKey];}
        };
        root[v2ChildInteractionOwnerKey]=api;
        reconcileFriendlyNames();
        return api;
};
