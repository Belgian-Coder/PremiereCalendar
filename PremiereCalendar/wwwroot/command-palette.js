(() => {
  if (window.premiereCommandPalette?.initialized) {
    return;
  }

  const toggleSelector = "[data-command-palette-toggle]";
  const panelSelector = "[data-command-palette-panel]";
  const paletteItemSelector = ".command-palette-item";
  const blockingOverlaySelector = "[data-filter-pane], [role='dialog']";

  function isEditableTarget(target) {
    if (!(target instanceof HTMLElement)) {
      return false;
    }

    const tagName = target.tagName.toLowerCase();
    return target.isContentEditable
      || tagName === "input"
      || tagName === "select"
      || tagName === "textarea";
  }

  // Where the visitor was when the keyboard opened Actions, and how far the page was then scrolled to show it.
  let opened = null;
  let cancelPendingFocus = null;

  function openPalette() {
    const toggle = document.querySelector(toggleSelector);
    if (!(toggle instanceof HTMLElement)) {
      return false;
    }

    opened = { path: location.pathname, focus: document.activeElement, scrollTop: window.scrollY, revealedAt: null };
    toggle.click();
    focusPaletteItem();
    return true;
  }

  // The panel sits at the top of the page. Opened by keyboard further down, it would stay out of view.
  function revealPalette(panel) {
    const topbar = document.querySelector(".app-topbar");
    const visibleTop = topbar instanceof HTMLElement ? Math.max(0, topbar.getBoundingClientRect().bottom) : 0;
    const top = panel.getBoundingClientRect().top;
    if (opened && top < visibleTop) {
      window.scrollTo({ top: Math.max(0, window.scrollY + top - visibleTop - 8), behavior: "instant" });
      opened.revealedAt = window.scrollY;
    }
  }

  // A next-frame attempt, then retries for up to ~500 ms (the panel is server-rendered, so on a slow
  // link it can appear late). Any user focus, pointer or keyboard activity cancels the rest.
  function focusPaletteItem() {
    cancelPendingFocus?.();

    const userEvents = ["focusin", "pointerdown", "keydown"];
    let frame = 0;
    const timers = [];
    const cancel = () => {
      cancelAnimationFrame(frame);
      timers.forEach((timer) => window.clearTimeout(timer));
      for (const name of userEvents) {
        document.removeEventListener(name, cancel, true);
      }

      if (cancelPendingFocus === cancel) {
        cancelPendingFocus = null;
      }
    };
    const attempt = () => {
      const panel = document.querySelector(panelSelector);
      // Not every item shows at every width.
      const item = panel && Array.from(panel.querySelectorAll(paletteItemSelector)).find((found) => found.getClientRects().length > 0);
      if (item instanceof HTMLElement) {
        item.focus({ preventScroll: true });
        revealPalette(panel);
        return true;
      }

      return false;
    };

    cancelPendingFocus = cancel;
    for (const name of userEvents) {
      document.addEventListener(name, cancel, true);
    }

    frame = requestAnimationFrame(() => {
      if (attempt()) {
        cancel();
        return;
      }

      for (const delay of [80, 200, 500]) {
        timers.push(window.setTimeout(() => {
          if (attempt() || delay === 500) {
            cancel();
          }
        }, delay));
      }
    });
  }

  // The server removes the panel, so wait until it is gone. A closed connection never removes it: then nothing moves.
  function whenRemoved(element, action) {
    const giveUpAt = performance.now() + 3000;
    const check = () => {
      if (!element.isConnected) {
        action();
      } else if (performance.now() < giveUpAt) {
        requestAnimationFrame(check);
      }
    };
    requestAnimationFrame(check);
  }

  function closePalette() {
    const panel = document.querySelector(panelSelector);
    const toggle = document.querySelector(toggleSelector);
    if (!panel || !(toggle instanceof HTMLElement)) {
      return false;
    }

    cancelPendingFocus?.();
    // Return only on the page where Actions was opened, and only when the visitor did not scroll in the meantime.
    const from = opened?.path === location.pathname ? opened : null;
    const scrollBack = from !== null && from.revealedAt !== null && Math.abs(window.scrollY - from.revealedAt) < 2;
    toggle.click();
    whenRemoved(panel, () => {
      opened = null;
      const focus = from?.focus;
      if (focus instanceof HTMLElement && focus !== document.body && focus.isConnected) {
        focus.focus({ preventScroll: true });
      } else if (!scrollBack) {
        toggle.focus({ preventScroll: true });
      }
      if (scrollBack) {
        window.scrollTo({ top: from.scrollTop, behavior: "instant" });
      }
    });
    return true;
  }

  document.addEventListener("keydown", (event) => {
    const inPalette = event.target instanceof Element && event.target.closest(panelSelector) !== null;
    if (event.defaultPrevented || (isEditableTarget(event.target) && !inPalette)) {
      return;
    }

    if (event.target instanceof Element && event.target.closest(blockingOverlaySelector)) {
      return;
    }

    const isPaletteShortcut = (event.ctrlKey || event.metaKey)
      && !event.altKey
      && !event.shiftKey
      && event.key.toLowerCase() === "k";

    if (isPaletteShortcut) {
      if (closePalette() || openPalette()) {
        event.preventDefault();
      }
      return;
    }

    if (event.key === "Escape" && closePalette()) {
      event.preventDefault();
    }
  });

  // A click on the button itself opens or closes Actions where it is, so an earlier keyboard place no longer counts.
  document.addEventListener("click", (event) => {
    if (event.isTrusted && event.target instanceof Element && event.target.closest(toggleSelector)) {
      opened = null;
    }
  }, true);

  // A click anywhere else closes More, and does its own work too. A Blazor update may already have removed the clicked element.
  document.addEventListener("click", (event) => {
    if (!event.isTrusted || !(event.target instanceof Element) || !document.querySelector(panelSelector)) {
      return;
    }

    const path = event.composedPath();
    if (!path.some((node) => node instanceof Element && node.matches(`${panelSelector}, ${toggleSelector}, .toast-host`))) {
      opened = null;
      document.querySelector("[data-command-palette-close]")?.click();
    }
  }, true);

  window.premiereCommandPalette = {
    initialized: true,
    open: openPalette,
    close: closePalette
  };
})();
