export function prefersReducedMotion() {
    return window.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;
}

// Reports whether the radar is on screen in a visible tab, so the loop only plays while someone can see it.
export function observe(element, view) {
    let onScreen = true;
    let reported = null;
    const report = () => {
        const visible = onScreen && document.visibilityState !== "hidden";
        if (visible !== reported) {
            reported = visible;
            view.invokeMethodAsync("SetVisible", visible).catch(() => { });
        }
    };
    const observer = typeof IntersectionObserver === "function"
        ? new IntersectionObserver(entries => {
            onScreen = entries[entries.length - 1].isIntersecting;
            report();
        })
        : null;
    observer?.observe(element);
    document.addEventListener("visibilitychange", report);
    report();
    return {
        dispose() {
            observer?.disconnect();
            document.removeEventListener("visibilitychange", report);
        },
    };
}
