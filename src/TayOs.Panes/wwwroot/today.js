export function getTimeZone() {
    return Intl.DateTimeFormat().resolvedOptions().timeZone;
}

export function focusHeading(id) {
    document.getElementById(id)?.focus({ preventScroll: true });
}
