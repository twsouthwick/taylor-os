export function getDevice() {
    return {
        timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
        narrow: matchMedia("(max-width: 56rem)").matches
    };
}
