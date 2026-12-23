using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;

namespace PremiereCalendar.BrowserTests;

/// <summary>Leaves Settings by a menu link or Back, with and without unsaved changes.</summary>
[Collection(BrowserAppCollection.Name)]
public sealed class UnsavedSettingsTests(BrowserAppFixture application) : PageTest
{
    private readonly List<string> _questions = [];
    private bool _leave;

    [Fact]
    public async Task Unsaved_settings_ask_before_a_menu_link_leaves()
    {
        await OpenSettingsFromAboutAsync();
        var address = Page.Url;
        await Tag.FillAsync("typed-by-link");

        await AboutLink.ClickAsync();
        Assert.Single(_questions);
        await ExpectStillOnSettingsAsync(address, "typed-by-link");

        _leave = true;
        await AboutLink.ClickAsync();
        await ExpectAboutAsync();
        Assert.Equal(2, _questions.Count);
    }

    [Fact]
    public async Task Unsaved_settings_ask_before_Back_leaves_and_keep_the_address()
    {
        await OpenSettingsFromAboutAsync("settings?tab=sources");
        var address = Page.Url;
        Assert.EndsWith("/settings?tab=sources", address);
        await Tag.FillAsync("typed-by-back");

        for (var asked = 1; asked <= 2; asked++)
        {
            await Page.EvaluateAsync("history.back()");
            await WaitForQuestionsAsync(asked);
            await ExpectStillOnSettingsAsync(address, "typed-by-back");
        }

        _leave = true;
        await Page.EvaluateAsync("history.back()");
        await ExpectAboutAsync();
        Assert.Equal(3, _questions.Count);
    }

    [Fact]
    public async Task Unchanged_or_saved_settings_leave_without_asking()
    {
        await OpenSettingsFromAboutAsync();
        await AboutLink.ClickAsync();
        await ExpectAboutAsync();

        await Page.Locator(".settings-link").ClickAsync();
        await ExpectLiveSettingsAsync();
        await Page.EvaluateAsync("history.back()");
        await ExpectAboutAsync();

        // Typed and taken back again, without leaving the field.
        await Page.Locator(".settings-link").ClickAsync();
        await ExpectLiveSettingsAsync();
        await Tag.ClickAsync();
        await Page.Keyboard.PressAsync("End");
        await Page.Keyboard.TypeAsync("x");
        await Page.Keyboard.PressAsync("Backspace");
        await AboutLink.ClickAsync();
        await ExpectAboutAsync();

        await Page.Locator(".settings-link").ClickAsync();
        await ExpectLiveSettingsAsync();
        await Tag.FillAsync($"saved-{Guid.NewGuid():N}");
        await Page.GetByRole(AriaRole.Button, new() { Name = "Save settings" }).ClickAsync();
        await Expect(Page.GetByText("Settings saved")).ToBeVisibleAsync();
        await Expect(Page.Locator("[data-unsaved]")).ToHaveAttributeAsync("data-unsaved", "false");
        await AboutLink.ClickAsync();
        await ExpectAboutAsync();

        await Page.Locator(".settings-link").ClickAsync();
        await ExpectLiveSettingsAsync();
        await Page.EvaluateAsync("history.back()");
        await ExpectAboutAsync();
        Assert.Empty(_questions);
    }

    private ILocator Tag => Page.Locator("input[aria-label='Sonarr tag on add']");

    private ILocator AboutLink => Page.Locator(".top-nav").GetByRole(AriaRole.Link, new() { Name = "About" });

    /// <summary>Opens Settings by its link, so that About is one step back in the same document.</summary>
    private async Task OpenSettingsFromAboutAsync(string href = "settings")
    {
        Page.Dialog += async (_, dialog) =>
        {
            _questions.Add(dialog.Message);
            if (_leave) await dialog.AcceptAsync();
            else await dialog.DismissAsync();
        };
        await Page.GotoAsync($"{application.BaseUrl}/about");
        var link = Page.Locator(".settings-link");
        await link.EvaluateAsync("(link, href) => link.setAttribute('href', href)", href);
        await link.ClickAsync();
        await ExpectLiveSettingsAsync();
    }

    private async Task ExpectLiveSettingsAsync()
    {
        // The device name field only exists once the page is live.
        await Page.Locator("input[aria-label='This device name']").WaitForAsync(new() { Timeout = 30_000 });
        await Expect(Page.Locator("[data-unsaved]")).ToHaveAttributeAsync("data-unsaved", "false");
    }

    private async Task ExpectStillOnSettingsAsync(string address, string typed)
    {
        // Time for a navigation that should not happen.
        await Page.WaitForTimeoutAsync(1_000);
        await Expect(Page).ToHaveURLAsync(address);
        await Expect(Page.GetByRole(AriaRole.Heading, new() { Name = "Settings", Exact = true })).ToBeVisibleAsync();
        await Expect(Tag).ToHaveValueAsync(typed);
    }

    private async Task ExpectAboutAsync()
    {
        await Expect(Page).ToHaveURLAsync(new Regex("/about$"));
        await Expect(Page.Locator("[data-unsaved]")).ToHaveCountAsync(0);
    }

    private async Task WaitForQuestionsAsync(int count)
    {
        for (var attempt = 0; attempt < 100 && _questions.Count < count; attempt++) await Page.WaitForTimeoutAsync(100);
        Assert.Equal(count, _questions.Count);
    }
}
