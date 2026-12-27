// Marks a scrolling tab strip's edges that hide more tabs, and scrolls its current tab into view.
const tracked = new WeakMap();

function update(strip) {
    const list = strip.querySelector(".weather-tabs__list");
    if (!list) return;
    const start = Math.abs(list.scrollLeft) > 1;
    const end = Math.abs(list.scrollLeft) + list.clientWidth < list.scrollWidth - 1;
    strip.toggleAttribute("data-more-start", start);
    strip.toggleAttribute("data-more-end", end);
}

export function track(strip) {
    if (!strip || tracked.has(strip)) return;
    const list = strip.querySelector(".weather-tabs__list");
    if (!list) return;
    const onScroll = () => update(strip);
    const observer = new ResizeObserver(onScroll);
    observer.observe(list);
    list.addEventListener("scroll", onScroll, { passive: true });
    tracked.set(strip, { list, observer, onScroll });
    update(strip);
}

export function reveal(strip) {
    const list = strip?.querySelector(".weather-tabs__list");
    const current = list?.querySelector("[aria-current='true']")?.closest("li");
    if (!list || !current) return;
    const listBox = list.getBoundingClientRect();
    const box = current.getBoundingClientRect();
    // Leave room for the edge fade so the current tab isn't under it.
    const margin = 24;
    if (box.left < listBox.left + margin) list.scrollLeft -= listBox.left + margin - box.left;
    else if (box.right > listBox.right - margin) list.scrollLeft += box.right - (listBox.right - margin);
    update(strip);
}

export function untrack(strip) {
    const state = strip && tracked.get(strip);
    if (!state) return;
    state.observer.disconnect();
    state.list.removeEventListener("scroll", state.onScroll);
    tracked.delete(strip);
}
