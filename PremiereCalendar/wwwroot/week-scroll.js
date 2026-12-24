const filterPaneSelector = "[data-filter-pane]";
const filterCloseSelector = "[data-filter-close]";
const filterSaveSelector = "[data-filter-save]";
const dayButtonSelector = "[data-day-button]";
const filterOpenSelector = ".filter-open-button";
const commandPaletteSelector = "[data-command-palette-panel]";
const autoDayNavigationDebounceMs = 550;
const autoDayNavigationWheelThreshold = 24;
const autoDayNavigationActivationDelta = 760;
const autoDayNavigationMinimumPromptMs = 800;
const autoDayNavigationEdgeTolerance = 4;
const autoDayNavigation = new WeakMap();
const focusRestoreSelector = "[data-focus-restore='calendar-heading']";
const focusRestoreStorageKey = "premiereCalendar:restoreFocus";
const dayTabNavigationKeys = new Set(["ArrowLeft", "ArrowRight", "Home", "End"]);
let focusRestoreReady = false;
let topbarOffsetReady = false;
let topbarOffsetHeight = 0;
const focusableSelector = [
    "a[href]",
    "button:not([disabled])",
    "input:not([disabled])",
    "select:not([disabled])",
    "summary",
    "textarea:not([disabled])",
    "[tabindex]:not([tabindex='-1'])"
].join(",");

function findElements(roots, selector) {
    const elements = [];

    for (const root of roots) {
        if (!(root instanceof Element) && !(root instanceof Document)) {
            continue;
        }

        if (root instanceof Element && root.matches(selector)) {
            elements.push(root);
        }

        elements.push(...root.querySelectorAll(selector));
    }

    return elements;
}

function scrollSelectedDayIntoView(element, behavior = "smooth") {
    if (!(element instanceof HTMLElement)) {
        return;
    }

    const sticky = document.querySelector(".week-sticky-controls");
    const stickyRect = sticky instanceof HTMLElement
        ? sticky.getBoundingClientRect()
        : { height: 0 };
    const stickyTop = sticky instanceof HTMLElement
        ? Number.parseFloat(window.getComputedStyle(sticky).top) || 0
        : 0;
    const targetTop = window.scrollY + element.getBoundingClientRect().top - stickyTop - stickyRect.height - 8;

    window.scrollTo({
        top: Math.max(0, targetTop),
        behavior
    });
}

function focusDayButton(dayElementId) {
    const target = String(dayElementId ?? "");
    const button = Array
        .from(document.querySelectorAll(dayButtonSelector))
        .find(candidate => candidate.getAttribute("data-day-target") === target);

    if (button instanceof HTMLElement) {
        button.focus({ preventScroll: true });
        button.scrollIntoView({
            block: "nearest",
            inline: "nearest",
            behavior: "smooth"
        });
    }
}

// On a phone the day tabs scroll sideways: the chosen day must not stay out of sight.
function showSelectedDayTab() {
    const tab = document.querySelector("[data-day-button][aria-selected='true']");
    const strip = tab?.parentElement;
    if (!(tab instanceof HTMLElement) || !(strip instanceof HTMLElement)) {
        return;
    }

    const tabRect = tab.getBoundingClientRect();
    const stripRect = strip.getBoundingClientRect();
    if (tabRect.left < stripRect.left - 1 || tabRect.right > stripRect.right + 1) {
        // To the start of the strip, where the scroll snapping keeps it.
        strip.scrollBy({ left: tabRect.left - stripRect.left, behavior: "instant" });
    }
}

let cancelPendingFocus = null;

// One focus attempt on the next frame and at most one retry. Any user focus, pointer or
// keyboard activity cancels a pending attempt so focus is never taken from the user.
function focusSelector(selector) {
    const targetSelector = String(selector ?? "");
    cancelPendingFocus?.();

    const userEvents = ["focusin", "pointerdown", "keydown"];
    let frame = 0;
    let timer = 0;
    const cancel = () => {
        cancelAnimationFrame(frame);
        window.clearTimeout(timer);
        for (const name of userEvents) {
            document.removeEventListener(name, cancel, true);
        }

        if (cancelPendingFocus === cancel) {
            cancelPendingFocus = null;
        }
    };
    const attempt = () => {
        const element = document.querySelector(targetSelector);
        if (element instanceof HTMLElement) {
            element.focus({ preventScroll: true });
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

        timer = window.setTimeout(() => {
            attempt();
            cancel();
        }, 250);
    });
}

