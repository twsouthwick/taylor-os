const observed = new WeakMap();

function syncTitle(element) {
    if (element.scrollWidth > element.clientWidth) {
        element.title = element.textContent.trim();
    } else {
        element.removeAttribute("title");
    }
}

// Shows the full text as a tooltip only while an ellipsized element can't fit it.
export function observeOverflow(element) {
    if (!element) return;
    syncTitle(element);
    if (observed.has(element)) return;
    const observer = new ResizeObserver(() => syncTitle(element));
    observer.observe(element);
    observed.set(element, observer);
}

export function unobserveOverflow(element) {
    observed.get(element)?.disconnect();
    observed.delete(element);
}
