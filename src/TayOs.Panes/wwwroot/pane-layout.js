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

export function hasSelection(layout) {
    const detail = grid(layout)?.querySelector(":scope > .pane-layout__detail");
    return !!detail && !detail.querySelector('[data-state="no-selection"]');
}

const sheets = new WeakMap();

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

function dismiss(layout) {
    const sheet = sheets.get(layout);
    if (!sheet) {
        return;
    }
    closeRailSheet(layout);
    sheet.owner.invokeMethodAsync("RailSheetClosed").catch(() => { });
}

// On a stacked pane the rail opens in the top layer as a sheet over the list, so the list keeps its place underneath.
export function openRailSheet(layout, owner) {
    const { toggle, content } = railParts(layout);
    if (!content || !isStacked(layout) || typeof content.showPopover !== "function") {
        return false;
    }
    closeRailSheet(layout);
    content.setAttribute("popover", "manual");
    content.setAttribute("role", "dialog");
    content.setAttribute("aria-modal", "true");
    if (toggle) {
        content.setAttribute("aria-label", toggle.querySelector(".pane-layout__rail-label")?.textContent ?? "");
    }
    content.showPopover();

    const keydown = event => {
        if (!content.isConnected) {
            dismiss(layout);
            return;
        }
        if (event.key === "Escape") {
            event.preventDefault();
            event.stopPropagation();
            dismiss(layout);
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
    // A tap on the backdrop, which targets the sheet itself, closes the sheet like Done.
    const click = event => {
        if (!content.isConnected) {
            dismiss(layout);
            return;
        }
        const box = content.getBoundingClientRect();
        const outside = event.clientX < box.left || event.clientX > box.right || event.clientY < box.top || event.clientY > box.bottom;
        if (!content.contains(event.target) || event.target === content && outside) {
            event.preventDefault();
            event.stopPropagation();
            dismiss(layout);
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
    // A pane that widens past the stacked layout shows the rail inline again, so the sheet closes.
    const resize = new ResizeObserver(() => {
        if (!layout.isConnected || !isStacked(layout)) {
            dismiss(layout);
        }
    });
    resize.observe(layout);
    sheets.set(layout, { owner, toggle, content, keydown, click, focusin, resize });

    content.setAttribute("tabindex", "-1");
    (content.querySelector(".pane-layout__sheet-done") ?? content).focus({ preventScroll: true });
    return true;
}

export function closeRailSheet(layout) {
    const sheet = sheets.get(layout);
    if (!sheet) {
        return;
    }
    sheets.delete(layout);
    const { toggle, content, keydown, click, focusin, resize } = sheet;
    resize.disconnect();
    document.removeEventListener("keydown", keydown, true);
    document.removeEventListener("click", click, true);
    document.removeEventListener("focusin", focusin, true);
    if (content.matches(":popover-open")) {
        content.hidePopover();
    }
    for (const name of ["popover", "role", "aria-modal", "aria-label", "tabindex"]) {
        content.removeAttribute(name);
    }
    if (toggle?.isConnected) {
        toggle.focus({ preventScroll: true });
    }
}
