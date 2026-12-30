window.taylorOs = Object.assign(window.taylorOs ?? {}, {
    applyAppearance(design, theme) {
        if (design !== null) document.documentElement.dataset.design = design;
        if (theme !== null) document.documentElement.dataset.theme = theme;
    },
});
