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
    // An expanded item spans its subagents, so scroll its own row into view rather than the whole item.
    const item = tree.querySelector('[role="treeitem"][tabindex="0"]');
    item?.focus({ preventScroll: true });
    item?.querySelector(':scope > .agent-tree__node')?.scrollIntoView({ block: "nearest" });
}
