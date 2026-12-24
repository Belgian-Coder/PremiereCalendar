using System.Globalization;
using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;

namespace PremiereCalendar.BrowserTests;

/// <summary>week-scroll.js: the swipe on the filter panel, the wheel over a day and the day strip on a phone.</summary>
[Collection(BrowserAppCollection.Name)]
public sealed class WeekScrollScriptTests(BrowserAppFixture application) : PageTest
{
    public override BrowserNewContextOptions ContextOptions() => new() { HasTouch = true };

    [Fact]
    public async Task Filter_swipe_ignores_pinches_and_drags_inside_fields()
    {
        await Page.SetViewportSizeAsync(390, 844);
        await OpenCalendarAsync();
        await Page.Locator(".filter-open-button").ClickAsync();
        await Page.Locator("[data-filter-pane][data-filter-pane-ready='true']").WaitForAsync();

        // Counts the close clicks and keeps the panel open, so one page covers every gesture.
        var closes = await Page.EvaluateAsync<int[]>("""
            () => {
                let clicks = 0;
                window.addEventListener('click', event => {
                    if (event.target.closest('[data-filter-close]')) { clicks++; event.stopPropagation(); }
                }, true);
                const pane = document.querySelector('[data-filter-pane]');
                const field = pane.querySelector('input');
                const touch = (identifier, target, clientX) => new Touch({ identifier, target, clientX, clientY: 300 });
                const send = (type, target, touches, changedTouches) =>
                    target.dispatchEvent(new TouchEvent(type, { bubbles: true, touches, changedTouches }));
                const results = [];
                const record = gesture => { clicks = 0; gesture(); results.push(clicks); };

                record(() => {
                    send('touchstart', field, [touch(1, field, 300)], [touch(1, field, 300)]);
                    send('touchend', field, [], [touch(1, field, 100)]);
                });
                record(() => {
                    const first = touch(2, pane, 200);
                    const second = touch(3, pane, 300);
                    send('touchstart', pane, [first], [first]);
                    send('touchstart', pane, [first, second], [second]);
                    send('touchend', pane, [first], [touch(3, pane, 100)]);
                    send('touchend', pane, [], [touch(2, pane, 40)]);
                });
                record(() => {
                    send('touchstart', pane, [touch(4, pane, 300)], [touch(4, pane, 300)]);
                    send('touchend', pane, [], [touch(4, pane, 100)]);
                });
                return results;
            }
            """);

        Assert.Equal([0, 0, 1], closes);
    }

    [Fact]
    public async Task Wheel_stays_on_a_day_that_still_has_titles_to_load()
    {
        await Page.SetViewportSizeAsync(1280, 800);
        await OpenCalendarAsync();

        // Whether the "next day" and "previous day" prompts appear, with and without titles still to come.
        var prompts = await Page.EvaluateAsync<bool[]>("""
            () => {
                const week = document.querySelector("[data-testid='calendar-week']");
                // The fixture's own day may still have titles to come; each case sets that itself.
                week.querySelectorAll('[data-day-autoload-sentinel], [data-day-window-spacer]').forEach(node => {
                    node.removeAttribute('data-day-autoload-sentinel');
                    node.removeAttribute('data-day-window-spacer');
                });
                let asked = 0;
                const prompted = (name, deltaY, unseen) => {
                    const marker = document.createElement('div');
                    if (unseen) {
                        marker.setAttribute(unseen, '');
                        marker.innerHTML = '<button data-day-load-previous></button>';
                        marker.firstChild.addEventListener('click', () => asked++);
                        week.append(marker);
                    }
                    window.scrollTo({ top: deltaY > 0 ? document.documentElement.scrollHeight : 0, behavior: 'instant' });
                    week.dispatchEvent(new WheelEvent('wheel', { deltaY, bubbles: true, cancelable: true }));
                    marker.remove();
                    const prompt = document.querySelector(`[data-day-scroll-prompt="${name}"]`);
                    const active = prompt.classList.contains('is-active');
                    prompt.classList.remove('is-active');
                    return active;
                };
                return [
                    prompted('next', 200, 'data-day-autoload-sentinel'),
                    prompted('next', 200, null),
                    prompted('previous', -200, 'data-day-window-spacer'),
                    prompted('previous', -200, null),
                    asked === 1
                ];
            }
            """);

        // The last value: on a day with trimmed earlier titles the wheel asked for them.
        Assert.Equal([false, true, false, true, true], prompts);
    }

    [Fact]
    public async Task Phone_day_strip_shows_the_chosen_day()
    {
        await Page.SetViewportSizeAsync(390, 844);
        await OpenCalendarAsync();
        var monday = DateOnly.ParseExact(
            (await Page.Locator("[data-day-button]").First.GetAttributeAsync("data-day-target"))![^8..],
            "yyyyMMdd",
            CultureInfo.InvariantCulture);

        // The address chooses the day: a click in the test would scroll the tab into view by itself.
        foreach (var day in new[] { monday.AddDays(6), monday.AddDays(3) })
        {
            await Page.GotoAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"{application.BaseUrl}?week={monday:yyyy-MM-dd}&day={day:yyyy-MM-dd}"));
            var chosen = Page.Locator(string.Create(CultureInfo.InvariantCulture, $"#premiere-day-tab-{day:yyyyMMdd}"));
            await Expect(chosen).ToHaveAttributeAsync("aria-selected", "true");
            await Expect(chosen).ToBeInViewportAsync(new() { Ratio = 0.99f });
        }
    }

    private async Task OpenCalendarAsync()
    {
        await Page.GotoAsync(application.BaseUrl);
        await Page.Locator("[data-testid='premiere-card']").First.WaitForAsync(new() { Timeout = 30_000 });
    }
}
