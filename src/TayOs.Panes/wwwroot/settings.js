export function connect(menu) {
    const observer = new ResizeObserver(() => {
        if (!matchMedia("(width < 600px)").matches)
            return;

        const current = menu.querySelector('[aria-current="page"]');
        if (!current)
            return;

        const bounds = menu.getBoundingClientRect();
        const link = current.getBoundingClientRect();
        if (link.left < bounds.left)
            menu.scrollLeft += link.left - bounds.left;
        else if (link.right > bounds.right)
            menu.scrollLeft += link.right - bounds.right;
    });
    observer.observe(menu);
    return { disconnect: () => observer.disconnect() };
}
