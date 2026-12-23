// Shared map-only prepaint support. Room/scene composition stays in editor.js.
(() => {
    if (window.areaMapLayers) return; // The document, not a map mount, owns these choices.
    const mapViewPreferencePrefix = "silksong-rando-logic.map-view.";
    window.areaMapViewportResolver = (() => {
        const parseViewBox = value => {
            const raw = typeof value === "string" ? value.trim() : "";
            if (!raw) return null;
            const view = raw.split(/\s+/).map(Number);
            return view.length === 4 && view.every(Number.isFinite) && view[2] > 0 && view[3] > 0 ? view : null;
        };
        const fittedView = base => { const pad = .03; return [base[0] - base[2] * pad, base[1] - base[3] * pad, base[2] * (1 + 2 * pad), base[3] * (1 + 2 * pad)]; };
        const clamp = (view, base) => {
            const result = view.slice();
            result[2] = Math.min(base[2], Math.max(base[2] / 8, result[2]));
            result[3] = result[2] * base[3] / base[2];
            result[0] = Math.max(base[0], Math.min(base[0] + base[2] - result[2], result[0]));
            result[1] = Math.max(base[1], Math.min(base[1] + base[3] - result[3], result[1]));
            return result;
        };
        const fitInitial = (initial, canvas, navigationBounds) => {
            if (!initial) return navigationBounds;
            const left = Math.max(initial[0], canvas[0]);
            const top = Math.max(initial[1], canvas[1]);
            const right = Math.min(initial[0] + initial[2], canvas[0] + canvas[2]);
            const bottom = Math.min(initial[1] + initial[3], canvas[1] + canvas[3]);
            if (right <= left || bottom <= top) return navigationBounds;

            // Fit only what can appear on the canvas. Size both axes before
            // centering so the aspect correction and zoom floor cannot crop it.
            const padded = fittedView([left, top, right - left, bottom - top]);
            const aspect = navigationBounds[2] / navigationBounds[3];
            const width = Math.max(padded[2], padded[3] * aspect, navigationBounds[2] / 8);
            if (width >= navigationBounds[2]) return navigationBounds;
            const height = width / aspect;
            return clamp([padded[0] + (padded[2] - width) / 2,
                padded[1] + (padded[3] - height) / 2, width, height], navigationBounds);
        };
        const storageKey = svg => `${mapViewPreferencePrefix}${svg.dataset.mapKey}`;
        const resolve = (svg, loadedState) => {
            const base = parseViewBox(svg.getAttribute("data-base-viewbox"));
            if (!base) return null;
            const initial = parseViewBox(svg.getAttribute("data-initial-viewbox"));
            const navigationBounds = fittedView(base), initialFit = fitInitial(initial, base, navigationBounds);
            const rawViewVersion = svg.getAttribute("data-map-view-version") || "";
            const hasViewVersion = rawViewVersion.trim().length > 0;
            const state = loadedState && typeof loadedState === "object" && !Array.isArray(loadedState) ? loadedState : {};
            const saved = Array.isArray(state.view) && state.view.length === 4 && state.view.every(Number.isFinite) && (!hasViewVersion || state.viewVersion === rawViewVersion);
            return { navigationBounds, initialFit, view: saved ? clamp(state.view, navigationBounds) : initialFit, viewVersion: rawViewVersion, hasViewVersion };
        };
        return Object.freeze({ storageKey, resolve, clamp });
    })();
    window.areaMapLayers = (() => {
        const shown = new Map([["image", true], ["linked", false], ["unlinked", true]]);
        const surfaceSelector = ".area-map-surface";
        const map = `${surfaceSelector} > .map-wireframe`;
        const linked = `${map} [data-map-owner="linked"]`;
        const style = document.createElement("style");
        style.id = "area-map-layers";
        const draw = () => {
            // One stylesheet affects existing and future paths/images, including late arrivals.
            style.textContent = [
                shown.get("image") ? "" : `${map} .map-overlay-image { visibility: hidden; }`,
                shown.get("unlinked") ? "" : `${map} [data-map-owner="unlinked"] { display: none; pointer-events: none; }`,
                shown.get("linked") ? "" : `${linked} { fill: transparent; stroke: transparent; pointer-events: fill; cursor: pointer; }
${linked}:is(:hover, :focus) { stroke: rgb(255 255 255 / 35%); stroke-width: 1px; }`
            ].join("\n");
        };
        const syncControls = surface => {
            for (const button of surface.querySelectorAll("[data-map-command]")) {
                const command = button.dataset.mapCommand;
                if (!shown.has(command)) continue;
                const visible = shown.get(command);
                button.setAttribute("aria-pressed", String(visible));
                if (command === "image" && button.classList.contains("map-image-toggle-compact")) {
                    const label = visible ? "hide map image" : "show map image";
                    button.setAttribute("title", label);
                    button.setAttribute("aria-label", label);
                }
            }
        };
        draw();
        document.head.append(style);
        return Object.freeze({
            isShown: layer => shown.get(layer),
            syncControls,
            toggle(layer) {
                if (!shown.has(layer)) return;
                shown.set(layer, !shown.get(layer));
                draw();
                document.querySelectorAll(surfaceSelector).forEach(syncControls);
            }
        });
    })();
    if (window.customElements && !customElements.get("area-map-prepaint")) {
        customElements.define("area-map-prepaint", class extends HTMLElement {
            connectedCallback() {
                const surface = this.parentElement;
                const svg = surface?.querySelector(":scope > svg.map-wireframe");
                if (!svg) return;
                // This marker follows both the SVG and the action bar in either host.
                window.areaMapLayers.syncControls(surface);
                let state = {};
                try { state = JSON.parse(sessionStorage.getItem(window.areaMapViewportResolver.storageKey(svg)) || "{}"); } catch { }
                const resolved = window.areaMapViewportResolver.resolve(svg, state);
                if (resolved) svg.setAttribute("viewBox", resolved.view.join(" "));
            }
        });
    }
})();
