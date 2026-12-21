const storageKey = "tayos.dashboard.pane-list-collapsed";

export function connect(dotnet) {
    const media = matchMedia("(max-width: 56rem)");
    const list = document.getElementById("pane-list");
    const onChange = (event) => {
        dotnet.invokeMethodAsync("SetNarrowLayout", event.matches, list.contains(document.activeElement))
            .catch(error => console.warn("Could not update pane navigation.", error));
    };
    media.addEventListener("change", onChange);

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
        disconnect() {
            media.removeEventListener("change", onChange);
        }
    };
}
