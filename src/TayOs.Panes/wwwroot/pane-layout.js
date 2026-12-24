const places = new WeakMap();

function grid(layout) {
    return layout.querySelector(":scope > .pane-layout__grid");
}

// The stylesheet sets --pane-stacked inside the container query that stacks list and detail.
function isStacked(layout) {
    const element = grid(layout);
    return !!element && getComputedStyle(element).getPropertyValue("--pane-stacked").trim() === "1";
}

function scroller(layout) {
    for (let element = layout.parentElement; element; element = element.parentElement) {
        const overflow = getComputedStyle(element).overflowY;
        if ((overflow === "auto" || overflow === "scroll") && element.scrollHeight > element.clientHeight) {
            return element;
        }
    }
    return document.scrollingElement ?? document.documentElement;
}

export function openDetail(layout) {
    if (!isStacked(layout)) {
        return false;
    }
    const main = grid(layout).querySelector(":scope > .pane-layout__main");
    const active = document.activeElement;
    const view = scroller(layout);
    places.set(layout, {
        view,
        top: view.scrollTop,
        focus: main && active instanceof HTMLElement && main.contains(active) ? active : null,
    });
    return true;
}

export function focusDetail(layout) {
    const detail = grid(layout)?.querySelector(":scope > .pane-layout__detail");
    if (!detail || !isStacked(layout)) {
        return;
    }
    detail.scrollIntoView({ block: "start" });
    detail.focus({ preventScroll: true });
}

export function restoreList(layout) {
    const place = places.get(layout);
    places.delete(layout);
    const main = grid(layout)?.querySelector(":scope > .pane-layout__main");
    if (!main) {
        return;
    }
    if (place) {
        place.view.scrollTop = place.top;
    }
    // A virtualized list may have replaced the row that had focus, so fall back to the current selection.
    const target = place?.focus?.isConnected && main.contains(place.focus)
        ? place.focus
        : main.querySelector('[aria-current="true"], [aria-current="page"], [aria-selected="true"]');
    if (target instanceof HTMLElement) {
        target.focus({ preventScroll: true });
        if (!place) {
            target.scrollIntoView({ block: "nearest" });
        }
    } else {
        main.setAttribute("tabindex", "-1");
        main.focus({ preventScroll: !!place });
    }
}