function scrollCalendarToTop() {
    const target = document.querySelector("[data-testid='calendar-command-bar']");
    if (target instanceof HTMLElement) {
        target.scrollIntoView({ behavior: "instant", block: "start" });
        return;
    }

    window.scrollTo({ top: 0, behavior: "instant" });
}

function rememberCalendarHeadingFocus() {
    try {
        window.sessionStorage?.setItem(focusRestoreStorageKey, "calendar-heading");
    } catch {
    }
}

function restoreRememberedFocus() {
    let target = null;
    try {
        target = window.sessionStorage?.getItem(focusRestoreStorageKey);
        window.sessionStorage?.removeItem(focusRestoreStorageKey);
    } catch {
        target = null;
    }

    if (target === "calendar-heading") {
        focusSelector("[data-testid='calendar-focus-target']");
    }
}

function isAtContentTop(element) {
    if (!(element instanceof HTMLElement)) {
        return window.scrollY <= autoDayNavigationEdgeTolerance;
    }

    const sticky = document.querySelector(".week-sticky-controls");
    const stickyBottom = sticky instanceof HTMLElement
        ? sticky.getBoundingClientRect().bottom
        : 0;
    return element.getBoundingClientRect().top >= stickyBottom - autoDayNavigationEdgeTolerance
        || window.scrollY <= autoDayNavigationEdgeTolerance;
}

function isAtPageBottom() {
    const documentElement = document.documentElement;
    const scrollHeight = Math.max(
        documentElement.scrollHeight,
        document.body?.scrollHeight ?? 0);
    return window.scrollY + window.innerHeight >= scrollHeight - autoDayNavigationEdgeTolerance;
}

function findEdgePrompt(element, direction) {
    const promptName = direction > 0 ? "next" : "previous";
    const root = element?.closest?.(".calendar-week-board") ?? document;
    return root.querySelector(`[data-day-scroll-prompt="${promptName}"]`);
}

function showEdgePrompt(element, direction, accumulatedDelta) {
    const prompt = findEdgePrompt(element, direction);
    if (!(prompt instanceof HTMLElement)) {
        return;
    }

    const pull = Math.min(18, Math.max(0, accumulatedDelta / 18));
    prompt.style.setProperty("--edge-scroll-pull", `${pull.toFixed(1)}px`);
    prompt.classList.add("is-active");
    prompt.setAttribute("aria-hidden", "false");
}

function hideEdgePrompt(prompt) {
    if (!(prompt instanceof HTMLElement)) {
        return;
    }

    prompt.classList.remove("is-active");
    prompt.setAttribute("aria-hidden", "true");
    prompt.style.removeProperty("--edge-scroll-pull");
}

function hideEdgePrompts(element) {
    const root = element?.closest?.(".calendar-week-board") ?? document;
    root.querySelectorAll("[data-day-scroll-prompt]").forEach(hideEdgePrompt);
}

function shouldHandleDocumentDayKey(event) {
    if (event.defaultPrevented
        || event.altKey
        || event.ctrlKey
        || event.metaKey
        || event.shiftKey
        || (event.key !== "ArrowLeft" && event.key !== "ArrowRight")
        || document.querySelector(`${filterPaneSelector}, ${commandPaletteSelector}`)) {
        return false;
    }

    const target = event.target;
    if (target instanceof HTMLElement) {
        const tagName = target.tagName.toLowerCase();
        if (target.isContentEditable
            || tagName === "input"
            || tagName === "select"
            || tagName === "textarea"
            || target.closest(dayButtonSelector)) {
            return false;
        }
    }

    return true;
}

