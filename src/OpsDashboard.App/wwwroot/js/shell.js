// Small helpers the Blazor shell calls; everything else is Blazor.
window.opsDashboard = {
    setTheme: function (isDark) {
        var theme = isDark ? "dark" : "light";
        document.documentElement.dataset.theme = theme;
        // Remembered so the start-up splash (see index.html) appears in the same theme.
        try { localStorage.setItem("od-theme", theme); } catch (e) { }
    },

    // Alt+Left/Right and the mouse's back/forward buttons. The WebView's own history is bypassed: the app keeps its own
    // (HistoryService). Called again when the layout is recreated, so only the target changes after the first time.
    attachHistory: function (dotNet) {
        var first = !this._history;
        this._history = dotNet;
        if (!first) {
            return;
        }
        var go = function (back) {
            window.opsDashboard._history.invokeMethodAsync(back ? "GoBack" : "GoForward");
        };

        // Not while typing: Alt+arrows move by word on a Mac. Elsewhere the WebView itself would go back, losing what
        // was typed, so they do nothing.
        var mac = /Mac/i.test(navigator.platform || navigator.userAgent);
        document.addEventListener("keydown", function (e) {
            if (!e.altKey || e.ctrlKey || e.metaKey || e.shiftKey || (e.key !== "ArrowLeft" && e.key !== "ArrowRight")) {
                return;
            }
            var target = e.target instanceof Element ? e.target : null;
            if (target && target.closest(".monaco-editor, input, textarea, select, fluent-search, fluent-text-field, fluent-text-area, fluent-number-field, fluent-combobox, fluent-select")) {
                if (!mac) {
                    e.preventDefault();
                }
                return;
            }
            e.preventDefault();
            go(e.key === "ArrowLeft");
        });

        // The browser acts as these buttons are released; both halves are cancelled so it doesn't go back as well.
        document.addEventListener("mousedown", function (e) {
            if (e.button === 3 || e.button === 4) {
                e.preventDefault();
            }
        });
        document.addEventListener("mouseup", function (e) {
            if (e.button === 3 || e.button === 4) {
                e.preventDefault();
                go(e.button === 3);
            }
        });
    }
};
