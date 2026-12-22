const treeKeys = new Set(["ArrowDown", "ArrowUp", "ArrowLeft", "ArrowRight", "Home", "End", " "]);

export function connect(tree) {
    // Blazor handles navigation, but native scrolling must be stopped synchronously.
    tree.addEventListener("keydown", event => {
        if (event.target.getAttribute("role") === "treeitem" &&
            !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey &&
            treeKeys.has(event.key)) {
            event.preventDefault();
        }
    });
}

export function focusActive(tree) {
    tree.querySelector(':scope > [role="treeitem"][tabindex="0"]')?.focus();
}
