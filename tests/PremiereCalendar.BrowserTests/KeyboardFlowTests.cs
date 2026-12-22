using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;

namespace PremiereCalendar.BrowserTests;

/// <summary>Uses Actions and the filter panel with the keyboard, as a visitor halfway down the page would.</summary>
[Collection(BrowserAppCollection.Name)]
public sealed class KeyboardFlowTests(BrowserAppFixture application) : PageTest
{
    [Fact]
    public async Task Actions_and_filters_keep_the_day_the_focus_and_the_place_on_the_page()
    {
        await Page.SetViewportSizeAsync(1080, 700);
        await Page.GotoAsync(application.BaseUrl);
        await Page.Locator("[data-testid='premiere-card']").First.WaitForAsync(new() { Timeout = 30_000 });
        var selectedDay = Page.Locator("[data-day-button][aria-selected='true']");
        var day = await selectedDay.GetAttributeAsync("data-day-target");
        var palette = Page.Locator("[data-command-palette-panel]");
        var firstItem = palette.Locator(".command-palette-item").First;

        // Opened far down the page, Actions comes into view, and closing it returns to the same place.
        await Page.EvaluateAsync("window.scrollTo({ top: 900, behavior: 'instant' })");
        var place = await Page.EvaluateAsync<double>("window.scrollY");
        Assert.True(place > 400, $"The test page is too short to scroll: {place}.");
        var tab = Page.Locator("[data-day-button]").Last;
        await tab.EvaluateAsync("tab => tab.focus({ preventScroll: true })");
        await Page.Keyboard.PressAsync("Control+k");
        await Expect(firstItem).ToBeFocusedAsync();
        await Expect(firstItem).ToBeInViewportAsync(new() { Ratio = 1 });
        await Page.Keyboard.PressAsync("ArrowRight");
        await palette.GetByRole(AriaRole.Textbox, new() { Name = "Preset name" }).FocusAsync();
        await Page.Keyboard.PressAsync("Control+k");
        await Expect(palette).ToHaveCountAsync(0);
        await Expect(tab).ToBeFocusedAsync();
        await Page.WaitForFunctionAsync("top => Math.abs(window.scrollY - top) < 2", place);
        await Expect(selectedDay).ToHaveAttributeAsync("data-day-target", day!);

        // The Actions item that opened the filters is gone when they close, so focus goes to the Filters button.
        await Page.EvaluateAsync("window.scrollTo({ top: 0, behavior: 'instant' })");
        await Page.Keyboard.PressAsync("Control+k");
        await Expect(firstItem).ToBeFocusedAsync();
        await palette.GetByRole(AriaRole.Button, new() { Name = "Filters", Exact = true }).PressAsync("Enter");
        var pane = Page.Locator("[data-testid='filter-pane']");
        var close = pane.Locator("[data-filter-close]").First;
        await Expect(close).ToBeFocusedAsync();
        await Page.Keyboard.PressAsync("Escape");
        await Expect(pane).ToHaveCountAsync(0);
        await Expect(Page.Locator(".filter-open-button")).ToBeFocusedAsync();

        // A click beside the panel closes it like the Close button does.
        await Page.Keyboard.PressAsync("Enter");
        await Expect(close).ToBeFocusedAsync();
        await Page.Mouse.ClickAsync(1060, 400);
        await Expect(pane).ToHaveCountAsync(0);
        await Expect(Page.Locator(".filter-open-button")).ToBeFocusedAsync();
    }

    [Fact]
    public async Task A_tab_remembers_its_earlier_synced_views_for_the_Back_button()
    {
        await Page.GotoAsync($"{application.BaseUrl}/about");
        var remembered = await Page.EvaluateAsync<string>("""
            (() => {
                const sync = window.premiereViewSync;
                for (const url of ['a', 'b', 'a', 'c']) sync.setLastSeen('test', url, 1, 'group-a');
                const back = sync.getLastSeen('test');
                for (let i = 0; i < 120; i++) sync.setLastSeen('test', `many-${i}`, 1, 'group-a');
                const many = sync.getLastSeen('test').earlier.length;
                sync.setLastSeen('test', 'd', 1, 'group-b');
                return [back.url, ...back.earlier, many, sync.getLastSeen('test').earlier.length].join(' ');
            })()
            """);
        Assert.Equal("c b a 100 0", remembered);
    }
}
