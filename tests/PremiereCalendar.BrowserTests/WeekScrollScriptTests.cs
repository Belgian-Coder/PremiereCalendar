using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;

namespace PremiereCalendar.BrowserTests;

/// <summary>The swipe that closes the filter panel (week-scroll.js).</summary>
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

    private async Task OpenCalendarAsync()
    {
        await Page.GotoAsync(application.BaseUrl);
        await Page.Locator("[data-testid='premiere-card']").First.WaitForAsync(new() { Timeout = 30_000 });
    }
}
