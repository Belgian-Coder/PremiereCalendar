// Menu links and Back are handled by Blazor's enhanced navigation, which asks no NavigationLock. Ask here, before it.
(() => {
    const question = "Leave this page and drop your unsaved changes?";
    const shell = () => document.querySelector("[data-unsaved]");
    const settingsPath = () => new URL("settings", document.baseURI).pathname;
    // Typed text reaches the page only when the field loses focus, which can be after the click.
    let typed = false;
    const dirty = () => {
        const current = shell();
        return current !== null && (typed || current.dataset.unsaved === "true");
    };

    document.addEventListener("input", event => {
        if (shell()?.contains(event.target) && !event.target.closest(".backup-panel")) {
            typed = true;
        }
    }, true);

    // The page saw the typed values, or saved them: from here on its own mark counts.
    new MutationObserver(() => { typed = false; })
        .observe(document.documentElement, { subtree: true, attributes: true, attributeFilter: ["data-unsaved"] });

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
            typed = false;
        } else {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }, true);

    // Back and Forward: the address has changed already, so a "no" puts the settings address back.
    window.addEventListener("popstate", event => {
        if (location.pathname === settingsPath() || !dirty()) {
            return;
        }

        if (window.confirm(question)) {
            typed = false;
        } else {
            event.stopImmediatePropagation();
            history.pushState(null, "", settingsPath());
        }
    }, true);
})();
