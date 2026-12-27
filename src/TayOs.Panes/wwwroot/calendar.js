export function getDevice() {
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        narrow: matchMedia("(max-width: 56rem)").matches
    };
}

// Working hours, 8:00–18:00, fit on screen without scrolling the page, with a little room on either side.
const hoursOnScreen = 10.5;
const state = new WeakMap();
const layouts = new WeakMap();
const detailState = new WeakMap();

/**
 * Sizes the hour grid to fill the viewport below its top edge, with hour rows tall enough that working hours fit,
 * and optionally scrolls to a minute of the day. Re-fits on resize and when the header rows change height, and
 * marks the edges with more days beyond them.
 */
export function layout(root, scroll, scrollTo) {
    const previous = layouts.get(root);
    if (previous && previous !== scroll) releaseGrid(previous);
    layouts.set(root, scroll);

    let current = state.get(scroll);
    if (!current) {
        const fit = () => fitGrid(scroll);
        const edges = () => markEdges(scroll);
        current = { fit, edges, observer: new ResizeObserver(fit) };
        addEventListener("resize", fit);
        scroll.addEventListener("scroll", edges, { passive: true });
        state.set(scroll, current);
    }
    current.observer.disconnect();
    current.observer.observe(scroll.parentElement);
    for (const row of scroll.querySelectorAll(".all-day")) current.observer.observe(row);
    fitGrid(scroll);
    if (scrollTo !== null && scrollTo !== undefined) {
        // Leave a quarter hour above the target so its hour label clears the sticky header.
        scroll.scrollTop = Math.max(0, (scrollTo / 60 - .25) * hourHeight(scroll));
        revealTodayColumn(scroll);
    }
}

// A week wider than the screen opens with today's column first, just after the sticky hour gutter.
function revealTodayColumn(scroll) {
    const day = scroll.querySelector('.calendar-day[data-today="true"]');
    const gutter = scroll.querySelector(".calendar-gutter");
    if (scroll.scrollWidth - scroll.clientWidth <= 1) return;
    if (!day || !gutter) {
        scroll.scrollLeft = 0;
    } else {
        const rtl = getComputedStyle(scroll).direction === "rtl";
        const dayBox = day.getBoundingClientRect();
        const gutterBox = gutter.getBoundingClientRect();
        scroll.scrollLeft += rtl ? dayBox.right - gutterBox.left : dayBox.left - gutterBox.right;
    }
    markEdges(scroll);
}

/** Scrolls the page so today's Agenda row is in view when it isn't the first day shown. */
export function revealToday(root) {
    const today = root.querySelector('.agenda-day[data-today="true"]');
    if (!today || !today.previousElementSibling) return;
    const box = today.getBoundingClientRect();
    if (box.top >= 0 && box.bottom <= innerHeight) return;
    today.scrollIntoView({ block: "start" });
}

export function release(root) {
    const scroll = layouts.get(root);
    if (!scroll) return;
    releaseGrid(scroll);
    layouts.delete(root);
}

function releaseGrid(scroll) {
    const current = state.get(scroll);
    if (!current) return;
    current.observer.disconnect();
    removeEventListener("resize", current.fit);
    scroll.removeEventListener("scroll", current.edges);
    state.delete(scroll);
}

export function watchDetails(root) {
    if (detailState.has(root)) return;
    const dialog = root.querySelector("#calendar-event-detail");
    if (!dialog) return;
    let opener;
    const rememberOpener = event => {
        const button = event.target.closest?.('button[commandfor="calendar-event-detail"][command="show-modal"]');
        if (!button) return;
        const scroll = root.querySelector(".calendar-scroll");
        opener = {
            button,
            scroll,
            left: scroll?.scrollLeft ?? 0,
            top: scroll?.scrollTop ?? 0
        };
    };
    const restoreOpener = () => {
        const previous = opener;
        opener = null;
        if (!previous) return;
        requestAnimationFrame(() => {
            if (previous.button.isConnected) previous.button.focus({ preventScroll: true });
            if (previous.scroll?.isConnected) {
                previous.scroll.scrollLeft = previous.left;
                previous.scroll.scrollTop = previous.top;
            }
        });
    };
    root.addEventListener("click", rememberOpener, true);
    dialog.addEventListener("close", restoreOpener);
    detailState.set(root, { dialog, rememberOpener, restoreOpener });
}

export function releaseDetails(root) {
    const current = detailState.get(root);
    if (!current) return;
    root.removeEventListener("click", current.rememberOpener, true);
    current.dialog.removeEventListener("close", current.restoreOpener);
    detailState.delete(root);
}

function rem(value) {
    return value * parseFloat(getComputedStyle(document.documentElement).fontSize);
}

function hourHeight(scroll) {
    return Math.max(parseFloat(getComputedStyle(scroll).getPropertyValue("--calendar-min-hour")) || 0,
        parseFloat(scroll.style.getPropertyValue("--calendar-fit-hour")) || rem(3));
}

// The viewport shades an edge and the footer shows a hint while days are scrolled out of view on that side.
function markEdges(scroll) {
    const viewport = scroll.parentElement;
    if (!scroll.isConnected || !viewport) return;
    const hidden = scroll.scrollWidth - scroll.clientWidth;
    const offset = Math.abs(scroll.scrollLeft);
    viewport.toggleAttribute("data-overflow", hidden > 1);
    viewport.toggleAttribute("data-more-before", hidden > 1 && offset > 1);
    viewport.toggleAttribute("data-more-after", hidden > 1 && offset < hidden - 1);
}

function fitGrid(scroll) {
    if (!scroll.isConnected) return;
    markEdges(scroll);
    const box = scroll.getBoundingClientRect();
    const top = box.top + scrollY;
    const height = Math.max(rem(22), Math.floor(innerHeight - top - spaceBelow(scroll)));
    const timed = scroll.querySelector(".timed");
    const head = timed ? timed.getBoundingClientRect().top - box.top + scroll.scrollTop : rem(6);
    const hour = Math.min(rem(8), Math.max(rem(3), (height - head - 2) / hoursOnScreen));
    scroll.style.setProperty("--calendar-fit-hour", `${hour}px`);
    scroll.style.height = `${height}px`;
}

// What follows the grid down to the page's end, such as the time zone note and the panes' padding, stays on screen.
function spaceBelow(scroll) {
    let total = 0;
    for (let element = scroll; element.parentElement && element !== document.body; element = element.parentElement) {
        const bottom = element.getBoundingClientRect().bottom;
        let last = bottom;
        for (let next = element.nextElementSibling; next; next = next.nextElementSibling) {
            const box = next.getBoundingClientRect();
            if (box.height > 0 && box.top >= bottom - 1) last = Math.max(last, box.bottom);
        }
        total += last - bottom;
        const style = getComputedStyle(element);
        const parent = getComputedStyle(element.parentElement);
        total += parseFloat(style.marginBottom) + parseFloat(parent.paddingBottom) + parseFloat(parent.borderBottomWidth);
    }
    return total;
}