function registerAutoDayNavigation(element, dotNetReference) {
    if (!(element instanceof HTMLElement) || !dotNetReference) {
        return;
    }

    disposeAutoDayNavigation(element);

    let lastNavigationAt = 0;
    let activeDirection = 0;
    let accumulatedDelta = 0;
    let promptStartedAt = 0;
    let resetPromptTimer = 0;
    const resetPrompt = () => {
        window.clearTimeout(resetPromptTimer);
        resetPromptTimer = 0;
        activeDirection = 0;
        accumulatedDelta = 0;
        promptStartedAt = 0;
        hideEdgePrompts(element);
    };

    const onWheel = (event) => {
        if (document.querySelector(filterPaneSelector)
            || (event.target instanceof Element && event.target.closest(commandPaletteSelector))
            || Math.abs(event.deltaY) < autoDayNavigationWheelThreshold) {
            return;
        }

        const direction = event.deltaY > 0 ? 1 : -1;
        // Titles of this day that are not on screen yet come before the next or the previous day.
        const unseen = direction > 0 ? "[data-day-autoload-sentinel]" : "[data-day-window-spacer]";
        if ((direction > 0 && !isAtPageBottom()) || (direction < 0 && !isAtContentTop(element))) {
            resetPrompt();
            return;
        }

        if (element.querySelector(unseen)) {
            // The autoload can rest with the earlier titles still trimmed; the wheel then asks for them.
            if (direction < 0 && element.querySelector("[data-testid='calendar-day']")?.dataset.dayWindowPending !== "true") {
                element.querySelector("[data-day-load-previous]:not([disabled])")?.click();
            }

            resetPrompt();
            return;
        }

        const now = Date.now();
        if (now - lastNavigationAt < autoDayNavigationDebounceMs) {
            event.preventDefault();
            return;
        }

        event.preventDefault();
        window.clearTimeout(resetPromptTimer);

        if (activeDirection !== direction) {
            hideEdgePrompts(element);
            activeDirection = direction;
            accumulatedDelta = 0;
            promptStartedAt = now;
        }

        accumulatedDelta += Math.abs(event.deltaY);
        showEdgePrompt(element, direction, accumulatedDelta);
        resetPromptTimer = window.setTimeout(resetPrompt, 1400);

        if (accumulatedDelta < autoDayNavigationActivationDelta
            || now - promptStartedAt < autoDayNavigationMinimumPromptMs) {
            return;
        }

        lastNavigationAt = now;
        resetPrompt();
        dotNetReference
            .invokeMethodAsync("SelectAdjacentDayByScrollAsync", direction)
            .catch(() => {
            });
    };
    const onKeyDown = (event) => {
        if (!shouldHandleDocumentDayKey(event)) {
            return;
        }

        event.preventDefault();
        const direction = event.key === "ArrowRight" ? 1 : -1;
        dotNetReference
            .invokeMethodAsync("SelectAdjacentDayByScrollAsync", direction)
            .catch(() => {
            });
    };

    element.addEventListener("wheel", onWheel, { passive: false });
    document.addEventListener("keydown", onKeyDown);
    autoDayNavigation.set(element, {
        onKeyDown,
        onWheel,
        resetPrompt
    });
}

function disposeAutoDayNavigation(element) {
    const registration = autoDayNavigation.get(element);
    if (!registration) {
        return;
    }

    element.removeEventListener("wheel", registration.onWheel);
    document.removeEventListener("keydown", registration.onKeyDown);
    registration.resetPrompt?.();
    autoDayNavigation.delete(element);
}

function initializeWeekControls(roots = [document]) {
    initializeTopbarOffset();
    initializeFocusRestore();
    findElements(roots, dayButtonSelector).forEach(initializeDayButton);
    findElements(roots, filterPaneSelector).forEach(initializeFilterPane);
}

function initializeTopbarOffset() {
    if (topbarOffsetReady) {
        return;
    }

    const topbar = document.querySelector(".app-topbar");
    if (!(topbar instanceof HTMLElement)) {
        return;
    }

    topbarOffsetReady = true;
    const update = () => {
        const nextHeight = topbar.offsetHeight;
        if (nextHeight === topbarOffsetHeight) {
            return;
        }

        topbarOffsetHeight = nextHeight;
        document.documentElement.style.setProperty("--app-topbar-current-height", `${nextHeight}px`);
    };

    update();
    window.addEventListener("resize", update, { passive: true });
    if ("ResizeObserver" in window) {
        new ResizeObserver(update).observe(topbar);
    }
}

function initializeFocusRestore() {
    if (focusRestoreReady) {
        return;
    }

    focusRestoreReady = true;
    document.addEventListener("click", (event) => {
        if (!(event.target instanceof Element)) {
            return;
        }

        if (event.target.closest(focusRestoreSelector)) {
            rememberCalendarHeadingFocus();
            focusSelector("[data-testid='calendar-focus-target']");
        }
    }, true);
    document.addEventListener("keydown", (event) => {
        if (event.key !== "Enter" && event.key !== " ") {
            return;
        }

        if (!(event.target instanceof Element)) {
            return;
        }

        if (event.target.closest(focusRestoreSelector)) {
            rememberCalendarHeadingFocus();
            focusSelector("[data-testid='calendar-focus-target']");
        }
    }, true);
}

function initializeDayButton(button) {
    if (button.dataset.dayButtonReady === "true") {
        return;
    }

    button.dataset.dayButtonReady = "true";
    button.addEventListener("keydown", (event) => {
        if (dayTabNavigationKeys.has(event.key)) {
            event.preventDefault();
        }
    });
    button.addEventListener("click", () => {
        const board = document.querySelector("[data-testid='calendar-week']");
        if (board instanceof HTMLElement) {
            scrollSelectedDayIntoView(board, "auto");
        }
    }, { passive: true });
}

