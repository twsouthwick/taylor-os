// Moves focus to the editor element named by its data-focus-key after an edit re-renders the layout. A missing or
// disabled target can't take focus, so the fallback key is used instead.
export function focusKey(root, key, fallback) {
    const elements = Array.from(root?.querySelectorAll("[data-focus-key]") ?? []);
    const find = name => elements.find(element => element.dataset.focusKey === name && !element.disabled);
    (find(key) ?? (fallback ? find(fallback) : undefined))?.focus();
}
