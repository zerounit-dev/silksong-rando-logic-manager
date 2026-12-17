const key = Symbol('scene-preview-owner');
const minRatio = 5, maxRatio = 9;
const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
export function create(host, root) {
    const handle = host?.querySelector('[data-scene-preview-resize-edge]');
    if (!(host instanceof HTMLElement) || !(handle instanceof HTMLElement) || !(root instanceof HTMLElement) ||
        !root.isConnected || !root.contains(host)) throw new Error('Scene preview is not mounted.');
    root[key]?.dispose();
    let disposed = false, ratio = minRatio, drag = null, pointer = null;
    const live = () => !disposed && root.isConnected && root[key] === owner;
    const canResize = () => live() && root.contains(handle) && !host.hidden && !root.querySelector('.scene-workbench-controls')?.disabled;
    const overlay = () => host.querySelector('[data-scene-preview-hover]');
    const clearHover = () => { const circle = overlay(); if (circle) circle.style.display = 'none'; };
    const rowAt = target => target instanceof Element ? target.closest('[data-scene-hover-id]') : null;
    const reconcile = () => {
        if (!live()) return;
        if (drag && !canResize()) cancel();
        const circle = overlay(), controls = root.querySelector('.scene-workbench-controls');
        if (!pointer || drag || host.hidden || controls?.disabled) { clearHover(); return; }
        const row = rowAt(root.ownerDocument.elementFromPoint(pointer.x, pointer.y));
        if (!circle || !row || !root.contains(row) || row.closest('[hidden]') || !row.getClientRects().length) { clearHover(); return; }
        const xText = row.dataset.sceneHoverX, yText = row.dataset.sceneHoverY;
        const x = Number(xText), y = Number(yText), radius = Number(circle.dataset.sceneHoverRadius);
        if (!row.dataset.sceneHoverId || !xText || !yText || !Number.isFinite(x) || !Number.isFinite(y) || !Number.isFinite(radius) || radius <= 0) { clearHover(); return; }
        for (const [name, value] of [['cx', x], ['cy', y], ['r', radius]]) {
            if (circle.getAttribute(name) !== String(value)) circle.setAttribute(name, String(value));
        }
        circle.style.display = '';
    };
    const hoverMove = event => { if (live() && event.isPrimary) { pointer = { x: event.clientX, y: event.clientY }; reconcile(); } };
    const hoverOut = event => {
        if (!live() || !event.isPrimary || rowAt(event.target) && rowAt(event.target) === rowAt(event.relatedTarget)) return;
        pointer = event.relatedTarget instanceof Node && root.contains(event.relatedTarget) ? { x: event.clientX, y: event.clientY } : null;
        reconcile();
    };
    const hoverLeave = () => { pointer = null; clearHover(); };
    const observer = new MutationObserver(reconcile);
    const apply = value => host.style.setProperty('--scene-review-ratio-term', String(value));
    const release = pointerId => {
        window.removeEventListener('keydown', escape);
        if (handle.hasPointerCapture(pointerId)) handle.releasePointerCapture(pointerId);
    };
    const cancel = event => {
        if (!drag || event?.pointerId !== undefined && event.pointerId !== drag.pointerId) return;
        const previous = drag; drag = null;
        if (previous.value !== ratio) apply(ratio);
        release(previous.pointerId);
    };
    const escape = event => { if (event.key === 'Escape' && drag) { event.preventDefault(); cancel(); } };
    const geometryStillCurrent = () => {
        if (!canResize()) return false;
        const { width, top, height } = host.getBoundingClientRect();
        return width === drag.width && top === drag.top && height === drag.height &&
            host.parentElement.clientHeight === drag.containerHeight &&
            drag.scroll.getBoundingClientRect().height === drag.scrollHeight;
    };
    const finish = () => {
        if (!geometryStillCurrent() || drag.height === drag.startHeight) { cancel(); return; }
        const { pointerId, value } = drag;
        ratio = value;
        drag = null;
        release(pointerId);
    };
    const move = event => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        // A chorded mouse reports primary release as pointermove, not pointerup.
        if (event.pointerType === 'mouse' && !(event.buttons & 1)) { finish(); return; }
        if (!geometryStillCurrent()) { cancel(); return; }
        const delta = event.clientY - drag.y;
        drag.y = event.clientY;
        const target = clamp(drag.target + delta, drag.minHeight, drag.maxHeight);
        if (target === drag.target) return;
        drag.target = target;
        drag.value = clamp(16 * target / drag.width, minRatio, maxRatio);
        apply(drag.value);
        drag.height = host.getBoundingClientRect().height;
        drag.scrollHeight = drag.scroll.getBoundingClientRect().height;
    };
    const end = event => {
        if (!drag || event.pointerId !== drag.pointerId) return;
        if (event.pointerType === 'mouse' ? (event.buttons & 1) !== 0 : event.button !== 0) return;
        // The final mouse pointerup can belong to the last secondary button.
        finish();
    };
    const down = event => {
        if (drag || event.button !== 0 || !event.isPrimary || !canResize()) return;
        const { width, top, height } = host.getBoundingClientRect();
        const scroll = host.parentElement.querySelector('.scene-review-scroll');
        if (width <= 0 || height <= 0 || !scroll) return;
        const scrollHeight = scroll.getBoundingClientRect().height;
        const previewStyle = getComputedStyle(host);
        const minimum = parseFloat(previewStyle.minHeight);
        const spare = Math.max(0, scrollHeight - parseFloat(getComputedStyle(scroll).minHeight));
        // The zero-basis table takes the remainder. Only its room above the
        // minimum is available to the preview, and the preview floor still wins.
        const maxHeight = Math.max(minimum, Math.min(width * maxRatio / 16, parseFloat(previewStyle.maxHeight), height + spare));
        const minHeight = Math.min(maxHeight, Math.max(minimum, width * minRatio / 16));
        if (maxHeight - minHeight < .05) return; // Ignore subpixel rounding at a collapsed range.
        event.preventDefault(); handle.setPointerCapture(event.pointerId);
        drag = {
            pointerId: event.pointerId, y: event.clientY, width, top, containerHeight: host.parentElement.clientHeight,
            scroll, scrollHeight, startHeight: height, height, value: ratio, minHeight, maxHeight,
            target: clamp(height, minHeight, maxHeight)
        };
        hoverLeave(); window.addEventListener('keydown', escape);
    };
    handle.addEventListener('pointerdown', down); handle.addEventListener('pointermove', move);
    handle.addEventListener('pointerup', end); handle.addEventListener('pointercancel', cancel); handle.addEventListener('lostpointercapture', cancel);
    apply(minRatio);
    const owner = {
        reconcile,
        dispose() {
            if (disposed) return;
            try { cancel(); }
            finally {
                disposed = true; window.removeEventListener('keydown', escape); hoverLeave(); observer.disconnect();
                root.removeEventListener('pointerover', hoverMove); root.removeEventListener('pointermove', hoverMove);
                root.removeEventListener('pointerout', hoverOut); root.removeEventListener('pointerleave', hoverLeave);
                root.removeEventListener('pointercancel', hoverLeave); root.removeEventListener('scroll', reconcile, true);
                handle.removeEventListener('pointerdown', down); handle.removeEventListener('pointermove', move);
                handle.removeEventListener('pointerup', end); handle.removeEventListener('pointercancel', cancel); handle.removeEventListener('lostpointercapture', cancel);
                if (root[key] === owner) delete root[key];
            }
        }
    };
    root[key] = owner;
    root.addEventListener('pointerover', hoverMove); root.addEventListener('pointermove', hoverMove);
    root.addEventListener('pointerout', hoverOut); root.addEventListener('pointerleave', hoverLeave);
    root.addEventListener('pointercancel', hoverLeave); root.addEventListener('scroll', reconcile, true);
    observer.observe(root, { childList: true, subtree: true, attributes: true,
        attributeFilter: ['hidden', 'disabled', 'data-scene-hover-id', 'data-scene-hover-x', 'data-scene-hover-y', 'data-scene-hover-radius'] });
    return owner;
}
