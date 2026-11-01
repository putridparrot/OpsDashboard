// Small helpers the Blazor shell calls; everything else is Blazor.
window.opsDashboard = {
    setTheme: function (isDark) {
        var theme = isDark ? "dark" : "light";
        document.documentElement.dataset.theme = theme;
        // Remembered so the start-up splash (see index.html) appears in the same theme.
        try { localStorage.setItem("od-theme", theme); } catch (e) { }
    }
};
