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
    public async Task Only_an_address_that_the_user_opened_counts_as_opened()
    {
        // The calendar page asks once by itself, so About stands in for it here.
        const string take = "window.premiereViewSync.takeOpenedByUser()";
        await Page.GotoAsync($"{application.BaseUrl}/about?one");
        Assert.True(await Page.EvaluateAsync<bool>(take));
        Assert.False(await Page.EvaluateAsync<bool>(take));
        await Page.ReloadAsync();
        Assert.False(await Page.EvaluateAsync<bool>(take));
        await Page.GotoAsync("about:blank");
        await Page.GoBackAsync();
        Assert.False(await Page.EvaluateAsync<bool>(take));

        // A link inside the app is not a new page, and going back to the first address is not either.
        await Page.GotoAsync($"{application.BaseUrl}/about?two");
        await Page.Locator(".settings-link").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/settings"));
        Assert.False(await Page.EvaluateAsync<bool>(take));
        await Page.GoBackAsync();
        await Expect(Page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("two"));
        Assert.False(await Page.EvaluateAsync<bool>(take));
    }
}
