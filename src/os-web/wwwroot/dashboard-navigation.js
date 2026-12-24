const storageKey = "tayos.dashboard.pane-list-collapsed";

export function connect(dotnet, sidebar) {
    const media = matchMedia("(width < 56rem)");
    const list = sidebar.querySelector(".tab-bar");
    const onChange = (event) => {
        dotnet.invokeMethodAsync("SetNarrowLayout", event.matches, list.contains(document.activeElement))
            .catch(error => console.warn("Could not update pane navigation.", error));
    };
    const closeOutsideDrawer = (event) => {
        if (media.matches && !list.hidden && !sidebar.contains(event.target)) {
            dotnet.invokeMethodAsync("CloseDrawer")
                .catch(error => console.warn("Could not close the pane drawer.", error));
        }
    };
    const scrollport = sidebar.closest(".app-shell");
    const fitDrawer = () => {
        const space = scrollport.getBoundingClientRect().bottom - sidebar.getBoundingClientRect().bottom;
        sidebar.style.setProperty("--drawer-space", `${space}px`);
    };
    const prepareDrawer = (event) => {
        if (media.matches && list.hidden && event.target.closest(".pane-list-toggle")) {
            const port = scrollport.getBoundingClientRect();
            const switcher = sidebar.getBoundingClientRect();
            if (port.bottom - switcher.bottom < switcher.height * 1.5) {
                // Pin the switcher first if the masthead leaves too little room for the drawer.
                scrollport.scrollTop += switcher.top - port.top;
            }
            fitDrawer();
        }
    };
    const fitOpenDrawer = () => {
        if (media.matches && !list.hidden) {
            fitDrawer();
        }
    };
    let bottom = scrollport.getBoundingClientRect().bottom;
    const keepFocusVisible = new ResizeObserver(() => {
        const nextBottom = scrollport.getBoundingClientRect().bottom;
        const focused = document.activeElement;
        if (focused && scrollport.contains(focused) && nextBottom < bottom) {
            const bounds = focused.getBoundingClientRect();
            if (bounds.bottom <= bottom && bounds.bottom > nextBottom) {
                focused.scrollIntoView({ block: "nearest" });
            }
        }
        bottom = nextBottom;
        fitOpenDrawer();
    });
    keepFocusVisible.observe(scrollport);
    keepFocusVisible.observe(sidebar);
    media.addEventListener("change", onChange);
    document.addEventListener("focusin", closeOutsideDrawer);
    document.addEventListener("pointerdown", closeOutsideDrawer);
    sidebar.addEventListener("click", prepareDrawer);
    scrollport.addEventListener("scroll", fitOpenDrawer, { passive: true });

    return {
        read() {
            let collapsed = false;
            try {
                collapsed = localStorage.getItem(storageKey) === "true";
            } catch (error) {
                console.warn("Could not read the pane list preference.", error);
            }
            return { narrow: media.matches, collapsed };
        },
        save(collapsed) {
            try {
                localStorage.setItem(storageKey, String(collapsed));
            } catch (error) {
                console.warn("Could not save the pane list preference.", error);
            }
        },
        scrollToStart(heading) {
            scrollport.scrollTop = 0;
            if (document.activeElement === document.body) {
                heading.focus({ preventScroll: true });
            }
        },
        disconnect() {
            media.removeEventListener("change", onChange);
            document.removeEventListener("focusin", closeOutsideDrawer);
            document.removeEventListener("pointerdown", closeOutsideDrawer);
            sidebar.removeEventListener("click", prepareDrawer);
            scrollport.removeEventListener("scroll", fitOpenDrawer);
            keepFocusVisible.disconnect();
        }
    };
}
