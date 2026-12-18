(() => {
    const key = "taylor-os.theme";
    const themes = new Map([
        ["sage", "Sage"],
        ["system", "System"],
        ["paper", "Paper"],
        ["midnight", "Midnight"],
    ]);

    function applyTheme(theme) {
        const selected = themes.has(theme) ? theme : "sage";
        document.documentElement.dataset.theme = selected;
        return selected;
    }

    let savedTheme;
    try {
        savedTheme = localStorage.getItem(key);
    } catch (error) {
        if (!(error instanceof DOMException) || error.name !== "SecurityError") throw error;
    }
    applyTheme(savedTheme);

    customElements.define("theme-picker", class extends HTMLElement {
        connectedCallback() {
            if (this.firstChild) return;

            const label = document.createElement("label");
            const caption = document.createElement("span");
            caption.className = "theme-picker-caption";
            caption.textContent = "Theme";
            const select = document.createElement("select");
            for (const [value, name] of themes) {
                select.add(new Option(name, value));
            }
            select.value = document.documentElement.dataset.theme;
            select.addEventListener("change", () => {
                const theme = applyTheme(select.value);
                try {
                    localStorage.setItem(key, theme);
                } catch (error) {
                    if (!(error instanceof DOMException) || !["SecurityError", "QuotaExceededError"].includes(error.name)) {
                        throw error;
                    }
                }
            });
            label.append(caption, select);
            this.append(label);
        }
    });
})();
