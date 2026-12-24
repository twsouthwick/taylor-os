export function getDevice() {
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        narrow: matchMedia("(max-width: 56rem)").matches
    };
}

// Working hours, 8:00–18:00, fit on screen without scrolling the page, with a little room on either side.
const hoursOnScreen = 10.5;
const state = new WeakMap();

/**
 * Sizes the hour grid to fill the viewport below its top edge, with hour rows tall enough that working hours fit,
 * and optionally scrolls to a minute of the day. Re-fits on resize and when the header rows change height.
 */
export function layout(scroll, scrollTo) {
    let current = state.get(scroll);
    if (!current) {
        const fit = () => fitGrid(scroll);
        current = { fit, observer: new ResizeObserver(fit) };
        addEventListener("resize", fit);
        state.set(scroll, current);
    }
    current.observer.disconnect();
    current.observer.observe(scroll.parentElement);
    for (const row of scroll.querySelectorAll(".all-day")) current.observer.observe(row);
    fitGrid(scroll);
    if (scrollTo !== null && scrollTo !== undefined) {
        // Leave a quarter hour above the target so its hour label clears the sticky header.
        scroll.scrollTop = Math.max(0, (scrollTo / 60 - .25) * hourHeight(scroll));
    }
}

export function release(scroll) {
    const current = state.get(scroll);
    if (!current) return;
    current.observer.disconnect();
    removeEventListener("resize", current.fit);
    state.delete(scroll);
}

function rem(value) {
    return value * parseFloat(getComputedStyle(document.documentElement).fontSize);
}

function hourHeight(scroll) {
    return Math.max(parseFloat(getComputedStyle(scroll).getPropertyValue("--calendar-min-hour")) || 0,
        parseFloat(scroll.style.getPropertyValue("--calendar-fit-hour")) || rem(3));
}

function fitGrid(scroll) {
    if (!scroll.isConnected) return;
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
