using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;

namespace PremiereCalendar.BrowserTests;

/// <summary>Faults of the screens that only a browser shows.</summary>
[Collection(BrowserAppCollection.Name)]
public sealed class ScreenScriptTests(BrowserAppFixture application) : PageTest
{
    [Fact]
    public async Task A_jump_to_the_top_of_a_trimmed_day_brings_the_earlier_cards_back()
    {
        await OpenCalendarAsync();

        // A day with 20 cards trimmed away, seen from its top: the previous sentinel is far below the window.
        await Page.EvaluateAsync("""
            () => {
                const day = document.createElement('section');
                day.dataset.testid = 'calendar-day';
                day.id = 'trimmed-day';
                day.dataset.dayWindowStart = '20';
                day.dataset.dayWindowPending = 'false';
                day.innerHTML = '<div data-day-window-spacer style="height: 5000px"></div>'
                    + '<div data-day-window-previous><button type="button" data-day-load-previous>previous</button></div>'
                    + '<div style="height: 3000px"></div>';
                day.querySelector('button').addEventListener('click', () => {
                    const start = Number(day.dataset.dayWindowStart) - 10;
                    day.dataset.dayWindowStart = String(start);
                    const spacer = day.querySelector('[data-day-window-spacer]');
                    spacer.style.height = `${start * 250}px`;
                    if (start === 0) {
                        spacer.remove();
                        day.querySelector('[data-day-window-previous]').remove();
                    }
                });
                document.body.prepend(day);
                window.scrollTo(0, 0);
            }
            """);

        await Expect(Page.Locator("#trimmed-day")).ToHaveAttributeAsync("data-day-window-start", "0");
    }

    [Fact]
    public async Task A_tap_on_the_text_of_a_message_does_not_reach_what_lies_under_it()
    {
        await OpenCalendarAsync();

        Assert.True(await Page.EvaluateAsync<bool>("""
            () => {
                const host = document.createElement('div');
                host.className = 'toast-host';
                host.innerHTML = '<div class="toast-message"><strong>Saved</strong><span>Text of the message</span></div>';
                document.body.appendChild(host);
                const box = host.querySelector('span').getBoundingClientRect();
                return host.contains(document.elementFromPoint(box.left + 5, box.top + box.height / 2));
            }
            """));
    }

    [Fact]
    public async Task Error_messages_are_readable_in_the_dark_theme()
    {
        await OpenCalendarAsync();

        var unreadable = await Page.EvaluateAsync<string[]>("""
            () => {
                document.documentElement.dataset.theme = 'dark';
                for (const name of ['status-panel error', 'update-result failed', 'validation-message']) {
                    const message = document.createElement('div');
                    message.className = name;
                    message.textContent = name;
                    document.body.appendChild(message);
                }
                document.getElementById('blazor-error-ui').style.display = 'block';
                const modal = document.getElementById('components-reconnect-modal');
                modal.classList.add('components-reconnect-show');
                modal.showModal();

                const channels = color => color.match(/[\d.]+/g).map(Number);
                const light = color => channels(color).slice(0, 3)
                    .map(value => value / 255)
                    .map(value => value <= 0.03928 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4)
                    .reduce((sum, value, index) => sum + value * [0.2126, 0.7152, 0.0722][index], 0);
                const background = element => {
                    for (; element; element = element.parentElement) {
                        const color = getComputedStyle(element).backgroundColor;
                        if (channels(color)[3] !== 0) return color;
                    }
                    return 'rgb(255, 255, 255)';
                };
                return ['.status-panel.error', '.update-result.failed', '.validation-message', '#blazor-error-ui',
                        '#blazor-error-ui .reload', '#components-reconnect-modal .components-reconnect-first-attempt-visible']
                    .filter(selector => {
                        const element = document.querySelector(selector);
                        const [low, high] = [light(getComputedStyle(element).color), light(background(element))].sort((a, b) => a - b);
                        return (high + 0.05) / (low + 0.05) < 4.5;
                    });
            }
            """);

        Assert.Empty(unreadable);
    }

    [Fact]
    public async Task Shift_tab_from_the_background_of_the_filter_panel_stays_in_it()
    {
        await OpenCalendarAsync();
        await Page.Locator(".filter-open-button").ClickAsync();
        var pane = Page.Locator("[data-filter-pane][data-filter-pane-ready='true']");
        await pane.WaitForAsync();
        // The panel takes the focus itself after a click on its background.
        await Expect(pane.Locator("[data-filter-close]").First).ToBeFocusedAsync();
        await pane.FocusAsync();

        await Page.Keyboard.PressAsync("Shift+Tab");

        Assert.True(await pane.EvaluateAsync<bool>("pane => pane !== document.activeElement && pane.contains(document.activeElement)"));
    }

    [Fact]
    public async Task Copy_view_link_writes_the_clipboard_during_the_click()
    {
        await OpenCalendarAsync();
        // Safari refuses a write that is not part of the click itself.
        await Page.EvaluateAsync("""
            () => {
                window.copies = [];
                Object.defineProperty(navigator, 'clipboard', {
                    configurable: true,
                    value: { writeText: () => { window.copies.push(window.event?.type ?? 'later'); return Promise.resolve(); } }
                });
            }
            """);
        await Page.Locator("button[data-command-palette-toggle]").ClickAsync();
        await Page.GetByRole(AriaRole.Button, new() { Name = "Copy view link" }).ClickAsync();

        await Expect(Page.GetByText("View link copied")).ToBeVisibleAsync();
        Assert.Equal(["click"], await Page.EvaluateAsync<string[]>("() => window.copies"));
    }

    private async Task OpenCalendarAsync()
    {
        await Page.GotoAsync(application.BaseUrl);
        await Page.Locator("[data-testid='premiere-card']").First.WaitForAsync(new() { Timeout = 30_000 });
    }
}
