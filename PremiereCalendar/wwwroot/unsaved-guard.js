// Menu links and Back are handled by Blazor's enhanced navigation, which asks no NavigationLock. Ask here, before it.
(() => {
    const question = "Leave this page and drop your unsaved changes?";
    const shell = () => document.querySelector("[data-unsaved]");
    const settingsPath = () => new URL("settings", document.baseURI).pathname;
    // Typed text reaches the page only when the field loses focus, which can be after the click.
    // So keep the fields whose value differs from the one they had when they got the focus.
    const typed = new Set();
    const atFocus = new WeakMap();
    const valueOf = field => field.type === "checkbox" ? field.checked : field.value;
    const dirty = () => {
        const current = shell();
        return current !== null
            && (current.dataset.unsaved === "true" || [...typed].some(field => field.isConnected));
    };

    // The reconnect dialog asks before it reloads the page on its own.
    window.premiereHasUnsavedChanges = dirty;

    // The full address of the settings page, with its query, for Back to put it back.
    let address = null;
    const remember = () => {
        if (shell() && location.pathname === settingsPath()) {
            address = location.href;
        }
    };

    document.addEventListener("focusin", event => {
        atFocus.set(event.target, valueOf(event.target));
        remember();
    }, true);

    document.addEventListener("input", event => {
        const field = event.target;
        if (shell()?.contains(field) && !field.closest(".backup-panel")) {
            if (atFocus.has(field) && atFocus.get(field) === valueOf(field)) {
                typed.delete(field);
            } else {
                typed.add(field);
            }

            remember();
        }
    }, true);

    // The page saw the typed values, or saved them: from here on its own mark counts.
    new MutationObserver(() => {
        typed.clear();
        remember();
    }).observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ["data-unsaved"] });

    window.addEventListener("click", event => {
        const link = event.target.closest?.("a[href]");
        if (!link || event.defaultPrevented || event.button !== 0
            || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey
            || link.hasAttribute("download") || (link.target && link.target !== "_self")) {
            return;
        }

        const url = new URL(link.href, document.baseURI);
        // Another site asks through beforeunload, and a link within this page drops nothing.
        if (url.origin !== location.origin || url.pathname === location.pathname || !dirty()) {
            return;
        }

        if (window.confirm(question)) {
            typed.clear();
        } else {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }, true);

    // Back and Forward: the address has changed already, so a "no" puts the settings address back.
    window.addEventListener("popstate", event => {
        if (location.pathname === settingsPath()) {
            remember();
            return;
        }

        if (!dirty()) {
            return;
        }

        if (window.confirm(question)) {
            typed.clear();
        } else {
            event.stopImmediatePropagation();
            history.pushState(null, "", address ?? settingsPath());
        }
    }, true);
})();
