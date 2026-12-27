(() => {
    const key = "taylor-os.theme";
    const themes = new Map([
        ["sage", "Sage"],
        ["system", "System"],
        ["paper", "Paper"],
        ["midnight", "Midnight"],
        ["violet", "Violet"],
    ]);

    function applyTheme(theme) {
        const selected = themes.has(theme) ? theme : "sage";
        document.documentElement.dataset.theme = selected;
        return selected;
    }

    // The server renders the owner's saved design style; the dashboard calls this after the owner changes it.
    window.taylorOs = Object.assign(window.taylorOs ?? {}, {
        applyDesign(design) {
            document.documentElement.dataset.design = design;
        },
    });

    let savedTheme;
    try {
        savedTheme = localStorage.getItem(key);
    } catch (error) {
        if (!(error instanceof DOMException) || error.name !== "SecurityError") throw error;
    }
    let selectedTheme = applyTheme(savedTheme);
    document.addEventListener("DOMContentLoaded", () => {
        // Enhanced navigation can replace the document's theme attribute.
        window.Blazor?.addEventListener("enhancedload", () => applyTheme(selectedTheme));
    }, { once: true });

    customElements.define("theme-picker", class extends HTMLElement {
        connectedCallback() {
            if (this.firstChild) return;

            const label = document.createElement("label");
            const caption = document.createElement("span");
            caption.textContent = "Theme";
            const select = document.createElement("select");
            for (const [value, name] of themes) {
                select.add(new Option(name, value));
            }
            select.value = selectedTheme;
            select.addEventListener("change", () => {
                selectedTheme = applyTheme(select.value);
                try {
                    localStorage.setItem(key, selectedTheme);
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
