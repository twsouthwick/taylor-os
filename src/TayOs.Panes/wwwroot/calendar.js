export function getDevice() {
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        narrow: matchMedia("(max-width: 56rem)").matches
    };
}

export function readHidden(key) {
    const saved = JSON.parse(localStorage.getItem(key));
    if (saved === null) return [];
    if (!Array.isArray(saved) || !saved.every(item =>
        typeof item?.account === "string" && typeof item?.id === "string")) {
        throw new Error("Invalid calendar visibility preference.");
    }
    return saved;
}

export function writeHidden(key, calendars) {
    localStorage.setItem(key, JSON.stringify(calendars));
}