function initializeFilterPane(pane) {
    if (pane.dataset.filterPaneReady === "true") {
        return;
    }

    pane.dataset.filterPaneReady = "true";
    const previouslyFocused = document.activeElement instanceof HTMLElement
        ? document.activeElement
        : null;
    let startX = 0;
    let startY = 0;
    let swipeTouchId = null;

    requestAnimationFrame(() => {
        const firstFocusable = pane.querySelector(focusableSelector);
        if (firstFocusable instanceof HTMLElement) {
            firstFocusable.focus({ preventScroll: true });
        } else {
            pane.focus({ preventScroll: true });
        }
    });

    pane.addEventListener("keydown", (event) => {
        if (event.key === "Escape") {
            event.preventDefault();
            pane.querySelector(filterCloseSelector)?.click();
            return;
        }

        if (event.key !== "Tab") {
            return;
        }

        const focusable = Array
            .from(pane.querySelectorAll(focusableSelector))
            .filter(element => element instanceof HTMLElement && element.offsetParent !== null);
        if (focusable.length === 0) {
            event.preventDefault();
            pane.focus({ preventScroll: true });
            return;
        }

        const first = focusable[0];
        const last = focusable[focusable.length - 1];
        const active = document.activeElement;
        // A click on the background focuses the panel itself.
        if (event.shiftKey && (active === first || active === pane)) {
            event.preventDefault();
            last.focus({ preventScroll: true });
        } else if (!event.shiftKey && active === last) {
            event.preventDefault();
            first.focus({ preventScroll: true });
        }
    });

    // Close, Cancel, Save and a click beside the pane all hand focus back to the control that opened it.
    // That control can be gone by then (an Actions item, a card that no longer matches): the Filters button takes over.
    const restoreFocus = () => {
        const giveUpAt = performance.now() + 3000;
        const check = () => {
            if (pane.isConnected) {
                if (performance.now() < giveUpAt) {
                    requestAnimationFrame(check);
                }
                return;
            }

            const canReturn = previouslyFocused && previouslyFocused !== document.body && previouslyFocused.isConnected;
            const target = canReturn ? previouslyFocused : document.querySelector(filterOpenSelector);
            if (target instanceof HTMLElement) {
                target.focus({ preventScroll: true });
            }
        };
        requestAnimationFrame(check);
    };
    pane.querySelectorAll(`${filterCloseSelector}, ${filterSaveSelector}`).forEach(button => {
        button.addEventListener("click", restoreFocus, { once: true });
    });
    pane.parentElement?.addEventListener("click", (event) => {
        if (event.target === event.currentTarget) {
            restoreFocus();
        }
    });

    // A pinch, or a drag inside a field or slider, must not close the pane and drop the choices.
    pane.addEventListener("touchstart", (event) => {
        const inField = event.target instanceof Element
            && event.target.closest("input, textarea, select, [contenteditable]");
        if (event.touches.length !== 1 || inField) {
            swipeTouchId = null;
            return;
        }

        const touch = event.changedTouches[0];
        swipeTouchId = touch.identifier;
        startX = touch.clientX;
        startY = touch.clientY;
    }, { passive: true });

    pane.addEventListener("touchend", (event) => {
        const touch = Array.from(event.changedTouches).find(candidate => candidate.identifier === swipeTouchId);
        if (!touch) {
            return;
        }

        swipeTouchId = null;
        const deltaX = touch.clientX - startX;
        const deltaY = touch.clientY - startY;
        const horizontalSwipe = deltaX < -80 && Math.abs(deltaX) > Math.abs(deltaY) * 1.4;

        if (horizontalSwipe) {
            pane.querySelector(filterCloseSelector)?.click();
        }
    }, { passive: true });
}

window.premiereCalendarWeek = {
    scrollSelectedDayIntoView,
    showSelectedDayTab,
    focusDayButton,
    focusSelector,
    scrollCalendarToTop,
    registerAutoDayNavigation,
    disposeAutoDayNavigation
};

initializeFocusRestore();
restoreRememberedFocus();
if (window.premiereCalendarDomObserver) {
    window.premiereCalendarDomObserver.register(initializeWeekControls);
} else {
    initializeWeekControls([document]);
    document.addEventListener("DOMContentLoaded", () => initializeWeekControls([document]));
}
