// Moves focus to the editor element named by its data-focus-key after an edit re-renders the layout.
export function focusKey(root, key) {
    const target = Array.from(root?.querySelectorAll("[data-focus-key]") ?? []).find(element => element.dataset.focusKey === key);
    target?.focus();
}
