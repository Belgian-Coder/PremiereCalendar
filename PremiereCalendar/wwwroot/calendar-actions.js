(() => {
    const downloadText = (fileName, contentType, content) => {
        const blob = new Blob([content], { type: contentType });
        const url = URL.createObjectURL(blob);
        const anchor = document.createElement("a");
        anchor.href = url;
        anchor.download = fileName;
        anchor.hidden = true;
        document.body.appendChild(anchor);
        anchor.click();
        anchor.remove();
        // Safari reads the blob after the click returns; revoking it at once can cancel or empty the download.
        window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
    };

    const copyText = async (text) => {
        if (navigator.clipboard?.writeText) {
            await navigator.clipboard.writeText(text);
            return;
        }

        const input = document.createElement("textarea");
        input.value = text;
        input.readOnly = true;
        input.style.position = "fixed";
        input.style.opacity = "0";
        document.body.appendChild(input);
        input.select();
        const copied = document.execCommand("copy");
        input.remove();
        if (!copied) {
            throw new Error("The browser did not allow clipboard access.");
        }
    };

    // Safari lets only the click itself write the clipboard, and the call from the server comes after it.
    // So a button with data-copy-text copies at once, and the server's call for the same text gets that result.
    let clickCopy = null;
    document.addEventListener("click", event => {
        const text = event.target.closest?.("[data-copy-text]")?.dataset.copyText;
        if (text) {
            clickCopy = { text, done: copyText(text) };
            clickCopy.done.catch(() => {});
        }
    }, true);

    window.premiereCalendarActions = {
        downloadText,
        copyText: text => {
            const copied = clickCopy?.text === text ? clickCopy.done : null;
            clickCopy = null;
            return copied ?? copyText(text);
        }
    };
})();
