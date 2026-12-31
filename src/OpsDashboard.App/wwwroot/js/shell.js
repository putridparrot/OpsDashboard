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
    },

    // The bar between the menu and the page: drag it, or use the arrow keys, Home and End. The width suits this screen, so
    // it's remembered on this machine rather than with the settings that are exported.
    attachSplitter: function (bar) {
        var usual = 248, least = 180, key = "od-nav-width";
        var most = function () { return Math.max(least, Math.min(560, Math.round(window.innerWidth / 2))); };
        var width = usual;
        var show = function (wanted) {
            width = Math.max(least, Math.min(most(), Math.round(wanted)));
            document.documentElement.style.setProperty("--od-nav-width", width + "px");
            bar.setAttribute("aria-valuemin", least);
            bar.setAttribute("aria-valuemax", most());
            bar.setAttribute("aria-valuenow", width);
        };
        var keep = function () {
            try { localStorage.setItem(key, width); } catch (e) { }
        };
        var saved = usual;
        try { saved = parseInt(localStorage.getItem(key), 10) || usual; } catch (e) { }
        show(saved);

        // Otherwise the browser starts selecting text or dragging it, which cancels the resizing.
        bar.addEventListener("mousedown", function (e) { e.preventDefault(); });

        var grab = null; // where in the bar it was taken hold of
        bar.addEventListener("pointerdown", function (e) {
            if (e.button !== 0) {
                return;
            }
            grab = e.clientX - width;
            bar.setPointerCapture(e.pointerId);
            bar.classList.add("dragging");
        });
        bar.addEventListener("pointermove", function (e) {
            if (grab !== null) {
                show(e.clientX - grab);
            }
        });
        bar.addEventListener("lostpointercapture", function () {
            grab = null;
            bar.classList.remove("dragging");
            keep();
        });
        bar.addEventListener("dblclick", function () { show(usual); keep(); });
        bar.addEventListener("keydown", function (e) {
            var to = { ArrowLeft: width - 16, ArrowRight: width + 16, Home: least, End: most() }[e.key];
            if (to === undefined || e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) {
                return;
            }
            e.preventDefault();
            show(to);
            keep();
        });
    }
};
