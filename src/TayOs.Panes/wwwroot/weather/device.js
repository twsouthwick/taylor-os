export function getTimeZone() {
    return Intl.DateTimeFormat().resolvedOptions().timeZone;
}

/** The region of the browser's preferred locale, such as "US" for en-US or for a bare "en". */
export function getRegion() {
    try {
        return new Intl.Locale(navigator.language).maximize().region ?? null;
    } catch {
        return null;
    }
}
