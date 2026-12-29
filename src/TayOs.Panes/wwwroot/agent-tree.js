const treeKeys = new Set(["ArrowDown", "ArrowUp", "ArrowLeft", "ArrowRight", "Home", "End", "Enter", " "]);

export function connect(tree) {
    // Blazor moves focus, but native scrolling must be stopped synchronously. Keys on buttons inside a node keep their defaults.
    tree.addEventListener("keydown", event => {
        if (event.target.getAttribute("role") === "treeitem" &&
            !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey &&
            treeKeys.has(event.key)) {
            event.preventDefault();
        }
    });
}

export function focusActive(tree) {
    tree.querySelector('[role="treeitem"][tabindex="0"]')?.focus();
}
