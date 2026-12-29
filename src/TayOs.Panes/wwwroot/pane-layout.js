const places = new WeakMap();

function grid(layout) {
    // A pane that left the page before its queued call ran has no layout element.
    return layout?.querySelector(":scope > .pane-layout__grid") ?? null;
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
    // Hiding the list can reset its own scrollers, such as a virtualized list's viewport.
    const inner = main ? [...main.querySelectorAll("*")]
        .filter(element => element.scrollTop > 0)
        .map(element => ({ element, top: element.scrollTop })) : [];
    places.set(layout, {
        view,
        top: view.scrollTop,
        inner,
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
        for (const { element, top } of place.inner) {
            if (element.isConnected) {
                element.scrollTop = top;
            }
        }
        place.view.scrollTop = place.top;
    }
    focusList(main, place?.focus, !!place);
}

// A virtualized list may have replaced the row that had focus, so fall back to the current selection.
function focusList(main, remembered, keepScroll) {
    const target = remembered?.isConnected && main.contains(remembered)
        ? remembered
        : main.querySelector('[aria-current="true"], [aria-current="page"], [aria-selected="true"]');
    if (target instanceof HTMLElement) {
        target.focus({ preventScroll: true });
        if (!keepScroll) {
            target.scrollIntoView({ block: "nearest" });
        }
    } else {
        main.setAttribute("tabindex", "-1");
        main.focus({ preventScroll: keepScroll });
    }
}

export function hasSelection(layout) {
    const detail = grid(layout)?.querySelector(":scope > .pane-layout__detail");
    return !!detail && !detail.querySelector('[data-state="no-selection"]');
}

const railSheets = new WeakMap();
const detailSheets = new WeakMap();

function railParts(layout) {
    const rail = grid(layout)?.querySelector(":scope > .pane-layout__rail");
    return {
        toggle: rail?.querySelector(":scope > .pane-layout__rail-toggle"),
        content: rail?.querySelector(":scope > .pane-layout__rail-content"),
    };
}

function focusable(container) {
    return [...container.querySelectorAll('a[href], button, input, select, textarea, summary, [tabindex]:not([tabindex="-1"])')]
        .filter(element => !element.disabled && element.getClientRects().length > 0);
}

const sheetAttributes = ["popover", "role", "aria-modal", "tabindex"];

// Shows content in the top layer as a modal bottom sheet over a stacked pane's list, which keeps its place underneath.
// Escape and a tap outside dismiss it; a pane that widens past the stacked layout closes it without dismissing.
function showSheet(store, layout, content, labels, focusTarget, onClose, restoreFocus) {
    // Only attributes the sheet sets are restored, so labels Blazor updates while it's open stay current.
    const saved = Object.fromEntries([...sheetAttributes, ...Object.keys(labels)].map(name => [name, content.getAttribute(name)]));
    content.setAttribute("popover", "manual");
    content.setAttribute("role", "dialog");
    content.setAttribute("aria-modal", "true");
    for (const [name, value] of Object.entries(labels)) {
        content.setAttribute(name, value);
    }
    content.setAttribute("tabindex", "-1");
    content.showPopover();

    const end = dismissed => {
        if (store.get(layout)?.content !== content) {
            return;
        }
        closeSheet(store, layout, dismissed);
        onClose(dismissed);
    };
    const keydown = event => {
        if (!content.isConnected) {
            end(true);
            return;
        }
        if (event.key === "Escape") {
            event.preventDefault();
            event.stopPropagation();
            end(true);
            return;
        }
        if (event.key !== "Tab") {
            return;
        }
        const items = focusable(content);
        if (items.length === 0) {
            event.preventDefault();
            return;
        }
        const first = items[0];
        const last = items[items.length - 1];
        if (event.shiftKey && (document.activeElement === first || !content.contains(document.activeElement))) {
            event.preventDefault();
            last.focus();
        } else if (!event.shiftKey && (document.activeElement === last || !content.contains(document.activeElement))) {
            event.preventDefault();
            first.focus();
        }
    };
    // A tap on the backdrop, which targets the sheet itself, closes the sheet.
    const click = event => {
        if (!content.isConnected) {
            end(true);
            return;
        }
        const box = content.getBoundingClientRect();
        const outside = event.clientX < box.left || event.clientX > box.right || event.clientY < box.top || event.clientY > box.bottom;
        if (!content.contains(event.target) || event.target === content && outside) {
            event.preventDefault();
            event.stopPropagation();
            end(true);
        }
    };
    const focusin = event => {
        if (content.isConnected && !content.contains(event.target)) {
            (focusable(content)[0] ?? content).focus();
        }
    };
    document.addEventListener("keydown", keydown, true);
    document.addEventListener("click", click, true);
    document.addEventListener("focusin", focusin, true);
    const resize = new ResizeObserver(() => {
        if (!layout.isConnected || !content.isConnected) {
            end(true);
        } else if (!isStacked(layout)) {
            end(false);
        }
    });
    resize.observe(layout);
    store.set(layout, { content, saved, keydown, click, focusin, resize, restoreFocus });

    (focusTarget ?? content).focus({ preventScroll: true });
}

// A sheet that closes because the pane widened passes false, so content still shown inline can keep focus.
function closeSheet(store, layout, returnFocus) {
    const sheet = store.get(layout);
    if (!sheet) {
        return;
    }
    store.delete(layout);
    const { content, saved, keydown, click, focusin, resize, restoreFocus } = sheet;
    resize.disconnect();
    document.removeEventListener("keydown", keydown, true);
    document.removeEventListener("click", click, true);
    document.removeEventListener("focusin", focusin, true);
    if (content.matches(":popover-open")) {
        content.hidePopover();
    }
    for (const [name, value] of Object.entries(saved)) {
        if (value === null) {
            content.removeAttribute(name);
        } else {
            content.setAttribute(name, value);
        }
    }
    restoreFocus(returnFocus);
}

// On a stacked pane the rail opens as a sheet over the list; wider panes keep it inline.
export function openRailSheet(layout, owner) {
    const { toggle, content } = railParts(layout);
    if (!content || !isStacked(layout) || typeof content.showPopover !== "function") {
        return false;
    }
    closeRailSheet(layout);
    const label = toggle?.querySelector(".pane-layout__rail-label")?.textContent ?? "";
    showSheet(railSheets, layout, content, { "aria-label": label }, content.querySelector(".pane-layout__sheet-done"),
        () => owner.invokeMethodAsync("RailSheetClosed").catch(() => { }),
        () => {
            if (toggle?.isConnected) {
                toggle.focus({ preventScroll: true });
            }
        });
    return true;
}

export function closeRailSheet(layout) {
    closeSheet(railSheets, layout, true);
}

// On a stacked pane a pane can show the selected item's detail as a sheet over the list instead of replacing the list.
// Focus moves to the sheet's title and returns to the row that opened it.
export function openDetailSheet(layout, owner, titleId) {
    const content = grid(layout)?.querySelector(":scope > .pane-layout__detail");
    if (!content || !isStacked(layout) || typeof content.showPopover !== "function") {
        return false;
    }
    closeDetailSheet(layout);
    const main = grid(layout).querySelector(":scope > .pane-layout__main");
    const active = document.activeElement;
    const opener = main && active instanceof HTMLElement && main.contains(active) ? active : null;
    showSheet(detailSheets, layout, content, { "aria-labelledby": titleId }, document.getElementById(titleId),
        dismissed => owner.invokeMethodAsync("DetailSheetClosed", dismissed).catch(() => { }),
        returnFocus => {
            if (returnFocus && main?.isConnected) {
                focusList(main, opener, true);
            }
        });
    return true;
}

export function closeDetailSheet(layout) {
    closeSheet(detailSheets, layout, true);
}
